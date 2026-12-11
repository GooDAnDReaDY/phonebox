using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// Wi-Fi ADB auto-connect against an in-memory adb (never the real adb or a phone): which phones are connected again,
/// when, at which address, and that nothing but a remembered phone at a local address is ever kept.
/// </summary>
[Collection("adb session")] // AdbReverse.Clock and WifiAdb.Gate are static
public sealed class AdbAutoConnectTests : IDisposable
{
    private const string Hw = "R58M12345";
    private const string Home = "192.168.1.20:37000";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pb-autoconnect-" + Guid.NewGuid().ToString("N"));
    private readonly Func<long> _clock = AdbReverse.Clock;
    private long _now = 1_000_000;

    /// <summary>address -> the serial number of the phone answering there ("!auth": refuses this computer); absent: nobody answers.</summary>
    private readonly ConcurrentDictionary<string, string> _phones = new();
    private readonly ConcurrentQueue<string> _calls = new();
    private string _mdns = "";
    /// <summary>When set, "connect" waits for it (or for its cancellation).</summary>
    private TaskCompletionSource? _hold;

    public AdbAutoConnectTests()
    {
        Directory.CreateDirectory(_dir);
        AdbReverse.Clock = () => _now;
    }

    public void Dispose()
    {
        AdbReverse.Clock = _clock;
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string ConfigPath => Path.Combine(_dir, "config.json");

    private AdbAutoConnect Make(bool autoConnect = true, string[]? ignored = null, string? pinned = null)
    {
        File.WriteAllText(ConfigPath, JsonSerializer.Serialize(new
        {
            wifiAdb = new { autoConnect },
            ignoredDeviceSerials = ignored ?? [],
            deviceSerial = pinned,
        }));
        return new AdbAutoConnect(new ConfigStore(ConfigPath), NullLogger<AdbAutoConnect>.Instance)
        {
            Run = RunAsync,
            Random01 = () => 0.5, // no jitter: waits are exactly RetryMs
        };
    }

    private async Task<string> RunAsync(string adb, IReadOnlyList<string> args, CancellationToken ct)
    {
        _calls.Enqueue(string.Join(' ', args));
        switch (args)
        {
            case ["connect", var ep]:
                if (_hold is { } hold) await hold.Task.WaitAsync(ct);
                ct.ThrowIfCancellationRequested();
                if (!_phones.TryGetValue(ep, out var who)) return $"failed to connect to {ep}";
                return who == "!auth" ? $"failed to authenticate to {ep}" : $"connected to {ep}";
            case ["-s", var ep, "shell", "getprop", "ro.serialno"]:
                return _phones.TryGetValue(ep, out var serial) ? serial + "\n" : "";
            case ["mdns", "services"]:
                return _mdns;
            default:
                return "";
        }
    }

    private string[] Connects => _calls.Where(c => c.StartsWith("connect ", StringComparison.Ordinal)).ToArray();

    private static async Task Round(AdbAutoConnect auto, (string, string)[]? attached = null, Dictionary<string, string>? hw = null,
        CancellationToken ct = default)
    {
        auto.Tick("adb", attached ?? [], hw ?? [], ct);
        await auto.Settled();
    }

    private static (string, string) Device(string serial, string state = "device") => (serial, state);

    // ---- remembering ----

    [Fact]
    public async Task AConnectedPhoneIsConnectedAgainAfterItDropsOff()
    {
        var auto = Make();
        auto.Remember(Hw, "Pixel 8", Home);
        _phones[Home] = Hw;
        await Round(auto, [Device(Home)], new() { [Home] = Hw });
        Assert.Empty(Connects); // still there: nothing to do
        Assert.Equal(LinkState.Connected, auto.StateOf(Hw));

        await Round(auto); // it dropped off
        Assert.Equal([$"connect {Home}"], Connects);
        Assert.Contains($"-s {Home} shell getprop ro.serialno", _calls);
        Assert.Equal(LinkState.Connected, auto.StateOf(Hw));
    }

    [Fact]
    public async Task ARestartedAgentConnectsTheRememberedPhone()
    {
        Make().Remember(Hw, "Pixel 8", Home);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_dir, "wifi-adb-phones.json")));
        _phones[Home] = Hw;
        var next = Make();
        Assert.Equal(Hw, Assert.Single(next.Phones).HwSerial);
        await Round(next);
        Assert.Equal(LinkState.Connected, next.StateOf(Hw));
    }

    [Fact]
    public async Task APhoneAwayAtStartIsTriedWithGrowingWaitsUntilItIsBack()
    {
        var auto = Make();
        auto.Remember(Hw, null, Home);
        await Round(auto);
        Assert.Single(Connects);
        Assert.Equal(LinkState.Reconnecting, auto.StateOf(Hw)); // waiting for the next try

        await Round(auto); // within the 5 s wait: not tried again
        Assert.Single(Connects);
        _now += AdbAutoConnect.FirstRetryMs;
        await Round(auto);
        Assert.Equal(2, Connects.Length);
        _now += AdbAutoConnect.FirstRetryMs; // the second wait is 10 s
        await Round(auto);
        Assert.Equal(2, Connects.Length);

        _phones[Home] = Hw;
        _now += AdbAutoConnect.FirstRetryMs;
        await Round(auto);
        Assert.Equal(3, Connects.Length);
        Assert.Equal(LinkState.Connected, auto.StateOf(Hw));
    }

    [Fact]
    public async Task ANewWirelessDebuggingPortIsFoundThroughMdnsAndRemembered()
    {
        var auto = Make();
        auto.Remember(Hw, null, Home);
        const string moved = "192.168.1.20:41555";
        _mdns = "List of discovered mdns services\nadb-" + Hw + "-AbCdEf\t_adb-tls-connect._tcp\t" + moved + "\n";
        _phones[moved] = Hw;
        await Round(auto);
        Assert.Equal([$"connect {Home}", $"connect {moved}"], Connects);
        Assert.Equal(LinkState.Connected, auto.StateOf(Hw));
        Assert.Equal(moved, Assert.Single(auto.Phones).Endpoint);
        Assert.Equal(moved, Assert.Single(Make().Phones).Endpoint); // saved
    }

    [Fact]
    public async Task OtherPhonesOnTheNetworkAreNeverConnected()
    {
        var auto = Make();
        auto.Remember(Hw, null, Home);
        _mdns = "adb-SOMEONEELSE-AbCdEf\t_adb-tls-connect._tcp\t192.168.1.30:40000\n"
            + "adb-" + Hw + "-AbCdEf\t_adb-tls-connect._tcp\t8.8.8.8:40000\n"; // the right serial, at an internet address
        _phones["192.168.1.30:40000"] = "SOMEONEELSE";
        _phones["8.8.8.8:40000"] = Hw;
        await Round(auto);
        Assert.Equal([$"connect {Home}"], Connects);
        Assert.Equal(LinkState.Reconnecting, auto.StateOf(Hw));
    }

    [Theory]
    [InlineData("adb-R58M12345-AbCdEf\t_adb-tls-connect._tcp\t192.168.1.20:41555", "192.168.1.20:41555")]
    [InlineData("adb-R58M12345-AbCdEf  _adb-tls-connect._tcp.  192.168.1.20:41555", "192.168.1.20:41555")]
    [InlineData("adb-R58M12345-AbCdEf\t_adb-tls-pairing._tcp\t192.168.1.20:41555", null)] // the pairing service, not connect
    [InlineData("adb-R58M12345-AbCdEf\t_adb-tls-connect._tcp\t8.8.8.8:41555", null)]
    [InlineData("adb-R58M12345-AbCdEf\t_adb-tls-connect._tcp\tphone.local:41555", null)]
    [InlineData("adb--s-AbCdEf\t_adb-tls-connect._tcp\t192.168.1.20:41555", null)]
    public void OnlyConnectServicesAtAllowedAddressesComeOutOfTheMdnsList(string line, string? endpoint)
    {
        var found = AdbAutoConnect.ParseMdns("List of discovered mdns services\n" + line + "\n");
        if (endpoint is null) Assert.Empty(found);
        else Assert.Equal([endpoint], found[Hw]);
    }

    [Fact]
    public async Task AnotherDeviceAtTheRememberedAddressIsDisconnectedAndThatAddressIsNotTriedAgain()
    {
        var auto = Make();
        auto.Remember(Hw, null, Home);
        _phones[Home] = "IMPOSTOR";
        await Round(auto);
        Assert.Contains($"disconnect {Home}", _calls);
        Assert.Equal(LinkState.IdentityMismatch, auto.StateOf(Hw));
        _now += AdbAutoConnect.MaxRetryMs;
        await Round(auto);
        Assert.Single(Connects);

        // the real phone shows up on another port: found, checked, and kept
        _mdns = "adb-" + Hw + "-AbCdEf\t_adb-tls-connect._tcp\t192.168.1.21:40000\n";
        _phones["192.168.1.21:40000"] = Hw;
        _now += AdbAutoConnect.MaxRetryMs;
        await Round(auto);
        Assert.Equal(LinkState.Connected, auto.StateOf(Hw));
        Assert.Equal("192.168.1.21:40000", Assert.Single(auto.Phones).Endpoint);
    }

    [Fact]
    public async Task APhoneThatRefusesThisComputerIsAnAuthenticationFailureTriedOnlyRarely()
    {
        var auto = Make();
        auto.Remember(Hw, null, Home);
        _phones[Home] = "!auth";
        await Round(auto);
        Assert.Equal(LinkState.AuthFailed, auto.StateOf(Hw));
        _now += AdbAutoConnect.MaxRetryMs - 1;
        await Round(auto);
        Assert.Single(Connects);
        _now += 1;
        await Round(auto);
        Assert.Equal(2, Connects.Length);
    }

    [Fact]
    public async Task AnUnauthorizedListingIsAnAuthenticationFailureWithoutAConnect()
    {
        var auto = Make();
        auto.Remember(Hw, null, Home);
        await Round(auto, [Device(Home, "unauthorized")]);
        Assert.Empty(Connects);
        Assert.Equal(LinkState.AuthFailed, auto.StateOf(Hw));
    }

    [Fact]
    public async Task TwoPhonesReconnectEachOnItsOwn()
    {
        var auto = Make();
        auto.Remember(Hw, null, Home);
        auto.Remember("OTHER1", null, "192.168.1.40:5555");
        _phones[Home] = Hw;
        await Round(auto);
        Assert.Equal(LinkState.Connected, auto.StateOf(Hw));
        Assert.Equal(LinkState.Reconnecting, auto.StateOf("OTHER1"));
        Assert.Equal(2, Connects.Length);
    }

    [Fact]
    public async Task RoundsDuringAnAttemptStartNoSecondOne()
    {
        var auto = Make();
        auto.Remember(Hw, null, Home);
        _phones[Home] = Hw;
        _hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        auto.Tick("adb", [], new Dictionary<string, string>(), default);
        await WaitFor(() => Connects.Length == 1);
        auto.Tick("adb", [], new Dictionary<string, string>(), default);
        auto.Tick("adb", [Device(Home, "offline")], new Dictionary<string, string>(), default);
        _hold.SetResult();
        await auto.Settled();
        Assert.Single(Connects);
    }

    [Fact]
    public async Task AManualRequestTakesOverFromAnAutomaticAttempt()
    {
        var auto = Make();
        auto.Remember(Hw, null, Home);
        _hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        auto.Tick("adb", [], new Dictionary<string, string>(), default);
        await WaitFor(() => WifiAdb.Gate.CurrentCount == 0 && Connects.Length == 1);
        Assert.True(auto.YieldToManual());
        await auto.Settled();
        Assert.Equal(1, WifiAdb.Gate.CurrentCount);
        Assert.True(auto.YieldToManual()); // nothing holds it now: the manual request just takes it, never "busy"
        // a cancelled attempt is no failure: the next round tries again without a wait
        _hold = null;
        _phones[Home] = Hw;
        await Round(auto);
        Assert.Equal(LinkState.Connected, auto.StateOf(Hw));
    }

    [Fact]
    public async Task AnAutomaticAttemptWaitsWhileAManualRequestRuns()
    {
        var auto = Make();
        auto.Remember(Hw, null, Home);
        _phones[Home] = Hw;
        await WifiAdb.Gate.WaitAsync();
        try { await Round(auto); }
        finally { WifiAdb.Gate.Release(); }
        Assert.Empty(Connects);
        await Round(auto); // no wait counted
        Assert.Single(Connects);
    }

    [Fact]
    public async Task NothingIsConnectedWithTheSwitchOff()
    {
        var auto = Make(autoConnect: false);
        auto.Remember(Hw, null, Home);
        _phones[Home] = Hw;
        await Round(auto);
        Assert.Empty(Connects);
        Assert.Equal(LinkState.Off, auto.StateOf(Hw));
    }

    [Fact]
    public async Task NothingIsConnectedWithThePhonesOwnSwitchOff()
    {
        var auto = Make();
        auto.Remember(Hw, null, Home);
        _phones[Home] = Hw;
        Assert.Equal(AdbAutoConnect.ChangeResult.Done, auto.Update(Hw, autoConnect: false, prefer: null));
        await Round(auto);
        Assert.Empty(Connects);
        Assert.False(Assert.Single(Make().Phones).AutoConnect); // saved
        Assert.Equal(AdbAutoConnect.ChangeResult.Done, auto.Update(Hw, autoConnect: true, prefer: null));
        await Round(auto);
        Assert.Single(Connects);
        Assert.Equal(AdbAutoConnect.ChangeResult.NotRemembered, auto.Update("NOTREMEMBERED", true, null));
    }

    [Fact]
    public async Task ForgettingAPhoneCancelsItsAttemptAndEndsItsRetries()
    {
        var auto = Make();
        auto.Remember(Hw, null, Home);
        _hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        auto.Tick("adb", [], new Dictionary<string, string>(), default);
        await WaitFor(() => Connects.Length == 1);
        Assert.Equal(AdbAutoConnect.ChangeResult.Done, auto.Forget(Hw));
        await auto.Settled();
        Assert.Equal(1, WifiAdb.Gate.CurrentCount);
        _hold = null;
        _now += AdbAutoConnect.MaxRetryMs;
        await Round(auto);
        Assert.Single(Connects);
        Assert.Empty(auto.Phones);
        Assert.Empty(Make().Phones);
        Assert.Equal(AdbAutoConnect.ChangeResult.NotRemembered, auto.Forget(Hw));
    }

    [Fact]
    public async Task AForgetOrChangeThatCannotBeSavedChangesNothingAndSaysSo()
    {
        var auto = Make();
        auto.Remember(Hw, null, Home);
        _phones[Home] = Hw;
        // the file can't be written: a folder stands where it goes
        File.Delete(auto.StorePath);
        Directory.CreateDirectory(auto.StorePath);
        Assert.Equal(AdbAutoConnect.ChangeResult.SaveFailed, auto.Forget(Hw));
        Assert.Equal(AdbAutoConnect.ChangeResult.SaveFailed, auto.Update(Hw, autoConnect: false, prefer: "usb"));
        var phone = Assert.Single(auto.Phones); // still remembered, unchanged, and still reconnected
        Assert.True(phone.AutoConnect);
        Assert.Equal("auto", phone.Prefer);
        await Round(auto);
        Assert.Single(Connects);
    }

    [Fact]
    public async Task DisconnectLeavesThePhoneAloneUntilTheNextManualConnect()
    {
        var auto = Make();
        auto.Remember(Hw, null, Home);
        _phones[Home] = Hw;
        Assert.Equal(AdbAutoConnect.ChangeResult.Done, await auto.DisconnectAsync(Hw, "adb", ["adb-R58M12345-x._adb-tls-connect._tcp"], default));
        Assert.Contains($"disconnect {Home}", _calls);
        Assert.Contains("disconnect adb-R58M12345-x._adb-tls-connect._tcp", _calls);
        await Round(auto);
        Assert.Empty(Connects);
        Assert.Equal(LinkState.Off, auto.StateOf(Hw));

        auto.Remember(Hw, null, Home); // the manual Connect
        await Round(auto);
        Assert.Single(Connects);
    }

    [Fact]
    public async Task ADisconnectedPhoneStaysDisconnectedAfterARestart()
    {
        var auto = Make();
        auto.Remember(Hw, null, Home);
        _phones[Home] = Hw;
        Assert.Equal(AdbAutoConnect.ChangeResult.Done, await auto.DisconnectAsync(Hw, "adb", [], default));
        var restarted = Make(); // the agent started again: only the file is left
        Assert.True(Assert.Single(restarted.Phones).Disconnected);
        await Round(restarted);
        Assert.Empty(Connects);
        Assert.Equal(AdbAutoConnect.ChangeResult.Done, restarted.Update(Hw, autoConnect: null, prefer: "auto")); // a change ends it
        await Round(restarted);
        Assert.Single(Connects);
        Assert.False(Assert.Single(Make().Phones).Disconnected);
    }

    [Fact]
    public async Task AConnectWithoutRememberingEndsTheDisconnectOfARememberedPhone()
    {
        var auto = Make();
        auto.Remember(Hw, null, Home);
        _phones[Home] = Hw;
        Assert.Equal(AdbAutoConnect.ChangeResult.Done, await auto.DisconnectAsync(Hw, "adb", [], default));
        Assert.True(auto.Reconnected(Hw)); // the manual Connect, "Remember this phone" unticked
        Assert.False(Assert.Single(Make().Phones).Disconnected); // saved
        await Round(auto);
        Assert.Single(Connects);
        Assert.False(auto.Reconnected("NOTREMEMBERED")); // a phone never remembered is not remembered by it
        Assert.Single(auto.Phones);
    }

    [Fact]
    public async Task ADisconnectThatCannotBeSavedChangesNothingAndSaysSo()
    {
        var auto = Make();
        auto.Remember(Hw, null, Home);
        _phones[Home] = Hw;
        File.Delete(auto.StorePath);
        Directory.CreateDirectory(auto.StorePath);
        Assert.Equal(AdbAutoConnect.ChangeResult.SaveFailed, await auto.DisconnectAsync(Hw, "adb", [], default));
        Assert.DoesNotContain($"disconnect {Home}", _calls);
        Assert.False(Assert.Single(auto.Phones).Disconnected);
    }

    [Fact]
    public void AFailedSaveKeepsThePreviousFile()
    {
        var auto = Make();
        auto.Remember(Hw, "Pixel", Home);
        // the .tmp can't be created (a folder stands there): the list on disk is left whole
        Directory.CreateDirectory(auto.StorePath + ".tmp");
        Assert.Equal(AdbAutoConnect.ChangeResult.SaveFailed, auto.Forget(Hw));
        Assert.Equal("Pixel", Assert.Single(Make().Phones).Name);
    }

    [Fact]
    public async Task AnIgnoredPhoneIsNotConnectedOverWifi()
    {
        // ignored by its USB serial (which is its serial number): no adb connect to its Wi-Fi address
        var auto = Make(ignored: [Hw]);
        auto.Remember(Hw, null, Home);
        _phones[Home] = Hw;
        await Round(auto);
        Assert.Empty(Connects);
        // ignored by a USB serial that isn't the serial number, known from an earlier round
        auto = Make(ignored: ["USB-0042"]);
        await Round(auto, hw: new Dictionary<string, string> { ["USB-0042"] = Hw });
        Assert.Empty(Connects);
    }

    [Fact]
    public async Task OnlyThePhoneNamedByPhoneToUseIsConnected()
    {
        var auto = Make(pinned: "OTHER-PHONE");
        auto.Remember(Hw, null, Home);
        _phones[Home] = Hw;
        await Round(auto);
        Assert.Empty(Connects);
        // named by its serial number: connected
        auto = Make(pinned: Hw);
        await Round(auto);
        Assert.Single(Connects);
    }

    [Fact]
    public void AMalformedSwitchReadsAsOff()
    {
        foreach (var (value, on) in new[] { ("true", true), ("false", false), ("\"yes\"", false), ("1", false), ("{}", false) })
        {
            File.WriteAllText(ConfigPath, $"{{ \"wifiAdb\": {{ \"autoConnect\": {value} }}, \"port\": 8765 }}");
            Assert.Equal(on, new ConfigStore(ConfigPath).Get().WifiAdb.AutoConnect);
        }
    }

    [Fact]
    public async Task ADisconnectAdbDidNotAnswerSaysSoAndCanBePressedAgain()
    {
        var auto = new AdbAutoConnect(new ConfigStore(ConfigPath), NullLogger<AdbAutoConnect>.Instance)
        {
            Run = (_, args, _) => args[0] == "disconnect" ? throw new TimeoutException() : Task.FromResult(""),
        };
        File.WriteAllText(ConfigPath, "{}");
        auto.Remember(Hw, null, Home);
        Assert.Equal(AdbAutoConnect.ChangeResult.AdbFailed, await auto.DisconnectAsync(Hw, "adb", [], default));
        Assert.True(Assert.Single(auto.Phones).Disconnected); // still left alone: not connected again meanwhile
        Assert.Equal(AdbAutoConnect.ChangeResult.AdbFailed, await auto.DisconnectAsync(Hw, "adb", [], default)); // pressed again
    }

    [Fact]
    public void AManualRequestWaitsForTheGateUnlessAnotherManualOneHoldsIt()
    {
        var auto = Make();
        Assert.True(auto.YieldToManual()); // free: wait for it (an automatic attempt let go meanwhile)
        Assert.True(WifiAdb.Gate.Wait(0)); // another manual request holds it
        try { Assert.False(auto.YieldToManual()); }
        finally { WifiAdb.Gate.Release(); }
    }

    [Fact]
    public void AWifiPhoneOnANewPortIsStillDueForItsAppUpdate()
    {
        // the retry list keeps the serial number; the phone is now at another address
        string IdOf(string serial) => serial.StartsWith("192.168.", StringComparison.Ordinal) ? Hw : serial;
        Assert.Equal(["192.168.1.20:41000"], UpdateService.PhoneTargets(["192.168.1.20:41000", "USB1"], appCurrent: true, [Hw], IdOf));
        Assert.Equal(["USB1"], UpdateService.PhoneTargets(["USB1", "USB2"], appCurrent: true, ["USB1"])); // others as before
    }

    [Fact]
    public void ReconnectingIsOptIn()
    {
        Assert.False(new AgentConfig().WifiAdb.AutoConnect);
        foreach (var name in new[] { "config.default.json", "config.default.macos.json", "config.default.linux.json" })
        {
            using var stream = AppPaths.Resource(name)!;
            using var doc = JsonDocument.Parse(stream, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            Assert.False(doc.RootElement.GetProperty("wifiAdb").GetProperty("autoConnect").GetBoolean());
        }
    }

    [Fact]
    public async Task StoppingTheAgentEndsAnAttemptThatIsRunning()
    {
        var auto = Make();
        auto.Remember(Hw, null, Home);
        _hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        auto.Tick("adb", [], new Dictionary<string, string>(), stop.Token);
        await WaitFor(() => Connects.Length == 1);
        await stop.CancelAsync();
        await auto.Settled().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, WifiAdb.Gate.CurrentCount);
    }

    [Fact]
    public void WaitsDoubleUpToFiveMinutesWithAQuarterEitherWay()
    {
        Assert.Equal([5_000, 10_000, 20_000, 40_000, 80_000, 160_000, 300_000, 300_000],
            Enumerable.Range(1, 8).Select(AdbAutoConnect.RetryMs).ToArray());
        File.WriteAllText(ConfigPath, "{}");
        var low = new AdbAutoConnect(new ConfigStore(ConfigPath), NullLogger<AdbAutoConnect>.Instance) { Random01 = () => 0 };
        var high = new AdbAutoConnect(new ConfigStore(ConfigPath), NullLogger<AdbAutoConnect>.Instance) { Random01 = () => 1 };
        Assert.Equal(7_500, low.Jittered(10_000));
        Assert.Equal(12_500, high.Jittered(10_000));
    }

    [Fact]
    public async Task AWaitStartsOverAfterASuccess()
    {
        var auto = Make();
        auto.Remember(Hw, null, Home);
        await Round(auto);
        _now += AdbAutoConnect.FirstRetryMs;
        await Round(auto); // two failures: the next wait would be 20 s
        _phones[Home] = Hw;
        _now += 2 * AdbAutoConnect.FirstRetryMs;
        await Round(auto);
        Assert.Equal(LinkState.Connected, auto.StateOf(Hw));
        _phones.Clear();
        await Round(auto); // dropped off again: tried at once, then after 5 s
        Assert.Equal(4, Connects.Length);
        _now += AdbAutoConnect.FirstRetryMs;
        await Round(auto);
        Assert.Equal(5, Connects.Length);
    }

    // ---- USB and Wi-Fi ----

    [Fact]
    public async Task AutomaticLeavesWifiAloneWhileThePhoneIsPluggedIn()
    {
        var auto = Make();
        auto.Remember(Hw, null, Home);
        _phones[Home] = Hw;
        await Round(auto, [Device(Hw)], new() { [Hw] = Hw });
        Assert.Empty(Connects);
        Assert.Equal(LinkState.Connected, auto.StateOf(Hw));
        await Round(auto); // the cable is pulled
        Assert.Single(Connects);
    }

    [Fact]
    public async Task UsbOnlyNeverConnectsOverWifi()
    {
        var auto = Make();
        auto.Remember(Hw, null, Home);
        auto.Update(Hw, null, "usb");
        _phones[Home] = Hw;
        await Round(auto);
        Assert.Empty(Connects);
    }

    [Fact]
    public async Task WifiPreferredConnectsOverWifiEvenWhilePluggedIn()
    {
        var auto = Make();
        auto.Remember(Hw, null, Home);
        auto.Update(Hw, null, "wifi");
        _phones[Home] = Hw;
        await Round(auto, [Device(Hw)], new() { [Hw] = Hw });
        Assert.Single(Connects);
        Assert.Equal(LinkState.Connected, auto.StateOf(Hw));
    }

    private static RememberedPhone Phone(string prefer = "auto") => new(Hw, "Pixel", Home, Prefer: prefer);
    private static readonly Dictionary<string, string> BothWays = new() { [Hw] = Hw, [Home] = Hw };

    [Theory]
    [InlineData("auto", Hw)]
    [InlineData("usb", Hw)]
    [InlineData("wifi", Home)]
    public void WithBothWaysAttachedOnlyTheChosenOneIsSetUp(string prefer, string chosen) =>
        Assert.Equal([chosen], AdbAutoConnect.Choose([Hw, Home], new AgentConfig(), BothWays, [Phone(prefer)]));

    [Fact]
    public void ARememberedPhonesWifiConnectionCountsWithAllPhones()
    {
        Assert.Equal([Home], AdbAutoConnect.Choose([Home], new AgentConfig(), BothWays, [Phone()]));
        Assert.Empty(AdbAutoConnect.Choose([Home], new AgentConfig(), BothWays, [Phone("usb")]));
        // nothing remembered: network devices stay out, as before
        Assert.Equal(["USB1"], AdbAutoConnect.Choose(["USB1", Home], new AgentConfig(), new Dictionary<string, string>(), []));
    }

    [Fact]
    public void PhoneToUseFollowsTheSerialNumberAcrossPorts()
    {
        const string moved = "192.168.1.20:41555";
        var hw = new Dictionary<string, string> { [moved] = Hw, ["OTHER"] = "OTHER" };
        Assert.Equal([moved], AdbAutoConnect.Choose([moved, "OTHER"], new AgentConfig { DeviceSerial = Hw }, hw, [Phone()]));
        Assert.Equal(["OTHER"], AdbAutoConnect.Choose([moved, "OTHER"], new AgentConfig { DeviceSerial = "OTHER" }, hw, [Phone()]));
        Assert.Empty(AdbAutoConnect.Choose([moved], new AgentConfig { IgnoredDeviceSerials = [moved] }, hw, [Phone()]));
    }

    [Fact]
    public void ATransportThatCannotBeUsedLeavesThePhonesOtherOne()
    {
        // the USB serial (its serial number) is ignored: the phone is ignored on Wi-Fi too, as before Wi-Fi ADB
        Assert.Empty(AdbAutoConnect.Choose([Hw, Home], new AgentConfig { IgnoredDeviceSerials = [Hw] }, BothWays, [Phone()]));
        Assert.Empty(AdbAutoConnect.Choose([Home], new AgentConfig { IgnoredDeviceSerials = [Hw] }, BothWays, [Phone("wifi")]));
        // ignored by a USB serial that isn't the serial number: the same, through the serial number read for it
        var other = new Dictionary<string, string> { ["USB-0042"] = Hw, [Home] = Hw };
        Assert.Empty(AdbAutoConnect.Choose(["USB-0042", Home], new AgentConfig { IgnoredDeviceSerials = ["USB-0042"] }, other, [Phone()]));
        // "Phone to use" names the Wi-Fi serial with USB plugged in too: the pin wins over the USB / Wi-Fi choice
        Assert.Equal([Home], AdbAutoConnect.Choose([Hw, Home], new AgentConfig { DeviceSerial = Home }, BothWays, [Phone()]));
        Assert.Equal([Home], AdbAutoConnect.Choose([Hw, Home], new AgentConfig { DeviceSerial = Home }, BothWays, [Phone("usb")]));
        // Wi-Fi preferred, but "Phone to use" names the USB adb serial (one that isn't the serial number, which would
        // follow the phone onto Wi-Fi): USB, since the Wi-Fi connection is out
        const string usb = "USB-0042";
        var split = new Dictionary<string, string> { [usb] = Hw, [Home] = Hw };
        Assert.Equal([usb], AdbAutoConnect.Choose([usb, Home], new AgentConfig { DeviceSerial = usb }, split, [Phone("wifi")]));
        // ignoring one of its Wi-Fi serials ignores the phone as well
        const string mdns = "adb-R58M12345-AbCdEf._adb-tls-connect._tcp";
        var hw = new Dictionary<string, string> { [mdns] = Hw, [Home] = Hw };
        Assert.Empty(AdbAutoConnect.Choose([mdns, Home], new AgentConfig { IgnoredDeviceSerials = [Home] }, hw, [Phone()]));
    }

    [Fact]
    public void ADeviceThatDoesNotSayItsSerialNumberIsAskedAgainLater()
    {
        var retry = new Dictionary<string, (int Failures, long NextAt)>();
        // ignored devices are asked too (once per connection, with the same waits): their serial number ties the phone's
        // Wi-Fi connection to the ignore list
        Assert.True(AdbReverse.HwReadDue("IGNORED", retry, 0));
        Assert.True(AdbReverse.HwReadDue("SLOW", retry, 0));
        AdbReverse.HwReadFailed("SLOW", retry, 0);
        Assert.False(AdbReverse.HwReadDue("SLOW", retry, AdbAutoConnect.FirstRetryMs - 1)); // not every round
        Assert.True(AdbReverse.HwReadDue("SLOW", retry, AdbAutoConnect.FirstRetryMs));
        AdbReverse.HwReadFailed("SLOW", retry, AdbAutoConnect.FirstRetryMs);
        Assert.Equal(AdbAutoConnect.FirstRetryMs * 3, retry["SLOW"].NextAt); // the wait doubles
        for (var i = 0; i < 20; i++) AdbReverse.HwReadFailed("SLOW", retry, 0);
        Assert.Equal(AdbAutoConnect.MaxRetryMs, retry["SLOW"].NextAt); // at most 5 minutes
    }

    [Fact]
    public void AppInstallsAndUpdatesUseTheSameChoiceAsTheRound()
    {
        // a remembered phone's Wi-Fi connection with "all phones", and "Phone to use" naming its serial number: both used
        Assert.True(AdbReverse.Uses(Home, [Home], new AgentConfig(), BothWays, [Phone()]));
        Assert.True(AdbReverse.Uses(Home, [Home], new AgentConfig { DeviceSerial = Hw }, BothWays, [Phone()]));
        Assert.False(new AgentConfig().UsesUsbDevice(Home)); // what the updater asked before
        // the transport the USB / Wi-Fi choice leaves out is not installed to either
        Assert.False(AdbReverse.Uses(Home, [Hw, Home], new AgentConfig(), BothWays, [Phone("usb")]));
        // nothing remembered: as before
        Assert.Equal(new AgentConfig().UsesUsbDevice("USB1"), AdbReverse.Uses("USB1", [], new AgentConfig(), new Dictionary<string, string>(), []));
        Assert.False(AdbReverse.Uses(Home, [Home], new AgentConfig(), new Dictionary<string, string>(), []));
    }

    [Fact]
    public void ASerialNumberReadOnAnEarlierConnectionIsReadAgain()
    {
        var hw = new Dictionary<string, string> { [Home] = Hw, ["USB1"] = "USB1" };
        var readOn = new Dictionary<string, string> { [Home] = "3", ["USB1"] = "4" };
        // the Wi-Fi address now belongs to another connection (another phone, or the same one connected again)
        AdbReverse.DropStaleHw(hw, readOn, new Dictionary<string, string> { [Home] = "7", ["USB1"] = "4" });
        Assert.Equal(["USB1"], hw.Keys);
        Assert.Equal(["USB1"], readOn.Keys);
        // adb that doesn't report transport ids: kept
        AdbReverse.DropStaleHw(hw, readOn, new Dictionary<string, string>());
        Assert.Equal(["USB1"], hw.Keys);
    }

    [Fact]
    public void AWifiConnectionListedTwiceIsSetUpOnce()
    {
        const string mdns = "adb-R58M12345-AbCdEf._adb-tls-connect._tcp";
        var hw = new Dictionary<string, string> { [mdns] = Hw, [Home] = Hw };
        Assert.Equal([Home], AdbAutoConnect.Choose([mdns, Home], new AgentConfig(), hw, [Phone()]));
        hw = new() { [mdns] = Hw, ["192.168.1.20:5555"] = Hw }; // neither is the remembered address: the first
        Assert.Equal([mdns], AdbAutoConnect.Choose([mdns, "192.168.1.20:5555"], new AgentConfig(), hw, [Phone()]));
    }

    // ---- the file, the settings and the routes ----

    [Fact]
    public void AHandEditedFileKeepsOnlyWellFormedPhones()
    {
        File.WriteAllText(Path.Combine(_dir, "wifi-adb-phones.json"), """
            [ { "hwSerial": "GOOD1", "name": "A", "endpoint": "192.168.1.20:5555", "prefer": "WIFI" },
              { "hwSerial": "GOOD1", "name": "dup", "endpoint": "192.168.1.21:5555" },
              { "hwSerial": "-s", "endpoint": "192.168.1.22:5555" },
              { "hwSerial": "INTERNET", "endpoint": "8.8.8.8:5555" },
              { "hwSerial": "BADPREFER", "endpoint": "10.0.0.2:5555", "prefer": "sometimes" },
              null ]
            """);
        var phones = Make().Phones;
        Assert.Equal(["GOOD1", "BADPREFER"], phones.Select(p => p.HwSerial).ToArray());
        Assert.Equal(["wifi", "auto"], phones.Select(p => p.Prefer).ToArray());
    }

    [Fact]
    public void ABrokenFileIsNoPhones()
    {
        File.WriteAllText(Path.Combine(_dir, "wifi-adb-phones.json"), "{ not json");
        Assert.Empty(Make().Phones);
    }

    [Fact]
    public void OnlyRealSerialNumbersAndLocalAddressesAreRemembered()
    {
        var auto = Make();
        auto.Remember("", null, Home);
        auto.Remember("--help", null, Home);
        auto.Remember(Hw, null, "8.8.8.8:5555");
        Assert.Empty(auto.Phones);
    }

    [Fact]
    public void TheSwitchIsOffByDefaultAndSurvivesANull()
    {
        Assert.False(new AgentConfig().WifiAdb.AutoConnect);
        File.WriteAllText(ConfigPath, "{ \"wifiAdb\": null }");
        Assert.False(new ConfigStore(ConfigPath).Get().WifiAdb.AutoConnect);
    }

    [Fact]
    public void TheSnapshotSaysHowEachPhoneIsDoing()
    {
        var auto = Make();
        auto.Remember(Hw, "Pixel 8", Home);
        var json = JsonSerializer.Serialize(auto.Snapshot());
        Assert.Contains("\"autoConnect\":true", json);
        Assert.Contains("\"hwSerial\":\"R58M12345\"", json);
        Assert.Contains("\"name\":\"Pixel 8\"", json);
        Assert.Contains("\"state\":\"off\"", json);
    }

    [Fact]
    public void TheNewRoutesAreReachableOnlyFromThisComputer()
    {
        foreach (var path in new[] { "/api/adb/wifi/phone", "/api/adb/wifi/forget", "/api/adb/wifi/disconnect" })
        {
            Assert.False(Lan.AllowedOverLan(new PathString(path)), path);
            Assert.False(UsbLink.Allowed("POST", new PathString(path)), path);
        }
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }
}
