using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Microsoft.Extensions.Logging;

namespace PhoneBox.Agent;

/// <summary>
/// A Bambu Lab printer's camera. Two kinds of printer serve one, in two ways: the X1, H2, P2S and X2D series send an
/// RTSP stream on port 322 (pulled with ffmpeg, the way the IP cameras of the Camera widget are), the A1 and P1 series
/// send JPEG pictures on port 6000 in their own protocol. Both are tried and the first one with a picture wins, so the
/// widget does not have to know the kind of printer it shows.
/// <para>
/// The address, the access code and the stream stay on this computer: the phone gets the picture and a kind of state,
/// never the address, the code or the stream. The printer serves its camera only with LAN Mode Liveview on (Settings
/// › Network on the printer).
/// </para>
/// </summary>
public sealed class BambuCamera : IDisposable
{
    public const string WidgetType = "bambu";
    /// <summary>The port the X1, H2, P2S and X2D series serve their camera stream on.</summary>
    public const int RtspPort = 322;
    /// <summary>The port the A1 and P1 series serve their camera on.</summary>
    public const int JpegPort = 6000;
    /// <summary>The user name the printer wants; the LAN access code is the password.</summary>
    public const string User = "bblp";
    /// <summary>The path of the live stream.</summary>
    public const string StreamPath = "/streaming/live/1";
    /// <summary>A camera stops this long after the last request: longer than the ten seconds between two snapshots.</summary>
    internal const long KeepMs = 30_000;
    /// <summary>No picture for this long: the stream is started again.</summary>
    internal const long StallMs = 20_000;
    /// <summary>No first picture for this long: the stream is started again, so a handshake that hangs does not keep the camera off.</summary>
    internal const long FirstFrameMs = 15_000;
    internal const long MaxBackoffMs = 60_000;
    /// <summary>The pictures a second the agent pulls: the live view's rate, so a snapshot and a live widget share one stream.</summary>
    internal const int LiveFps = 3;
    /// <summary>The most printers whose cameras are pulled at the same time.</summary>
    internal const int MaxRunning = 2;

    /// <summary>Starts ffmpeg for a printer's camera; the frames go to the callback. Replaceable, so the tests never start a process.</summary>
    internal delegate ICameraRun Launcher(string ffmpeg, string[] args, Action<byte[]> onFrame);

    /// <summary>Resolves a printer's address and checks that it is on the local network; replaceable, so the tests never
    /// reach the network.</summary>
    internal delegate Task<BambuPrinter> Resolver(BambuPrinter printer, CancellationToken ct);

    private readonly ConfigStore _config;
    private readonly ILogger<BambuCamera> _log;
    private readonly Launcher _launch;
    private readonly Func<long> _now;
    private readonly Func<string?> _findFfmpeg;
    /// <summary>Resolves the printer's address before anything is sent to it.</summary>
    private readonly Resolver _resolve;
    /// <summary>What the printer says about its camera stream: "disable" while it serves none, its address when it does.</summary>
    private readonly Func<string?, string?>? _cameraStream;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Feed> _feeds = new(StringComparer.Ordinal);
    private readonly System.Threading.Timer _timer;
    private bool _disposed;

    public BambuCamera(ConfigStore config, ILogger<BambuCamera> log, BambuMonitor monitor) : this(config, log, null, null, null, cameraStream: monitor.CameraStream) { }

    internal BambuCamera(ConfigStore config, ILogger<BambuCamera> log, Launcher? launch, Func<long>? now, Func<string?>? findFfmpeg, bool timer = true, Func<string?, string?>? cameraStream = null, Resolver? resolve = null)
    {
        _config = config;
        _log = log;
        _launch = launch ?? ((ffmpeg, args, onFrame) => FfmpegRun.Start(ffmpeg, args, onFrame));
        _now = now ?? (() => Environment.TickCount64);
        _findFfmpeg = findFfmpeg ?? (() => CameraFeeds.FindFfmpeg(_config.Get().Cameras.Ffmpeg));
        _cameraStream = cameraStream;
        _resolve = resolve ?? BambuMonitor.LocalOnlyAsync;
        _timer = new System.Threading.Timer(_ => { try { Tick(); } catch (Exception ex) { _log.LogDebug("bambu camera: {Msg}", ex.Message); } }, null,
            timer ? 1000 : Timeout.Infinite, timer ? 1000 : Timeout.Infinite);
    }

