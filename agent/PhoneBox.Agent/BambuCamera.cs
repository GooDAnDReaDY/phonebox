using Microsoft.Extensions.Logging;

namespace PhoneBox.Agent;

/// <summary>
/// A Bambu Lab printer's camera (the X1, H2, P2S and X2D series): the picture ffmpeg pulls from the printer's own stream
/// on the local network (port 322, TLS, the user "bblp" and the LAN access code as the password). The address, the code and
/// the stream itself stay on this computer: the phone gets the picture and a kind of state, never the address or the code.
/// The printer serves its camera only with LAN Mode Liveview on (Settings › Network on the printer).
/// </summary>
public sealed class BambuCamera : IDisposable
{
    public const string WidgetType = "bambu";
    /// <summary>The port the printer serves its camera stream on.</summary>
    public const int Port = 322;
    /// <summary>The user name the printer wants; the LAN access code is the password.</summary>
    public const string User = "bblp";
    /// <summary>The path of the live stream.</summary>
    public const string StreamPath = "/streaming/live/1";
    /// <summary>A camera stops this long after the last request.</summary>
    internal const long KeepMs = 10_000;
    /// <summary>No picture for this long: ffmpeg is restarted.</summary>
    internal const long StallMs = 20_000;
    internal const long MaxBackoffMs = 60_000;
    /// <summary>The pictures a second the printer sends: one for a snapshot, a few for the live view.</summary>
    internal const int SnapshotFps = 1, LiveFps = 3;
    /// <summary>The most printers whose cameras are pulled at the same time.</summary>
    internal const int MaxRunning = 2;

    /// <summary>Starts ffmpeg for a printer's camera; the frames go to the callback. Replaceable, so the tests never start a process.</summary>
    internal delegate ICameraRun Launcher(string ffmpeg, string[] args, Action<byte[]> onFrame);

    private readonly ConfigStore _config;
    private readonly ILogger<BambuCamera> _log;
    private readonly Launcher _launch;
    private readonly Func<long> _now;
    private readonly Func<string?> _findFfmpeg;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Feed> _feeds = new(StringComparer.Ordinal);
    private readonly System.Threading.Timer _timer;
    private bool _disposed;

    public BambuCamera(ConfigStore config, ILogger<BambuCamera> log) : this(config, log, null, null, null) { }

    internal BambuCamera(ConfigStore config, ILogger<BambuCamera> log, Launcher? launch, Func<long>? now, Func<string?>? findFfmpeg, bool timer = true)
    {
        _config = config;
        _log = log;
        _launch = launch ?? ((ffmpeg, args, onFrame) => FfmpegRun.Start(ffmpeg, args, onFrame));
        _now = now ?? (() => Environment.TickCount64);
        _findFfmpeg = findFfmpeg ?? (() => CameraFeeds.FindFfmpeg(_config.Get().Cameras.Ffmpeg));
        _timer = new System.Threading.Timer(_ => { try { Tick(); } catch (Exception ex) { _log.LogDebug("bambu camera: {Msg}", ex.Message); } }, null,
            timer ? 1000 : Timeout.Infinite, timer ? 1000 : Timeout.Infinite);
    }

    private sealed class Feed(string name, string url, int fps)
    {
        public string Name = name;
        public string Url = url;
        public int Fps = fps;
        public ICameraRun? Run;
        public byte[]? Frame;
        public long FrameAt, StartedAt, WantedUntil, RetryAt, Backoff;
        /// <summary>Counts the pictures, so a panel that already has the latest one isn't sent it again.</summary>
        public long FrameSeq;
        /// <summary>Which start the running ffmpeg is: a stopped one's last buffered frame mustn't count for the next.</summary>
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
        ICameraRun? stale = null;
        try
        {
            lock (_gate)
            {
                var cfg = _config.Get();
                if (!cfg.Bambu.Enabled) return (404, null, "off");
                // only a widget of this kind, on an enabled page this phone shows, may ask for a picture
                if (PanelWidgets.Find(cfg, deviceId, widgetKey, WidgetType) is not { } widget) return (404, null, "unknown");
                var camera = widget.Str("camera") ?? "off";
                if (camera == "off") return (404, null, "off");
                var name = (printer ?? "").Trim();
                var p = cfg.Bambu.Printers.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (p is null) return (404, null, "notFound");
                // the address and the code are needed for the stream; without them there is nothing to pull
                if (string.IsNullOrEmpty(p.Host) || string.IsNullOrEmpty(p.AccessCode)) return (404, null, "config");
                if (_disposed) return (503, null, "starting");
                var url = Url(p);
                var fps = camera == "live" ? LiveFps : SnapshotFps;
                // a feed started for other settings (the config file edited by hand, before SettingsSaved ran) is never
                // served under this printer's rules: it starts over
                if (_feeds.TryGetValue(name, out var old) && (old.Url != url || old.Fps != fps))
                {
                    stale = old.Run;
                    _feeds.Remove(name);
                }
                if (!_feeds.TryGetValue(name, out var feed))
                {
                    if (_feeds.Count >= MaxRunning) return (503, null, "busy");
                    _feeds[name] = feed = new Feed(name, url, fps);
                }
                feed.WantedUntil = now + KeepMs;
                if (feed.Run is null && now >= feed.RetryAt) StartLocked(feed, now);
                if (feed.Frame is { } jpeg)
                {
                    // this phone's widget already has this picture: 204, nothing to download or decode again
                    var asker = (deviceId ?? "") + "\n" + widgetKey + "\n" + name;
                    if (!fresh && feed.Served.TryGetValue(asker, out var had) && had == feed.FrameSeq) return (204, null, "live");
                    if (feed.Served.Count > 64) feed.Served.Clear(); // a few phones and widgets at most; never grows without bound
                    feed.Served[asker] = feed.FrameSeq;
                    return (200, jpeg, "live");
                }
                return (503, null, feed.State);
            }
        }
        finally { stale?.Dispose(); }
    }

