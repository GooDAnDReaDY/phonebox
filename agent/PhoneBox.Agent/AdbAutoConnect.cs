using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>A phone this computer connected to over Wi-Fi ADB, remembered so the agent can connect it again by itself.</summary>
/// <param name="HwSerial">The phone's own serial number (ro.serialno): the same over USB and Wi-Fi, whatever port it uses.</param>
/// <param name="Endpoint">The address and port it answered on last (as <see cref="WifiAdb.TryEndpoint"/> gives it).</param>
/// <param name="Prefer">"auto" (USB while plugged in, else Wi-Fi), "usb" (never Wi-Fi) or "wifi" (Wi-Fi even when plugged in).</param>
/// <param name="Disconnected">Settings › Disconnect was pressed: not connected again, across restarts too, until the next
/// manual Connect or a change of the phone's settings.</param>
internal sealed record RememberedPhone(string HwSerial, string? Name, string Endpoint, bool AutoConnect = true, string Prefer = "auto",
    bool Disconnected = false);

internal enum LinkState { Off, Connected, Discovering, Connecting, Reconnecting, AuthFailed, IdentityMismatch }

/// <summary>
/// Settings › Phone connection › Wi-Fi ADB, automatically: remembers the phones connected there and runs <c>adb connect</c>
/// again when one drops off (#auto-connect). It is driven by <see cref="AdbReverse"/>'s round (no loop of its own), tries a
/// phone at once and then with growing, jittered waits, and finds a phone whose Wireless debugging port changed through
/// adb's mDNS list. Only remembered phones are ever connected, only at a local or Tailscale address, and only kept once
/// the phone at that address reports the remembered serial number. Trust stays with adb's own pairing: nothing secret is
/// stored here.
/// </summary>
public sealed partial class AdbAutoConnect
{
    internal const long FirstRetryMs = 5_000;
    internal const long MaxRetryMs = 300_000;
    internal const double JitterShare = 0.25;

    private readonly ConfigStore _cfg;
    private readonly ILogger _log;
    private readonly object _lock = new();
    private List<RememberedPhone> _phones;
    private readonly Dictionary<string, Live> _live = new(StringComparer.Ordinal);
    private long _mdnsNextAt;
    private int _mdnsFailures;

    /// <summary>Runs adb with these arguments and returns its standard output (tests replace it; exit codes don't count).</summary>
    internal Func<string, IReadOnlyList<string>, CancellationToken, Task<string>> Run { get; init; } =
        (adb, args, ct) => AdbReverse.Adb(adb, args, ct, anyExit: true);

    /// <summary>A number from 0 to 1 for the jitter (tests fix it).</summary>
    internal Func<double> Random01 { get; init; } = System.Random.Shared.NextDouble;

    public AdbAutoConnect(ConfigStore cfg, ILogger<AdbAutoConnect> log)
    {
        _cfg = cfg;
        _log = log;
        _phones = Load();
    }

    private sealed class Live
    {
        public LinkState State = LinkState.Off;
        public string? Via;
        public int Failures;
        public long NextAt;
        public string? ErrorKind;
        public bool EverConnected;
        public string? BadEndpoint; // an address where another phone answered: not tried again
        public Task? InFlight;
        public CancellationTokenSource? Cancel;
    }

    internal string StorePath => Path.Combine(Path.GetDirectoryName(_cfg.Path) ?? AppPaths.ConfigDir, "wifi-adb-phones.json");

    internal IReadOnlyList<RememberedPhone> Phones { get { lock (_lock) return _phones.ToArray(); } }
    internal bool HasPhones { get { lock (_lock) return _phones.Count > 0; } }

    private List<RememberedPhone> Load()
    {
        try
        {
            if (!File.Exists(StorePath)) return [];
            var list = JsonSerializer.Deserialize<List<RememberedPhone>>(File.ReadAllText(StorePath), ConfigStore.ReadOpts) ?? [];
            // a hand-edited file: only well-formed entries, each phone once
            return list.Where(p => p is not null && IsHwSerial(p.HwSerial) && WifiAdb.TryEndpoint(p.Endpoint, out _))
                .Select(p => p with { Prefer = NormalizePrefer(p.Prefer), Name = Clip(p.Name) })
                .DistinctBy(p => p.HwSerial, StringComparer.Ordinal).Take(MaxPhones).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _log.LogWarning("Wi-Fi ADB: could not read the remembered phones ({Message})", ex.Message);
            return [];
        }
    }