    private sealed class Feed(BambuPrinter printer)
    {
        /// <summary>The printer as it is in the settings.</summary>
        public BambuPrinter Printer = printer;
        /// <summary>The printer with the address that was checked to be on the local network, null until the check has passed.</summary>
        public BambuPrinter? Checked;
        /// <summary>Whether the address is being resolved and checked now.</summary>
        public bool Checking;
        /// <summary>What the check said: "dns" or "notLocal"; empty when it passed.</summary>
        public string Rejected = "";
        /// <summary>When the check started.</summary>
        public long CheckedAt;
        /// <summary>The X1, H2, P2S and X2D series: ffmpeg's RTSP stream.</summary>
        public ICameraRun? Rtsp;
        /// <summary>The A1 and P1 series: the printer's own JPEG stream.</summary>
        public ICameraRun? Jpeg;
        /// <summary>What each stream said when it ended.</summary>
        public string RtspState = "", JpegState = "";
        /// <summary>That ffmpeg is not there, so the RTSP stream was never tried.</summary>
        public bool NoFfmpeg;
        /// <summary>The transport that brought the picture; the other one is closed then.</summary>
        public string Winner = "";
        public byte[]? Frame;
        public long FrameAt, StartedAt, WantedUntil, RetryAt, Backoff;
        /// <summary>Counts the pictures, so a panel that already has the latest one isn't sent it again.</summary>
        public long FrameSeq;
        /// <summary>What the printer said last about its camera stream, so a change can be noticed.</summary>
        public string? Hint;
        /// <summary>Whether the stream's end was already logged, so it is logged once per attempt.</summary>
        public bool RtspEnded;
        /// <summary>Which start the running streams are: a stopped one's last buffered frame mustn't count for the next.</summary>
        public int Generation;
        public bool GotFrame;
        public string State = "starting";
        /// <summary>The last picture each asker (phone + widget + printer) got.</summary>
        public readonly Dictionary<string, long> Served = new(StringComparer.Ordinal);
    }

