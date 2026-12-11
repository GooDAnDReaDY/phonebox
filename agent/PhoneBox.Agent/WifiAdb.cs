using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;

namespace PhoneBox.Agent;

/// <summary>
/// Settings › Phone connection › Wi-Fi ADB: pairs this computer with Android 11+ Wireless debugging by its six-digit code,
/// and connects adb to the phone's debugging port, so the app updater can install over Wi-Fi. Local only: the paths are on
/// neither the Wi-Fi allow-list (Lan.cs) nor the USB tunnel's, so <see cref="RequestGate"/> keeps them to the settings page.
/// The address must be a local IP address; the code goes to adb on standard input and is never logged, kept or sent back.
/// </summary>
internal static partial class WifiAdb
{
    /// <param name="Remember">After a Connect: remember the phone, so the agent connects it again by itself (opt-in: default no).</param>
    internal sealed record Request(string? Address, string? Code = null, bool? Remember = null);

    /// <summary>Body of the remembered-phone actions: the phone's serial number, and for an update its switch and USB / Wi-Fi choice.</summary>
    internal sealed record PhoneRequest(string? HwSerial, bool? AutoConnect = null, string? Prefer = null);

    /// <summary>What a request came to: <see cref="ErrorKind"/> is one of the fixed kinds below, never adb's text.</summary>
    /// <param name="Remembered">After a Connect: the phone is a remembered one now (just remembered, or remembered before).</param>
    internal sealed record Outcome(bool Ok, string? ErrorKind = null, bool Remembered = false)
    {
        public string? Error => ErrorKind is { } kind ? Messages.GetValueOrDefault(kind) : null;
    }

    /// <summary>The English text for each kind; the settings page shows its own translation of the kind.</summary>
    internal static readonly Dictionary<string, string> Messages = new()
    {
        ["address"] = "Enter the IP address and port shown on the phone, such as 192.168.1.20:37000.",
        ["code"] = "Enter the six-digit pairing code shown on the phone.",
        ["adb"] = "ADB is unavailable. Check the path to Android Platform Tools.",
        ["busy"] = "Another Wi-Fi ADB request is still running.",
        ["wrongCode"] = "Wrong pairing code, or the phone closed the pairing dialog. Open a new code on the phone and try again.",
        ["unreachable"] = "The phone did not answer at that address. Check the address and port, and that both are on the same network.",
        ["notPaired"] = "The phone refused the connection. Pair this computer first.",
        ["pairFailed"] = "ADB pairing failed. Open a new pairing code on the phone and check the pairing port.",
        ["connectFailed"] = "ADB connection failed. Check the address and port on the main Wireless debugging screen.",
        ["identityMismatch"] = "Another device answered at the remembered address. Connect to the phone again.",
        ["saveFailed"] = "The change could not be saved, so nothing changed. Check that the PhoneBox settings folder can be written.",
    };