    /// <summary>
    /// Once a second: stops a camera nobody asks for, and restarts a stalled or ended ffmpeg (with a growing wait).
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
                    if (feed.Run is not null) { stop.Add(feed.Run); _log.LogInformation("bambu camera {Name}: stopped (not on screen)", feed.Name); }
                    _feeds.Remove(name);
                    continue;
                }
                if (feed.Run is { } run)
                {
                    var ended = run.HasEnded;
                    var stalled = now - (feed.GotFrame ? feed.FrameAt : feed.StartedAt) > StallMs;
                    if (!ended && !stalled) continue;
                    // ffmpeg can wait on a printer that is not there for a long time without a word, so silence before any
                    // picture counts as unreachable
                    feed.State = run.LastError is { } said ? Classify(said) : feed.GotFrame ? "no-picture" : "unreachable";
                    _log.LogInformation("bambu camera {Name}: {What} ({Detail})", feed.Name, ended ? "ffmpeg ended" : "no picture for a while",
                        CameraFeeds.Mask(run.LastError ?? "", feed.Url));
                    stop.Add(run);
                    feed.Run = null;
                    feed.Generation++;
                    feed.Frame = null;
                    feed.Backoff = Math.Min(MaxBackoffMs, feed.Backoff == 0 ? 2000 : feed.Backoff * 2);
                    feed.RetryAt = now + feed.Backoff;
                }
                else if (now >= feed.RetryAt) StartLocked(feed, now);
            }
        }
        foreach (var r in stop) r.Dispose();
    }

    private void StartLocked(Feed feed, long now)
    {
        var ffmpeg = _findFfmpeg();
        if (ffmpeg is null) { feed.State = "no-ffmpeg"; feed.RetryAt = now + 10_000; return; }
        try
        {
            feed.StartedAt = now;
            // a state that names a failure stays until a picture arrives: the phone shows why it is not working
            if (feed.State is not ("no-picture" or "unreachable" or "auth" or "liveview")) feed.State = "starting";
            var f = feed;
            var generation = ++feed.Generation;
            feed.GotFrame = false;
            feed.Run = _launch(ffmpeg, Arguments(feed.Url, feed.Fps), jpeg =>
            {
                lock (_gate)
                {
                    if (f.Generation != generation || f.Run is null) return; // from an ffmpeg that was stopped since
                    f.Frame = jpeg; f.FrameAt = _now(); f.FrameSeq++; f.GotFrame = true; f.State = "live"; f.Backoff = 0;
                }
            });
            _log.LogInformation("bambu camera {Name}: started", feed.Name);
        }
        catch (Exception ex)
        {
            feed.Run = null;
            feed.State = "no-ffmpeg";
            feed.RetryAt = now + 10_000;
            _log.LogWarning("bambu camera {Name}: cannot start ffmpeg: {Msg}", feed.Name, ex.Message);
        }
    }

    /// <summary>The printer's stream: rtsps://bblp:&lt;access code&gt;@&lt;address&gt;:322/streaming/live/1.</summary>
    internal static string Url(BambuPrinter p) =>
        $"rtsps://{User}:{Uri.EscapeDataString(p.AccessCode ?? "")}@{p.Host}:{Port}{StreamPath}";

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

    public void Dispose()
    {
        List<ICameraRun> stop;
        lock (_gate)
        {
            _disposed = true;
            stop = _feeds.Values.Select(f => f.Run).OfType<ICameraRun>().ToList();
            _feeds.Clear();
        }
        _timer.Dispose();
        foreach (var r in stop) r.Dispose();
    }
}