    /// <summary>
    /// The latest picture of the printer a Bambu widget asks for. 200 with a JPEG, 204 when the asker already has this
    /// picture, or a status with one of the states the phone shows: "unknown" (no such widget on an enabled page), "off"
    /// (the widget's camera option is off), "notFound" (no such printer), "config" (the printer has no address or access
    /// code), "no-ffmpeg", "unreachable", "auth" (the printer refused the access code), "liveview" (LAN Mode Liveview is
    /// off on the printer), "no-picture", "busy" and "starting".
    /// </summary>
    /// <param name="fresh">The asker shows no picture (it was hidden, or a download failed): send the latest one even if it
    /// was sent this one before.</param>
    public (int Status, byte[]? Jpeg, string State) Frame(string? deviceId, string? widgetKey, string? printer, bool fresh = false)
    {
        var now = _now();
        List<ICameraRun> stale = [];
        try
        {
            lock (_gate)
            {
                var cfg = _config.Get();
                if (!cfg.Bambu.Enabled) return (404, null, "off");
                // only a widget of this kind, on an enabled page this phone shows, may ask for a picture
                if (PanelWidgets.Find(cfg, deviceId, widgetKey, WidgetType) is not { } widget) return (404, null, "unknown");
                // Only the two camera modes are served; anything else in the option is off.
                var camera = (widget.Str("camera") ?? "off").Trim().ToLowerInvariant();
                if (camera is not ("snapshot" or "live")) return (404, null, "off");
                // Only the printer the widget names is served: the name in the request is checked against the
                // widget's own, so no phone can ask for another printer's camera.
                var named = (widget.Str("printer") ?? "").Trim();
                var asked = (printer ?? "").Trim();
                if (named.Length == 0 || (asked.Length > 0 && !string.Equals(asked, named, StringComparison.OrdinalIgnoreCase)))
                    return (404, null, "notFound");
                var p = cfg.Bambu.Printers.FirstOrDefault(x => string.Equals(x.Name, named, StringComparison.OrdinalIgnoreCase));
                if (p is null) return (404, null, "notFound");
                // the address and the code are needed for the stream; without them there is nothing to pull
                if (string.IsNullOrEmpty(p.Host) || string.IsNullOrEmpty(p.AccessCode)) return (404, null, "config");
                if (_disposed) return (503, null, "starting");
                var name = p.Name ?? "";
                // a stream started for another address or another code (the config file edited by hand, before
                // SettingsSaved ran) is never served under this printer's rules: it starts over, and both of its
                // streams are closed then
                if (_feeds.TryGetValue(name, out var old) && (old.Printer.Host != p.Host || old.Printer.AccessCode != p.AccessCode))
                {
                    if (old.Rtsp is not null) stale.Add(old.Rtsp);
                    if (old.Jpeg is not null) stale.Add(old.Jpeg);
                    // the feed is gone: a late address check must not start a stream nobody stops
                    old.Generation++;
                    _feeds.Remove(name);
                }
                if (!_feeds.TryGetValue(name, out var feed))
                {
                    if (_feeds.Count >= MaxRunning) return (503, null, "busy");
                    _feeds[name] = feed = new Feed(p);
                }
                feed.WantedUntil = now + KeepMs;
                // The address is checked before the streams start: nothing that carries the access code goes to a
                // printer whose address is not on the local network.
                if (!feed.Checking && feed.Rtsp is null && feed.Jpeg is null && now >= feed.RetryAt) StartLocked(feed, now);
                if (feed.Frame is { } jpeg)
                {
                    // this phone's widget already has this picture: 204, nothing to download or decode again
                    var asker = (deviceId ?? "") + "\n" + widgetKey + "\n" + name;
                    if (!fresh && feed.Served.TryGetValue(asker, out var had) && had == feed.FrameSeq) return (204, null, "live");
                    if (feed.Served.Count > 64) feed.Served.Clear(); // a few phones and widgets at most; never grows without bound
                    feed.Served[asker] = feed.FrameSeq;
                    return (200, jpeg, "live");
                }
                return (503, null, StateOf(feed));
            }
        }
        finally { foreach (var r in stale) r.Dispose(); }
    }