    /// <summary>
    /// Writes <paramref name="phones"/> to the file; false (and logged) when that failed. Written to an owner-only .tmp
    /// first and then renamed over the file, so a write that fails halfway leaves the previous list as it was.
    /// </summary>
    private bool Save(List<RememberedPhone>? phones = null)
    {
        var tmp = StorePath + ".tmp";
        try
        {
            AppPaths.WriteAllTextPrivate(tmp, JsonSerializer.Serialize(phones ?? _phones, ConfigStore.WriteOpts));
            File.Move(tmp, StorePath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning("Wi-Fi ADB: could not save the remembered phones ({Message})", ex.Message);
            try { File.Delete(tmp); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            return false;
        }
    }

    internal const int MaxPhones = 20;

    internal static string NormalizePrefer(string? prefer) => prefer?.Trim().ToLowerInvariant() switch
    {
        "usb" => "usb",
        "wifi" => "wifi",
        _ => "auto",
    };

    /// <summary>What Android's ro.serialno looks like: letters, digits and a few separators, nothing adb could read as an option.</summary>
    internal static bool IsHwSerial(string? serial) => serial is { Length: > 0 and <= 64 } && serial[0] != '-'
        && serial.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static string? Clip(string? name)
    {
        var text = name?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        text = new string(text.Where(c => !char.IsControl(c)).ToArray());
        return text.Length > 60 ? text[..60] : text;
    }

    private Live LiveOf(string hw) => _live.TryGetValue(hw, out var live) ? live : _live[hw] = new Live();

    /// <summary>A manual Connect worked: remember the phone (or its new address), and start over with its retries.</summary>
    internal void Remember(string hwSerial, string? name, string endpoint)
    {
        if (!IsHwSerial(hwSerial) || !WifiAdb.TryEndpoint(endpoint, out var address)) return;
        lock (_lock)
        {
            var i = _phones.FindIndex(p => p.HwSerial == hwSerial);
            if (i >= 0) _phones[i] = _phones[i] with { Endpoint = address, Name = Clip(name) ?? _phones[i].Name, Disconnected = false };
            else
            {
                if (_phones.Count >= MaxPhones) _phones.RemoveAt(0);
                _phones.Add(new RememberedPhone(hwSerial, Clip(name), address));
            }
            var live = LiveOf(hwSerial);
            live.Failures = 0;
            live.NextAt = 0;
            live.ErrorKind = null;
            live.BadEndpoint = null;
            Save();
        }
        _log.LogInformation("Wi-Fi ADB: remembered {Name} at {Address}", Clip(name) ?? hwSerial, address);
    }

    /// <summary>
    /// A manual Connect without "Remember this phone" reached a phone remembered before: a Disconnect ends there too (as a
    /// Connect with the box ticked does), and its retries start over. True when the phone is remembered.
    /// </summary>
    internal bool Reconnected(string hwSerial)
    {
        lock (_lock)
        {
            var i = _phones.FindIndex(p => p.HwSerial == hwSerial);
            if (i < 0) return false;
            var live = LiveOf(hwSerial);
            live.Failures = 0;
            live.NextAt = 0;
            live.ErrorKind = null;
            if (!_phones[i].Disconnected) return true;
            var changed = _phones.ToList();
            changed[i] = changed[i] with { Disconnected = false };
            // not saved: the page still shows it disconnected, and the next start leaves it so; nothing half-done
            if (Save(changed)) _phones[i] = changed[i];
            return true;
        }
    }

    internal enum ChangeResult { Done, NotRemembered, SaveFailed, AdbFailed }

    /// <summary>
    /// Settings › Phone connection: the phone's own switch and its USB / Wi-Fi choice. Applied only once saved, so what the
    /// page shows is what the next start uses.
    /// </summary>
    internal ChangeResult Update(string hwSerial, bool? autoConnect, string? prefer)
    {
        lock (_lock)
        {
            var i = _phones.FindIndex(p => p.HwSerial == hwSerial);
            if (i < 0) return ChangeResult.NotRemembered;
            var p = _phones[i];
            var changed = _phones.ToList();
            // a change is a fresh start: no waiting out an earlier failure, and a Disconnect is over
            changed[i] = p with { AutoConnect = autoConnect ?? p.AutoConnect, Prefer = prefer is null ? p.Prefer : NormalizePrefer(prefer), Disconnected = false };
            if (!Save(changed)) return ChangeResult.SaveFailed;
            _phones[i] = changed[i];
            var live = LiveOf(hwSerial);
            live.Failures = 0;
            live.NextAt = 0;
            if (_phones[i].AutoConnect == false) CancelLocked(live);
            return ChangeResult.Done;
        }
    }

    /// <summary>
    /// Forgets the phone: no more retries, and its pending one is cancelled. Only once the file no longer lists it: a
    /// Forget that could not be saved would bring the phone back at the next start, so it changes nothing and says so.
    /// </summary>
    internal ChangeResult Forget(string hwSerial)
    {
        lock (_lock)
        {
            if (!_phones.Any(p => p.HwSerial == hwSerial)) return ChangeResult.NotRemembered;
            var rest = _phones.Where(p => p.HwSerial != hwSerial).ToList();
            if (!Save(rest)) return ChangeResult.SaveFailed;
            _phones.Clear();
            _phones.AddRange(rest);
            if (_live.Remove(hwSerial, out var live)) CancelLocked(live);
        }
        _log.LogInformation("Wi-Fi ADB: forgot {Serial}", hwSerial);
        return ChangeResult.Done;
    }

    /// <summary>
    /// Settings › Disconnect: adb lets go of the phone's Wi-Fi connections, and the agent leaves it disconnected until the next
    /// manual Connect or a change of its settings, across restarts too. Like a change, only once saved: a Disconnect the next
    /// start would undo changes nothing and says so. When adb could not be asked (it timed out or failed to start) the phone
    /// is still left alone, but the answer says the connection may remain, so the page can offer Disconnect again.
    /// </summary>
    internal async Task<ChangeResult> DisconnectAsync(string hwSerial, string adb, IEnumerable<string> networkSerials, CancellationToken ct)
    {
        RememberedPhone phone;
        lock (_lock)
        {
            var i = _phones.FindIndex(p => p.HwSerial == hwSerial);
            if (i < 0) return ChangeResult.NotRemembered;
            var changed = _phones.ToList();
            changed[i] = changed[i] with { Disconnected = true };
            if (!Save(changed)) return ChangeResult.SaveFailed;
            phone = _phones[i] = changed[i];
            var live = LiveOf(hwSerial);
            CancelLocked(live);
            SetState(phone, live, LinkState.Off, null);
        }
        var failed = false;
        // "no such device" for a name adb already dropped is no failure: only adb itself not answering is
        foreach (var serial in networkSerials.Append(phone.Endpoint).Distinct(StringComparer.Ordinal))
        {
            try { await Run(adb, ["disconnect", serial], ct); }
            catch (Exception ex) when (ex is IOException or TimeoutException or System.ComponentModel.Win32Exception) { failed = true; }
        }
        return failed ? ChangeResult.AdbFailed : ChangeResult.Done;
    }

    private static void CancelLocked(Live live)
    {
        try { live.Cancel?.Cancel(); }
        catch (ObjectDisposedException) { }
        live.Cancel = null;
        live.InFlight = null;
    }

    /// <summary>
    /// One look, from <see cref="AdbReverse"/>'s round: <paramref name="attached"/> is adb's device list with each state,
    /// <paramref name="hw"/> the serial number of each attached device that reported one. Starts at most one connect per
    /// phone and does not wait for it.
    /// </summary>
    internal void Tick(string adb, IReadOnlyList<(string Serial, string State)> attached, IReadOnlyDictionary<string, string> hw, CancellationToken ct)
    {
        var settings = _cfg.Get();
        var autoOn = settings.WifiAdb.AutoConnect;
        var now = AdbReverse.Clock();
        lock (_lock)
        {
            foreach (var phone in _phones)
            {
                var live = LiveOf(phone.HwSerial);
                bool Mine(string serial) => hw.TryGetValue(serial, out var h) ? h == phone.HwSerial : serial == phone.HwSerial;
                var online = attached.Where(a => a.State == "device").Select(a => a.Serial).Where(Mine).ToArray();
                var overWifi = online.Any(AgentConfig.IsNetworkSerial);
                var overUsb = online.Any(s => !AgentConfig.IsNetworkSerial(s));
                if (overWifi)
                {
                    live.Failures = 0;
                    live.EverConnected = true;
                    live.ErrorKind = null;
                    SetState(phone, live, LinkState.Connected, "Wi-Fi");
                    continue;
                }
                // adb has the address but the phone hasn't accepted this computer (its key was revoked on the phone)
                if (attached.Any(a => a.Serial == phone.Endpoint && a.State == "unauthorized"))
                {
                    live.ErrorKind = "notPaired";
                    SetState(phone, live, LinkState.AuthFailed, overUsb ? "USB" : null);
                    continue;
                }
                if (!autoOn || !phone.AutoConnect || phone.Disconnected || phone.Prefer == "usb" || (overUsb && phone.Prefer == "auto")
                    || !Wanted(phone, settings, hw))
                {
                    CancelLocked(live);
                    if (overUsb) live.ErrorKind = null;
                    SetState(phone, live, overUsb ? LinkState.Connected : LinkState.Off, overUsb ? "USB" : null);
                    continue;
                }
                if (live.InFlight is { IsCompleted: false } || now < live.NextAt) continue;
                var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
                live.Cancel = cancel;
                var task = Task.Run(() => AttemptAsync(phone, adb, cancel), CancellationToken.None);
                live.InFlight = task;
                _running.Add(task);
                _ = task.ContinueWith(t => { lock (_lock) _running.Remove(t); }, CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            foreach (var gone in _live.Keys.Except(_phones.Select(p => p.HwSerial)).ToList()) _live.Remove(gone);
        }
    }

    private readonly HashSet<Task> _running = [];

    /// <summary>
    /// Whether the agent would use this phone at all: not ignored (by any serial it is known by), and, when "Phone to use"
    /// names one, the phone it names. Anything else is never connected, so it can't become the panel over Wi-Fi.
    /// </summary>
    internal static bool Wanted(RememberedPhone phone, AgentConfig settings, IReadOnlyDictionary<string, string> hw)
    {
        bool Mine(string serial) => serial == phone.HwSerial || serial == phone.Endpoint
            || (hw.TryGetValue(serial, out var h) && h == phone.HwSerial);
        if (settings.IgnoredDeviceSerials.Any(Mine)) return false;
        return string.IsNullOrEmpty(settings.DeviceSerial) || Mine(settings.DeviceSerial);
    }

    /// <summary>One automatic attempt at a time: phones that are due wait their turn (a manual request does not).</summary>
    private readonly SemaphoreSlim _turn = new(1, 1);

    /// <summary>Waits for the attempts that are running, those of forgotten phones too (tests).</summary>
    internal Task Settled()
    {
        lock (_lock) return Task.WhenAll(_running.ToArray());
    }

    private async Task AttemptAsync(RememberedPhone phone, string adb, CancellationTokenSource cancel)
    {
        using var owned = cancel;
        var ct = cancel.Token;
        try { await _turn.WaitAsync(ct); }
        catch (OperationCanceledException) { return; }
        // a manual Pair or Connect is running: this phone is tried on the next round instead (no failure counted). Taken and
        // published together (see YieldToManual), so a manual request can't find it taken before _holding says by whom.
        lock (_gateLock)
        {
            if (!WifiAdb.Gate.Wait(0)) { _turn.Release(); return; }
            _holding = cancel;
        }
        try
        {
            lock (_lock)
            {
                if (!Current(phone, out var live) || ct.IsCancellationRequested) return;
                SetState(phone, live, live.EverConnected ? LinkState.Reconnecting : LinkState.Connecting, null);
            }
            string? bad;
            lock (_lock) bad = LiveOf(phone.HwSerial).BadEndpoint;
            var kind = phone.Endpoint == bad ? "identityMismatch" : await ConnectAndCheckAsync(adb, phone, phone.Endpoint, ct);
            if (kind is null) { Connected(phone, phone.Endpoint); return; }
            if (kind == "notPaired") { Failed(phone, LinkState.AuthFailed, kind, MaxRetryMs); return; }
            // the phone may be on another port (Wireless debugging turned off and on), or at another address: ask mDNS
            lock (_lock) if (Current(phone, out var live)) SetState(phone, live, LinkState.Discovering, null);
            foreach (var found in await DiscoverAsync(adb, phone.HwSerial, ct))
            {
                if (found == phone.Endpoint || found == bad) continue;
                var again = await ConnectAndCheckAsync(adb, phone, found, ct);
                if (again is null) { Connected(phone, found); return; }
                if (again == "notPaired") { Failed(phone, LinkState.AuthFailed, again, MaxRetryMs); return; }
            }
            Failed(phone, kind == "identityMismatch" ? LinkState.IdentityMismatch : LinkState.Reconnecting, kind, null);
        }
        catch (OperationCanceledException) { } // forgotten, disconnected, turned off, or the agent is stopping
        catch (Exception ex) when (ex is IOException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            Failed(phone, LinkState.Reconnecting, "adb", null);
        }
        finally
        {
            lock (_gateLock)
            {
                _holding = null;
                WifiAdb.Gate.Release();
            }
            _turn.Release();
        }
    }

    private CancellationTokenSource? _holding;
    private readonly object _gateLock = new();

    /// <summary>
    /// A manual Pair or Connect found the gate taken: if an automatic attempt holds it, that attempt is cancelled (it is
    /// tried again on a later round) and true is returned, so the manual one waits for the gate instead of answering "busy";
    /// also true when the automatic attempt has let go meanwhile. False only while another manual request holds it.
    /// </summary>
    internal bool YieldToManual()
    {
        lock (_gateLock)
        {
            if (_holding is null) return WifiAdb.Gate.CurrentCount > 0;
            try { _holding.Cancel(); }
            catch (ObjectDisposedException) { }
            return true;
        }
    }

    /// <summary>The phone is still remembered as it was when the attempt started (not forgotten, not changed meanwhile).</summary>
    private bool Current(RememberedPhone phone, out Live live)
    {
        live = LiveOf(phone.HwSerial);
        return _phones.Any(p => p.HwSerial == phone.HwSerial && !p.Disconnected);
    }

    /// <summary>Null when adb connected to <paramref name="endpoint"/> and the phone there is this one, else the kind of failure.</summary>
    private async Task<string?> ConnectAndCheckAsync(string adb, RememberedPhone phone, string endpoint, CancellationToken ct)
    {
        string output;
        try { output = await Run(adb, ["connect", endpoint], ct); }
        catch (TimeoutException) { return "unreachable"; }
        if (WifiAdb.ConnectFailure(output) is { } kind) return kind;
        // whoever answers at an address is not trusted for it: the serial number must be the remembered one
        var serial = (await Run(adb, ["-s", endpoint, "shell", "getprop", "ro.serialno"], ct)).Trim();
        if (serial == phone.HwSerial) return null;
        _log.LogWarning("Wi-Fi ADB: another device answered at {Address}; disconnected", endpoint);
        try { await Run(adb, ["disconnect", endpoint], ct); }
        catch (Exception ex) when (ex is IOException or TimeoutException) { }
        lock (_lock) if (endpoint == phone.Endpoint) LiveOf(phone.HwSerial).BadEndpoint = endpoint;
        return "identityMismatch";
    }

    /// <summary>
    /// The addresses adb's mDNS list gives for this phone's Wireless debugging (<c>adb-&lt;serial&gt;-&lt;id&gt;</c>), local or
    /// Tailscale only. The list is asked for at most once per wait, shared by all phones, with its own back-off.
    /// </summary>
    private async Task<IReadOnlyList<string>> DiscoverAsync(string adb, string hwSerial, CancellationToken ct)
    {
        lock (_lock)
        {
            if (AdbReverse.Clock() < _mdnsNextAt) return _mdnsLast.GetValueOrDefault(hwSerial) ?? [];
        }
        string output;
        try { output = await Run(adb, ["mdns", "services"], ct); }
        catch (Exception ex) when (ex is IOException or TimeoutException) { output = ""; }
        var found = ParseMdns(output);
        lock (_lock)
        {
            _mdnsLast = found;
            _mdnsFailures = found.Count == 0 ? _mdnsFailures + 1 : 0;
            _mdnsNextAt = AdbReverse.Clock() + Math.Min(FirstRetryMs << Math.Min(_mdnsFailures, 6), MaxRetryMs);
        }
        return found.GetValueOrDefault(hwSerial) ?? [];
    }

    private Dictionary<string, string[]> _mdnsLast = [];

    /// <summary>serial number -> addresses, from <c>adb mdns services</c>; lines that aren't a TLS connect service at an allowed address are left out.</summary>
    internal static Dictionary<string, string[]> ParseMdns(string output)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var line in output.Split('\n', StringSplitOptions.TrimEntries))
        {
            var m = MdnsLine().Match(line);
            if (!m.Success || !IsHwSerial(m.Groups["hw"].Value) || !WifiAdb.TryEndpoint(m.Groups["ep"].Value, out var address)) continue;
            var list = map.TryGetValue(m.Groups["hw"].Value, out var l) ? l : map[m.Groups["hw"].Value] = [];
            if (!list.Contains(address)) list.Add(address);
        }
        return map.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray(), StringComparer.Ordinal);
    }

    [GeneratedRegex(@"^adb-(?<hw>\S+)-[A-Za-z0-9]+\s+_adb-tls-connect\._tcp\.?\s+(?<ep>\S+)$", RegexOptions.CultureInvariant)]
    private static partial Regex MdnsLine();

    private void Connected(RememberedPhone phone, string endpoint)
    {
        lock (_lock)
        {
            if (!Current(phone, out var live)) return;
            live.Failures = 0;
            live.NextAt = 0;
            live.ErrorKind = null;
            live.EverConnected = true;
            if (endpoint != phone.Endpoint)
            {
                var i = _phones.FindIndex(p => p.HwSerial == phone.HwSerial);
                if (i >= 0) { _phones[i] = _phones[i] with { Endpoint = endpoint }; Save(); }
                live.BadEndpoint = null;
            }
            SetState(phone, live, LinkState.Connected, "Wi-Fi");
        }
    }

    private void Failed(RememberedPhone phone, LinkState state, string kind, long? waitMs)
    {
        lock (_lock)
        {
            if (!Current(phone, out var live)) return;
            live.Failures++;
            live.ErrorKind = kind;
            live.NextAt = AdbReverse.Clock() + Jittered(waitMs ?? RetryMs(live.Failures));
            SetState(phone, live, state, null);
        }
    }

    /// <summary>The wait after the <paramref name="failures"/>-th failure in a row: 5 s, doubling, at most 5 minutes.</summary>
    internal static long RetryMs(int failures) => Math.Min(FirstRetryMs << Math.Clamp(failures - 1, 0, 10), MaxRetryMs);

    /// <summary>±25 %, so phones (and computers) that lost the network together don't all try again in the same second.</summary>
    internal long Jittered(long ms) => (long)(ms * (1 - JitterShare + 2 * JitterShare * Random01()));

    private void SetState(RememberedPhone phone, Live live, LinkState state, string? via)
    {
        live.Via = via;
        if (live.State == state) return;
        live.State = state;
        // state changes only: a phone that stays away is not logged on every retry
        _log.LogInformation("Wi-Fi ADB: {Name} {State}{Kind}", phone.Name ?? phone.HwSerial, state,
            live.ErrorKind is { } kind && state is not LinkState.Connected ? $" ({kind})" : "");
    }

    /// <summary>For /api/info: each remembered phone with how it is doing.</summary>
    internal object Snapshot()
    {
        var now = AdbReverse.Clock();
        lock (_lock)
        {
            return new
            {
                autoConnect = _cfg.Get().WifiAdb.AutoConnect,
                phones = _phones.Select(p =>
                {
                    var live = LiveOf(p.HwSerial);
                    return new
                    {
                        hwSerial = p.HwSerial,
                        name = p.Name,
                        endpoint = p.Endpoint,
                        autoConnect = p.AutoConnect,
                        prefer = p.Prefer,
                        state = StateName(live.State),
                        via = live.Via,
                        suppressed = p.Disconnected,
                        errorKind = live.ErrorKind,
                        retryInSeconds = live.NextAt > now && live.State is not LinkState.Connected and not LinkState.Off ? (live.NextAt - now + 999) / 1000 : 0,
                    };
                }).ToArray(),
            };
        }
    }

    internal LinkState StateOf(string hwSerial) { lock (_lock) return LiveOf(hwSerial).State; }

    internal static string StateName(LinkState state) => state switch
    {
        LinkState.Connected => "connected",
        LinkState.Discovering => "discovering",
        LinkState.Connecting => "connecting",
        LinkState.Reconnecting => "reconnecting",
        LinkState.AuthFailed => "authFailed",
        LinkState.IdentityMismatch => "identityMismatch",
        _ => "off",
    };

    /// <summary>
    /// Which attached devices the agent sets up, given the remembered phones. A device of no remembered phone is chosen as
    /// before (<see cref="AgentConfig.UsesUsbDevice"/>). For a remembered one: "Phone to use" may name its serial number,
    /// so it follows the phone across Wi-Fi ports; its Wi-Fi connection counts even with "all phones"; and when it is
    /// attached both ways only the transport its USB / Wi-Fi choice picks is used (once, however adb lists it).
    /// </summary>
    internal static string[] Choose(string[] devices, AgentConfig settings, IReadOnlyDictionary<string, string> hw, IReadOnlyList<RememberedPhone> phones)
    {
        if (phones.Count == 0) return devices.Where(settings.UsesUsbDevice).ToArray();
        string? HwOf(string serial) => hw.TryGetValue(serial, out var h) ? h : null;
        RememberedPhone? PhoneOf(string serial) =>
            HwOf(serial) is { } h ? phones.FirstOrDefault(p => p.HwSerial == h)
            : AgentConfig.IsNetworkSerial(serial) ? null : phones.FirstOrDefault(p => p.HwSerial == serial);
        var pinned = settings.DeviceSerial;
        // a phone ignored by any of its serials (its serial number, its USB or a Wi-Fi one) is ignored on every transport,
        // as before Wi-Fi ADB: an ignored phone must not come back as 192.168.x.y:port
        var ignoredHw = settings.IgnoredDeviceSerials.Select(s => HwOf(s) ?? s).ToHashSet(StringComparer.Ordinal);
        // a transport that is ignored, or that "Phone to use" leaves out, is never used, so it must not push the phone's
        // other transport aside either: only the eligible ones are ranked
        bool Eligible(string serial, RememberedPhone phone) =>
            !settings.IgnoredDeviceSerials.Contains(serial, StringComparer.Ordinal) && !ignoredHw.Contains(phone.HwSerial)
            && (string.IsNullOrEmpty(pinned) || pinned == serial || pinned == phone.HwSerial);
        var chosen = new List<string>();
        foreach (var d in devices)
        {
            var phone = PhoneOf(d);
            if (phone is null) { if (settings.UsesUsbDevice(d)) chosen.Add(d); continue; }
            if (!Eligible(d, phone)) continue;
            // "Phone to use" naming this very transport wins over the USB / Wi-Fi choice (its other transports aren't
            // eligible); naming the serial number instead follows the phone, and the choice decides
            if (pinned == d && pinned != phone.HwSerial) { chosen.Add(d); continue; }
            var net = AgentConfig.IsNetworkSerial(d);
            var same = devices.Where(x => x != d && PhoneOf(x)?.HwSerial == phone.HwSerial && Eligible(x, phone)).ToArray();
            var usbToo = same.Any(x => !AgentConfig.IsNetworkSerial(x));
            var wifiToo = same.Any(AgentConfig.IsNetworkSerial);
            if (net && (phone.Prefer == "usb" || (phone.Prefer == "auto" && usbToo))) continue;
            if (!net && phone.Prefer == "wifi" && wifiToo) continue;
            // adb may list one Wi-Fi connection twice (by address and by its mDNS name): the remembered address, else the first
            if (net)
            {
                var nets = devices.Where(x => AgentConfig.IsNetworkSerial(x) && PhoneOf(x)?.HwSerial == phone.HwSerial && Eligible(x, phone)).ToArray();
                if (d != (nets.Contains(phone.Endpoint) ? phone.Endpoint : nets[0])) continue;
            }
            chosen.Add(d);
        }
        return chosen.ToArray();
    }
}