    /// <summary>
    /// One adb pair or connect at a time: a second request while one runs is answered "busy", not queued. Automatic
    /// reconnects (<see cref="AdbAutoConnect"/>) take it too, and give it up to a manual request.
    /// </summary>
    internal static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>How long adb may take. A phone that does not answer is given up on well before the browser gives up.</summary>
    internal static TimeSpan Timeout = TimeSpan.FromSeconds(15);

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapPost("/api/adb/wifi/pair", async (ConfigStore cfg, Request request, ILoggerFactory logs, [FromServices] AdbAutoConnect? auto, CancellationToken ct) =>
            Answer(await RunAsync(cfg, request, pair: true, logs.CreateLogger("PhoneBox.Agent.WifiAdb"), ct, auto)));
        app.MapPost("/api/adb/wifi/connect", async (ConfigStore cfg, Request request, ILoggerFactory logs, [FromServices] AdbAutoConnect? auto, CancellationToken ct) =>
            Answer(await RunAsync(cfg, request, pair: false, logs.CreateLogger("PhoneBox.Agent.WifiAdb"), ct, auto)));
        // the remembered phones (Settings › Phone connection): local only too, like the two above
        app.MapPost("/api/adb/wifi/phone", ([FromServices] AdbAutoConnect? auto, PhoneRequest request) =>
            Changed(auto is not null && request.HwSerial is { } hw ? auto.Update(hw, request.AutoConnect, request.Prefer) : AdbAutoConnect.ChangeResult.NotRemembered));
        app.MapPost("/api/adb/wifi/forget", ([FromServices] AdbAutoConnect? auto, PhoneRequest request) =>
            Changed(auto is not null && request.HwSerial is { } hw ? auto.Forget(hw) : AdbAutoConnect.ChangeResult.NotRemembered));
        app.MapPost("/api/adb/wifi/disconnect", async (ConfigStore cfg, [FromServices] AdbAutoConnect? auto, [FromServices] AdbReverse? adb,
            PhoneRequest request, CancellationToken ct) =>
        {
            if (auto is null || request.HwSerial is not { } hw) return Results.NotFound();
            if (AdbReverse.SessionEnding || AdbReverse.FindAdb(cfg.Get().AdbPath) is not { } exe)
                return Results.BadRequest(new { ok = false, errorKind = "adb", error = Messages["adb"] });
            return Changed(await auto.DisconnectAsync(hw, exe, adb?.NetworkSerialsOf(hw) ?? [], ct));
        });
    }

    /// <summary>A failed save is an error the page shows, never an "ok" for a change that the next start would undo.</summary>
    private static IResult Changed(AdbAutoConnect.ChangeResult result) => result switch
    {
        AdbAutoConnect.ChangeResult.Done => Results.Ok(new { ok = true }),
        AdbAutoConnect.ChangeResult.SaveFailed => Results.Json(new { ok = false, errorKind = "saveFailed", error = Messages["saveFailed"] },
            statusCode: StatusCodes.Status500InternalServerError),
        // left alone, but adb may still hold the connection: an error, so the page shows it and Disconnect can be pressed again
        AdbAutoConnect.ChangeResult.AdbFailed => Results.BadRequest(new { ok = false, errorKind = "adb", error = Messages["adb"] }),
        _ => Results.NotFound(),
    };

    private static IResult Answer(Outcome outcome) => outcome.Ok
        ? Results.Ok(new { ok = true, remembered = outcome.Remembered })
        : Results.BadRequest(new { ok = false, errorKind = outcome.ErrorKind, error = outcome.Error });

    internal static async Task<Outcome> RunAsync(ConfigStore config, Request request, bool pair, ILogger log, CancellationToken ct,
        AdbAutoConnect? auto = null)
    {
        if (!TryEndpoint(request.Address, out var address)) return new(false, "address");
        if (pair && !IsCode(request.Code)) return new(false, "code");
        if (AdbReverse.SessionEnding || AdbReverse.FindAdb(config.Get().AdbPath) is not { } exe) return new(false, "adb");
        // an automatic reconnect gives way (it is tried again later); another manual request does not
        if (!await Gate.WaitAsync(0, ct) && !(auto?.YieldToManual() == true && await Gate.WaitAsync(Timeout, ct))) return new(false, "busy");
        try
        {
            var start = new ProcessStartInfo(exe);
            start.ArgumentList.Add(pair ? "pair" : "connect");
            start.ArgumentList.Add(address);
            string? kind;
            try
            {
                // The code goes on standard input: adb asks for it when it is not an argument, and then it is in no command line.
                var result = await ToolProcess.RunAsync(start, Timeout, ct, pair ? request.Code + "\n" : null);
                kind = pair ? PairFailure(result.Output + "\n" + result.Error) : ConnectFailure(result.Output + "\n" + result.Error);
            }
            catch (TimeoutException) { kind = "unreachable"; }
            catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException) { kind = "adb"; }
            // adb's output is not logged: only the address and the kind of failure
            if (kind is null) log.LogInformation("Wi-Fi ADB: {Action} {Address}", pair ? "paired with" : "connected to", address);
            else log.LogWarning("Wi-Fi ADB: {Action} {Address} failed ({Kind})", pair ? "pairing with" : "connecting to", address, kind);
            var remembered = false;
            // remembered when asked; a phone remembered before is connected again too, which ends a Disconnect (box ticked or not)
            if (kind is null && !pair && auto is not null && (request.Remember == true || auto.HasPhones))
                remembered = await RememberAsync(exe, address, auto, request.Remember == true, ct);
            return new(kind is null, kind, remembered);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// The phone just connected at <paramref name="address"/>: its serial number and model, so the agent can find it again
    /// whatever port it uses next (<paramref name="remember"/>), or, not asked to, only so a phone remembered before is
    /// connected again (<see cref="AdbAutoConnect.Reconnected"/>). A phone that doesn't say (a slow answer) is simply not
    /// remembered this time. True when it is a remembered phone now.
    /// </summary>
    private static async Task<bool> RememberAsync(string exe, string address, AdbAutoConnect auto, bool remember, CancellationToken ct)
    {
        try
        {
            var hw = (await auto.Run(exe, ["-s", address, "shell", "getprop", "ro.serialno"], ct)).Trim();
            if (!remember) return auto.Reconnected(hw);
            var model = (await auto.Run(exe, ["-s", address, "shell", "getprop", "ro.product.model"], ct)).Trim();
            auto.Remember(hw, model, address);
            return auto.Phones.Any(p => p.HwSerial == hw);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or Win32Exception) { return false; }
    }

    /// <summary>
    /// Null when adb paired, else the kind of failure. adb answers on one line, after its "Enter pairing code: " prompt when
    /// the code came on standard input, and its exit code is 0 for a refused pairing too: only the text tells.
    /// </summary>
    internal static string? PairFailure(string output)
    {
        if (output.Contains("Successfully paired to ", StringComparison.Ordinal)) return null;
        if (output.Contains("Wrong password", StringComparison.Ordinal)) return "wrongCode";
        if (output.Contains("Unable to start pairing client", StringComparison.Ordinal)) return "unreachable";
        return "pairFailed";
    }

    /// <summary>Null when adb is connected (or already was), else the kind of failure; adb's exit code does not tell.</summary>
    internal static string? ConnectFailure(string output)
    {
        foreach (var line in output.Split('\n', StringSplitOptions.TrimEntries))
            if (line.StartsWith("connected to ", StringComparison.Ordinal) || line.StartsWith("already connected to ", StringComparison.Ordinal))
                return null;
        if (output.Contains("failed to authenticate", StringComparison.Ordinal)) return "notPaired";
        if (output.Contains("failed to connect", StringComparison.Ordinal) || output.Contains("cannot connect", StringComparison.Ordinal))
            return "unreachable";
        return "connectFailed";
    }

    internal static bool IsCode(string? code) => code is { Length: 6 } && code.All(char.IsAsciiDigit);

    /// <summary>
    /// An IPv4 address in its usual four-part form, or an IPv6 address in brackets, on this network (see
    /// <see cref="KlipperConfig.IsLocal"/>) or Tailscale, and a port from 1 to 65535. No host names, no shortened or
    /// octal IPv4 forms (1:5555 or 010.1.1.1 would reach another address than the one typed), no IPv6 zone, and nothing
    /// adb could read as an option. <paramref name="address"/> is the address as adb gets it.
    /// </summary>
    internal static bool TryEndpoint(string? value, out string address)
    {
        address = "";
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > 64) return false;
        var m = EndpointPattern().Match(text);
        if (!m.Success) return false;
        var host = m.Groups["v4"].Success ? m.Groups["v4"].Value : m.Groups["v6"].Value;
        if (!IPAddress.TryParse(host, out var ip) || !int.TryParse(m.Groups["port"].Value, out var port) || port is < 1 or > 65535)
            return false;
        if (ip.AddressFamily == AddressFamily.InterNetwork ? ip.ToString() != host : ip.AddressFamily != AddressFamily.InterNetworkV6 || ip.ScopeId != 0)
            return false;
        // Wireless debugging answers on the phone's own network: an internet address is refused (and with it 0.0.0.0,
        // broadcast and multicast), Tailscale's 100.64.0.0/10 is not
        if (!KlipperConfig.IsLocal(ip) && !IsTailscale(ip)) return false;
        address = new IPEndPoint(ip, port).ToString();
        return true;
    }

    private static bool IsTailscale(IPAddress ip) =>
        ip.AddressFamily == AddressFamily.InterNetwork && ip.GetAddressBytes() is [100, >= 64 and <= 127, _, _];

    // [0-9], not \d: \d also matches other scripts' digits
    [GeneratedRegex(@"^(?:(?<v4>[0-9]{1,3}(?:\.[0-9]{1,3}){3})|\[(?<v6>[0-9A-Fa-f:.]+)\]):(?<port>[0-9]{1,5})$", RegexOptions.CultureInvariant)]
    private static partial Regex EndpointPattern();
}