    /// <summary>
    /// Once a second: stops a camera nobody asks for, and starts a stream again that ended or brought nothing (with a
    /// growing wait).
    /// </summary>
    internal void Tick()
    {
        var now = _now();
        List<ICameraRun> stop = [];
        lock (_gate)
        {
            foreach (var (name, feed) in _feeds.ToList())
            {
                if (now >= feed.WantedUntil)
                {
                    if (feed.Rtsp is not null) stop.Add(feed.Rtsp);
                    if (feed.Jpeg is not null) stop.Add(feed.Jpeg);
                    feed.Rtsp = feed.Jpeg = null;
                    _log.LogInformation("bambu camera {Name}: stopped (not on screen)", feed.Printer.Name);
                    // the feed is gone: a late address check must not start a stream nobody stops
                    feed.Generation++;
                    _feeds.Remove(name);
                    continue;
                }
                // the address is being checked: nothing runs yet
                if (feed.Checking)
                {
                    if (now - feed.CheckedAt > FirstFrameMs)
                    {
                        // the check must not hang for ever: it is tried again later
                        feed.Checking = false;
                        feed.Generation++;
                        feed.Backoff = Math.Min(MaxBackoffMs, feed.Backoff == 0 ? 2000 : feed.Backoff * 2);
                        feed.RetryAt = now + feed.Backoff;
                        feed.State = "unreachable";
                    }
                    else feed.State = StateOf(feed);
                    continue;
                }
                // what each stream said when it ended
                if (feed.Rtsp is { } rtsp && rtsp.HasEnded && !feed.RtspEnded)
                {
                    feed.RtspEnded = true;
                    var said = rtsp.LastError;
                    if (feed.RtspState == "") feed.RtspState = said is { } text ? Classify(text) : "no-picture";
                    _log.LogInformation("bambu camera {Name}: the stream ended ({Detail})", feed.Printer.Name,
                        CameraFeeds.Mask(said ?? "", feed.Checked is { } one ? Url(one) : ""));
                }
                if (feed.Jpeg is { } jpeg && jpeg.HasEnded && feed.JpegState == "")
                {
                    feed.JpegState = jpeg is BambuJpegStream own && own.State != "" ? own.State : ClassifyJpeg(jpeg.LastError);
                    _log.LogInformation("bambu camera {Name}: the printer's own stream ended ({Detail})", feed.Printer.Name, jpeg.LastError ?? "");
                }
                // The printer says whether it serves a stream: "disable" while LAN Mode Liveview is off on it. That
                // is what the widget shows - and not a printer out of reach - but the stream is pulled either way, as
                // the answer can be an old one. When the answer changes, the stream is tried again at once.
                var hint = Hint(feed);
                if (hint != feed.Hint)
                {
                    feed.Hint = hint;
                    feed.Backoff = 0;
                    feed.RetryAt = now;
                }
                var running = (feed.Rtsp is { HasEnded: false }) || (feed.Jpeg is { HasEnded: false });
                // No picture at all within the deadline: the stream is tried again, so a handshake that hangs
                // does not keep the camera off for ever.
                var stale = feed.GotFrame ? now - feed.FrameAt > StallMs : now - feed.StartedAt > FirstFrameMs;
                if (running && !stale) { feed.State = StateOf(feed); continue; }
                // A feed that waits for its next try keeps its moment: the retry is scheduled only when an attempt
                // has really ended, or the camera would never be tried again while it is on screen.
                if (feed.Rtsp is null && feed.Jpeg is null) { feed.State = StateOf(feed); continue; }
                // nothing came (or it came and stopped): both streams are closed and tried again after a wait
                if (feed.Rtsp is not null) { stop.Add(feed.Rtsp); feed.Rtsp = null; }
                if (feed.Jpeg is not null) { stop.Add(feed.Jpeg); feed.Jpeg = null; }
                feed.Frame = null;
                feed.GotFrame = false;
                feed.Generation++;
                feed.Backoff = Math.Min(MaxBackoffMs, feed.Backoff == 0 ? 2000 : feed.Backoff * 2);
                feed.RetryAt = now + feed.Backoff;
                feed.State = StateOf(feed);
            }
        }
        foreach (var r in stop) r.Dispose();
    }

    /// <summary>
    /// Starts a printer's camera. The printer's address is resolved and checked first, the way the printer's own
    /// connection does it: nothing that carries the access code goes to an address that is not on the local network.
    /// </summary>
    private void StartLocked(Feed feed, long now)
    {
        feed.Checking = true;
        feed.CheckedAt = now;
        feed.Rejected = "";
        var generation = ++feed.Generation;
        var f = feed;
        _ = Task.Run(async () =>
        {
            BambuPrinter? target = null;
            var kind = "";
            try { target = await _resolve(f.Printer, CancellationToken.None); }
            catch (MqttFailure ex) { kind = ex.Kind; }
            catch (Exception ex)
            {
                kind = "dns";
                _log.LogDebug("bambu camera {Name}: the address cannot be checked: {Msg}", f.Printer.Name, ex.Message);
            }
            lock (_gate)
            {
                if (f.Generation != generation) return; // the feed was replaced or stopped in the meantime
                f.Checking = false;
                if (target is null)
                {
                    // the address is not one the agent may talk to: nothing is sent to the printer
                    f.Rejected = kind == "notLocal" ? "notLocal" : "dns";
                    f.State = f.Rejected;
                    f.Backoff = Math.Min(MaxBackoffMs, f.Backoff == 0 ? 2000 : f.Backoff * 2);
                    f.RetryAt = _now() + f.Backoff;
                    _log.LogInformation("bambu camera {Name}: the address is not on the local network ({Kind})", f.Printer.Name, f.Rejected);
                    return;
                }
                f.Checked = target;
                StartStreamsLocked(f, target, generation);
            }
        });
    }

    /// <summary>Starts both of a printer's streams: the first one with a picture wins, and the other one is closed then.</summary>
    private void StartStreamsLocked(Feed feed, BambuPrinter printer, int generation)
    {
        var now = _now();
        feed.StartedAt = now;
        feed.GotFrame = false;
        feed.Winner = "";
        feed.RtspEnded = false;
        var f = feed;
        // Both kinds of printer are tried: the first stream with a picture wins, and the other one is closed then.
        try
        {
            feed.Jpeg = new BambuJpegStream(printer, jpeg => OnFrame(f, generation, "jpeg", jpeg));
        }
        catch (Exception ex)
        {
            feed.JpegState = "unreachable";
            feed.Jpeg = null;
            _log.LogWarning("bambu camera {Name}: cannot reach the printer's camera: {Msg}", feed.Printer.Name, ex.Message);
        }
        // The RTSP stream is always tried: the printer's own answer about it says more about the reason than the
        // stream's own errors do, but it must not decide whether there is a stream to pull - the answer can be an
        // old one, and a printer that serves a stream would then be shown nothing.
        var ffmpeg = _findFfmpeg();
        if (ffmpeg is null) feed.NoFfmpeg = true;
        else
        {
            try
            {
                // The stream runs at the live rate: a snapshot and a live widget share it then, and the stream
                // is not started again for the other one.
                feed.Rtsp = _launch(ffmpeg, Arguments(Url(printer), LiveFps), jpeg => OnFrame(f, generation, "rtsp", jpeg));
                _log.LogInformation("bambu camera {Name}: pulling the stream", feed.Printer.Name);
            }
            catch (Exception ex)
            {
                feed.RtspState = "no-ffmpeg";
                feed.Rtsp = null;
                _log.LogWarning("bambu camera {Name}: cannot start ffmpeg: {Msg}", feed.Printer.Name, ex.Message);
            }
        }
        feed.State = StateOf(feed);
    }

    /// <summary>What the printer says about its camera stream: "disable" while it serves none, its address when it does, null when it has not said yet.</summary>
    private string? Hint(Feed feed) => _cameraStream?.Invoke(feed.Printer.Name);

    /// <summary>A picture from one of the streams: it is the newest one, and the other stream is closed.</summary>
    private void OnFrame(Feed feed, int generation, string which, byte[] jpeg)
    {
        ICameraRun? loser = null;
        lock (_gate)
        {
            if (feed.Generation != generation) return; // from a stream that was stopped since
            feed.Frame = jpeg;
            feed.FrameAt = _now();
            feed.FrameSeq++;
            feed.GotFrame = true;
            feed.State = "live";
            feed.Backoff = 0;
            if (feed.Winner == "")
            {
                feed.Winner = which;
                // the other way of serving a camera is not needed any more
                if (which == "rtsp") { loser = feed.Jpeg; feed.Jpeg = null; }
                else { loser = feed.Rtsp; feed.Rtsp = null; }
            }
        }
        loser?.Dispose();
    }

    /// <summary>The state the phone shows: the picture, or the most telling of what the streams said.</summary>
    private string StateOf(Feed feed)
    {
        if (feed.Frame is not null) return "live";
        // the address was refused: that says more than anything the streams said
        if (feed.Rejected != "") return feed.Rejected;
        var states = new List<string>();
        if (feed.RtspState != "") states.Add(feed.RtspState);
        if (feed.JpegState != "") states.Add(feed.JpegState);
        // the printer says it serves no stream ("disable"): that says more than a refused connection does
        if (Hint(feed) == "disable") states.Add("liveview");
        // ffmpeg is missing and the other way did not work either: that is the likelier reason
        if (feed.NoFfmpeg && states.Count > 0 && states.TrueForAll(s => s == "unreachable")) states.Add("no-ffmpeg");
        if (states.Count == 0) return "starting";
        var worst = states[0];
        foreach (var s in states) if (Weight(s) > Weight(worst)) worst = s;
        return worst;
    }

    /// <summary>How much a state says about what is wrong: the access code first, then the camera being off, and so on.</summary>
    private static int Weight(string state) => state switch
    {
        "auth" => 5,
        "liveview" => 4,
        "no-picture" => 3,
        "no-ffmpeg" => 2,
        _ => 1,
    };

    /// <summary>The printer's RTSP stream: rtsps://bblp:&lt;access code&gt;@&lt;address&gt;:322/streaming/live/1.</summary>
    internal static string Url(BambuPrinter p) =>
        $"rtsps://{User}:{Uri.EscapeDataString(p.AccessCode ?? "")}@{p.Host}:{RtspPort}{StreamPath}";

    /// <summary>
    /// What ffmpeg is told: the printer's stream in, JPEGs out. The printer's certificate is its own (self-signed, made
    /// for its serial number), so the check is off; the stream is on the local network and the address is never one from
    /// the internet, and nothing of it leaves this computer.
    /// </summary>
    internal static string[] Arguments(string url, int fps) =>
        ["-hide_banner", "-nostdin", "-loglevel", "error",
         "-rtsp_transport", "tcp", "-tls_verify", "0", "-i", url,
         "-an", "-sn", "-dn", "-vf", $"fps={Math.Clamp(fps, 1, LiveFps)},scale='min(1280,iw)':-2",
         "-f", "image2pipe", "-c:v", "mjpeg", "-q:v", "6", "pipe:1"];

    /// <summary>ffmpeg's last words, as the state the phone shows; the text itself never leaves this class.</summary>
    internal static string Classify(string? error)
    {
        var e = (error ?? "").ToLowerInvariant();
        // the code was refused: "method DESCRIBE failed: 401 Unauthorised"
        if (e.Contains("401") || e.Contains("unauthorised") || e.Contains("unauthorized") || e.Contains("403 forbidden")) return "auth";
        // the camera is off on the printer: without LAN Mode Liveview the path is not there
        if (e.Contains("404") || e.Contains("405") || e.Contains("501") || e.Contains("not found")) return "liveview";
        if (e.Contains("connection refused") || e.Contains("timed out") || e.Contains("no route to host") || e.Contains("unreachable")
            || e.Contains("could not resolve") || e.Contains("failed to resolve") || e.Contains("connection reset") || e.Contains("i/o error")
            || e.Contains("no such host") || e.Contains("name or service not known")) return "unreachable";
        return "no-picture";
    }

    /// <summary>The printer's own stream's last words, as the state the phone shows.</summary>
    internal static string ClassifyJpeg(string? error)
    {
        var e = (error ?? "").ToLowerInvariant();
        if (e.Contains("refused") || e.Contains("timed out") || e.Contains("no route to host") || e.Contains("unreachable")
            || e.Contains("could not resolve") || e.Contains("no such host") || e.Contains("reset") || e.Contains("closed")) return "unreachable";
        if (e.Contains("authentication") || e.Contains("handshake")) return "auth";
        return "no-picture";
    }

    public void Dispose()
    {
        List<ICameraRun> stop;
        lock (_gate)
        {
            _disposed = true;
            stop = _feeds.Values.SelectMany(f => new[] { f.Rtsp, f.Jpeg }).OfType<ICameraRun>().ToList();
            // the feeds are gone: a late address check must not start a stream nobody stops
            foreach (var f in _feeds.Values) f.Generation++;
            _feeds.Clear();
        }
        _timer.Dispose();
        foreach (var r in stop) r.Dispose();
    }
}

/// <summary>
/// A printer's own camera on port 6000 (the A1 and P1 series): TLS, then an 80-byte login packet - the user "bblp" and
/// the LAN access code, 32 bytes each, padded with zeros - and after that a 16-byte header and a JPEG picture, one after
/// another. The printer sends the picture it had buffered first, which can be old, so that one is dropped and the next
/// (a live one) is kept.
/// <para>
/// The printer's certificate is its own (self-signed, made for its serial number), so it is not checked here, the same
/// way as the RTSP stream. The address is one on the local network and the code goes into the login packet inside TLS.
/// </para>
/// </summary>
internal sealed class BambuJpegStream : ICameraRun
{
    /// <summary>The size of the login packet: 16 bytes of header and 32 bytes each for the user and the code.</summary>
    internal const int LoginSize = 80;
    /// <summary>The header in front of every picture.</summary>
    internal const int HeaderSize = 16;
    /// <summary>
    /// The status the printer answers with when it refuses the stream here (LVL_Local): it serves no camera on this
    /// port. The X1, H2, P2S and X2D series serve their camera on port 322, so their port 6000 is something else.
    /// </summary>
    internal const uint Refused = 0x0003013f;
    /// <summary>The most a picture may be: 4 MB. Anything bigger is not a picture of a camera.</summary>
    internal const int MaxPictureBytes = 4 * 1024 * 1024;

    private readonly BambuPrinter _printer;
    private readonly Action<byte[]> _onFrame;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _run;
    private volatile bool _disposed;
    private volatile bool _ended;
    private string? _error;

    public bool HasEnded => _disposed || _ended;
    public string? LastError => _error;
    /// <summary>What went wrong, as the state the phone shows (the system's own words are in its language).</summary>
    public string State { get; private set; } = "";

    public BambuJpegStream(BambuPrinter printer, Action<byte[]> onFrame)
    {
        _printer = printer;
        _onFrame = onFrame;
        _run = Task.Run(RunAsync);
    }

    private async Task RunAsync()
    {
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(_printer.Host!, BambuCamera.JpegPort, _stop.Token);
            using var ssl = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
            // the printer's certificate is its own; the server name is its serial number
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = _printer.Serial ?? _printer.Host,
                EnabledSslProtocols = SslProtocols.None,
            }, _stop.Token);
            var login = Login(_printer.AccessCode ?? "");
            await ssl.WriteAsync(login, _stop.Token);
            await ssl.FlushAsync(_stop.Token);
            var header = new byte[HeaderSize];
            var first = true;
            var odd = 0;
            while (!_stop.IsCancellationRequested)
            {
                if (!await ReadExactAsync(ssl, header, _stop.Token)) break;
                var size = BinaryPrimitives.ReadUInt32LittleEndian(header);
                var magic = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
                if (magic == Refused)
                {
                    // the printer refuses this kind of stream here: it serves no camera on this port
                    _error = "the printer serves no camera on this port";
                    State = "no-picture";
                    break;
                }
                if (size == 0 || size > MaxPictureBytes) { _error = "the picture's size is not one"; State = "no-picture"; break; }
                var picture = new byte[size];
                if (!await ReadExactAsync(ssl, picture, _stop.Token)) break;
                if (!IsJpeg(picture))
                {
                    // something else than a picture: the printer sends that now and then, but not only that
                    if (++odd > 3) { _error = "the printer sends no pictures"; State = "no-picture"; break; }
                    continue;
                }
                odd = 0;
                // the printer's buffered picture first: it can be from long ago, so it is dropped
                if (first) { first = false; continue; }
                _onFrame(picture);
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException ex) { _error = ex.Message; State = "unreachable"; }
        catch (AuthenticationException ex) { _error = ex.Message; State = "auth"; }
        catch (IOException ex) { _error = ex.Message; State = "unreachable"; }
        catch (Exception ex) { _error = ex.Message; State = "no-picture"; }
        finally { _ended = true; }
    }

    /// <summary>Whether these bytes are a JPEG picture: it opens with the mark every JPEG starts with.</summary>
    internal static bool IsJpeg(byte[] picture) => picture.Length >= 4 && picture[0] == 0xFF && picture[1] == 0xD8;

    /// <summary>The login packet: 0x40, 0x3000, two zeros, then the user and the code, 32 bytes each, padded with zeros.</summary>
    internal static byte[] Login(string code)
    {
        var packet = new byte[LoginSize];
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(0), 0x40);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), 0x3000);
        Encoding.ASCII.GetBytes("bblp").CopyTo(packet.AsSpan(16));
        Encoding.ASCII.GetBytes(code).AsSpan(0, Math.Min(code.Length, 32)).CopyTo(packet.AsSpan(48));
        return packet;
    }

    /// <summary>Reads until the buffer is full; false when the printer closed the connection.</summary>
    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken token)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), token);
            if (n <= 0) return false;
            read += n;
        }
        return true;
    }

    public void Dispose()
    {
        _disposed = true;
        try { _stop.Cancel(); } catch { }
        _stop.Dispose();
    }
}
