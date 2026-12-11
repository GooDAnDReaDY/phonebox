using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

[CollectionDefinition("adb session", DisableParallelization = true)]
public sealed class AdbSessionCollection { }

/// <summary>
/// The track-devices loop against an in-process ADB smart-socket server and a local fake adb executable. Nothing in
/// this suite connects to the machine's real ADB server or changes the endpoint used by other tests.
/// </summary>
[Collection("adb session")]
public sealed class AdbTrackDevicesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "phonebox-adb-track-" + Guid.NewGuid().ToString("N"));
    public AdbTrackDevicesTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private string CallLog => Path.Combine(_dir, "calls.log");

    [Theory]
    [InlineData("0000", 0)]
    [InlineData("00aF", 175)]
    [InlineData("FfFf", 65535)]
    public void HexLengthsAcceptExactlyFourAsciiHexDigits(string value, int expected)
    {
        Assert.True(AdbReverse.TryParseHexLength(Encoding.ASCII.GetBytes(value), out var length));
        Assert.Equal(expected, length);
    }

    [Theory]
    [InlineData("")]
    [InlineData("000")]
    [InlineData("00000")]
    [InlineData("+001")]
    [InlineData("-001")]
    [InlineData(" 001")]
    [InlineData("001 ")]
    [InlineData("00g1")]
    public void HexLengthsRejectEverythingOutsideTheWireFormat(string value) =>
        Assert.False(AdbReverse.TryParseHexLength(Encoding.ASCII.GetBytes(value), out _));

    [Fact]
    public void TrackedDeviceSnapshotsContainOnlyOnlineDevicesAndKeepTheFirstLine()
    {
        Assert.Empty(AdbReverse.ParseTrackedDevices(""));
        Assert.Equal(["FIRST"], AdbReverse.ParseTrackedDevices("FIRST\tdevice\n"));
        Assert.Equal(["ONE", "TWO"], AdbReverse.ParseTrackedDevices(
            "ONE\tdevice\r\nOFF\toffline\r\nNOPE\tunauthorized\r\nREC\trecovery\r\nTWO\tdevice\r\n"));
    }

    [Fact]
    public void TrackedDeviceSnapshotsKeepEveryStateForUnauthorizedPhonesAndWifiAdb()
    {
        var entries = AdbReverse.ParseDeviceEntries("ONE\tdevice\r\nNOPE\tunauthorized\r\n192.168.1.20:37000\toffline\r\n\tdevice\r\n");
        Assert.Equal([("ONE", "device"), ("NOPE", "unauthorized"), ("192.168.1.20:37000", "offline")], entries);
        Assert.Equal(["ONE"], AdbReverse.DevicesOf(entries));
    }

    [Fact]
    public void TheTrackEndpointUsesOnlyTheLocalAdbServer()
    {
        WithAdbEnvironment(null, null, null, () =>
        {
            Assert.Equal(new IPEndPoint(IPAddress.Loopback, 5037), AdbReverse.AdbServerEndpoint());
        });
        WithAdbEnvironment(null, "6100", null, () =>
        {
            Assert.Equal(new IPEndPoint(IPAddress.Loopback, 6100), AdbReverse.AdbServerEndpoint());
        });
        WithAdbEnvironment(null, "6101", "::1", () =>
        {
            Assert.Equal(new IPEndPoint(IPAddress.IPv6Loopback, 6101), AdbReverse.AdbServerEndpoint());
        });
        WithAdbEnvironment(null, null, "[::1]", () =>
        {
            Assert.Equal(new IPEndPoint(IPAddress.IPv6Loopback, 5037), AdbReverse.AdbServerEndpoint());
        });
        WithAdbEnvironment(null, null, "192.0.2.1", () => Assert.Null(AdbReverse.AdbServerEndpoint()));
        WithAdbEnvironment("tcp:5037", null, null, () => Assert.Null(AdbReverse.AdbServerEndpoint()));
    }

    [Fact]
    public async Task AnIdleTrackerHasNoPollingWakeupAndStopsImmediately()
    {
        using var listener = Listen();
        var fake = FakeAdb([]);
        var life = new Microsoft.Extensions.Hosting.Internal.ApplicationLifetime(
            NullLogger<Microsoft.Extensions.Hosting.Internal.ApplicationLifetime>.Instance);
        using var adb = Agent(fake, Endpoint(listener), lifetime: life, handshakeTimeout: TimeSpan.FromMilliseconds(100));
        await adb.StartAsync(CancellationToken.None);
        using var client = await AcceptTrackerAsync(listener);
        await SendHandshakeAsync(client, "");

        await Task.Delay(300);
        Assert.False(listener.Pending());
        Assert.DoesNotContain("devices", Calls());

        var elapsed = Stopwatch.StartNew();
        life.StopApplication();
        await adb.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(2));
        await adb.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task DeviceArrivalAndRemovalAreAppliedImmediatelyWithoutDevicesPolling()
    {
        using var listener = Listen();
        var fake = FakeAdb([]);
        using var adb = Agent(fake, Endpoint(listener));
        using var stopping = new CancellationTokenSource();
        await adb.StartAsync(stopping.Token);
        using var client = await AcceptTrackerAsync(listener);
        await SendHandshakeAsync(client, "");

        await SendFrameAsync(client, "FAKE1\tdevice\n");
        await WaitUntilAsync(() => Calls().Contains("-s FAKE1 reverse tcp:8765 tcp:8765"));
        Assert.True(adb.Connected);
        Assert.DoesNotContain("devices", Calls());

        await SendFrameAsync(client, "");
        await WaitUntilAsync(() => !adb.Connected);
        Assert.DoesNotContain("devices", Calls());
        await StopAsync(adb, stopping);
    }

    [Fact]
    public async Task AnOnlineDeviceRunsMaintenanceWithoutReplacingThePendingRead()
    {
        using var listener = Listen();
        var fake = FakeAdb([]);
        using var adb = Agent(fake, Endpoint(listener));
        using var stopping = new CancellationTokenSource();
        await adb.StartAsync(stopping.Token);
        using var client = await AcceptTrackerAsync(listener);
        await SendHandshakeAsync(client, "FAKE1\tdevice\n");

        await WaitUntilAsync(() => Calls().Count(call => call == "-s FAKE1 reverse --list") >= 3);
        Assert.False(listener.Pending());
        Assert.DoesNotContain("devices", Calls());
        await StopAsync(adb, stopping);
    }

    [Fact]
    public async Task AFilteredSnapshotIsRevalidatedAndAStalledRetryFeedsTheWatchdog()
    {
        using var listener = Listen();
        var fake = FakeAdb([]);
        var log = new ListLogger<AdbReverse>();
        using var adb = Agent(fake, Endpoint(listener), deviceSerial: "OTHER", log: log,
            healthInterval: TimeSpan.FromMilliseconds(100), handshakeTimeout: TimeSpan.FromSeconds(1),
            watchdog: new AdbWatchdog(silentMs: 100, cooldownMs: 300_000));
        using var stopping = new CancellationTokenSource();

        await WithoutTheRealAdbServerAsync(async () =>
        {
            await adb.StartAsync(stopping.Token);
            using var first = await AcceptTrackerAsync(listener);
            await SendHandshakeAsync(first, "FAKE1\tdevice\n");

            using var healthy = await AcceptTrackerAsync(listener);
            await SendHandshakeAsync(healthy, "FAKE1\tdevice\n");
            Assert.DoesNotContain("kill-server", Calls());
            using var stalled = await AcceptTrackerAsync(listener);
            await WaitUntilAsync(() => Calls().Contains("kill-server")
                && log.Lines.Contains("adb error: ADB track-devices handshake timed out"));
            Assert.DoesNotContain("devices", Calls());
            await StopAsync(adb, stopping);
        });
    }

    [Fact]
    public async Task AnEmptySnapshotIsRevalidatedAndAStalledServerRecoversForANewPhone()
    {
        using var listener = Listen();
        var fake = FakeAdb([]);
        var log = new ListLogger<AdbReverse>();
        using var adb = Agent(fake, Endpoint(listener), log: log,
            healthInterval: TimeSpan.FromMilliseconds(100), handshakeTimeout: TimeSpan.FromMilliseconds(500),
            watchdog: new AdbWatchdog(silentMs: 100, cooldownMs: 300_000));
        using var stopping = new CancellationTokenSource();

        await WithoutTheRealAdbServerAsync(async () =>
        {
            await adb.StartAsync(stopping.Token);
            using var first = await AcceptTrackerAsync(listener);
            await SendHandshakeAsync(first, "");

            using var healthy = await AcceptTrackerAsync(listener);
            await SendHandshakeAsync(healthy, "");
            Assert.DoesNotContain("kill-server", Calls());

            var budget = Stopwatch.StartNew();
            var limit = TimeSpan.FromSeconds(10);
            TcpClient? currentStalled = null;
            try
            {
                TcpClient? recovered = null;
                var stalledCount = 0;
                while (budget.Elapsed < limit)
                {
                    var remaining = limit - budget.Elapsed;
                    if (remaining <= TimeSpan.Zero) break;
                    TcpClient client;
                    try { client = await AcceptTrackerAsync(listener, timeout: remaining); }
                    catch (OperationCanceledException) { break; }
                    currentStalled?.Dispose();
                    currentStalled = null;
                    if (Calls().Contains("kill-server"))
                    {
                        recovered = client;
                        break;
                    }
                    currentStalled = client;
                    stalledCount++;
                }
                if (recovered is null) Assert.Fail($"kill-server was not observed after {stalledCount} stalled trackers");

                using var recoveredTracker = recovered;
                await SendHandshakeAsync(recoveredTracker, "FAKE1\tdevice\n");
                Assert.True(stalledCount >= 2);
                await WaitUntilAsync(() => log.Lines.Contains("adb error: ADB track-devices handshake timed out")
                    && Calls().Contains("-s FAKE1 reverse tcp:8765 tcp:8765")
                    && adb.Connected);
                Assert.DoesNotContain("devices", Calls());
                await StopAsync(adb, stopping);
            }
            finally
            {
                currentStalled?.Dispose();
            }
        });
    }

    [Fact]
    public async Task EofKeepsTheLastSnapshotUntilTheSameDeviceReconnects()
    {
        using var listener = Listen();
        var fake = FakeAdb([]);
        using var adb = Agent(fake, Endpoint(listener));
        var changes = 0;
        adb.StateChanged += () => Interlocked.Increment(ref changes);
        using var stopping = new CancellationTokenSource();
        await adb.StartAsync(stopping.Token);
        using var first = await AcceptTrackerAsync(listener);
        await SendHandshakeAsync(first, "FAKE1\tdevice\n");
        await WaitUntilAsync(() => adb.Connected && Volatile.Read(ref changes) == 1);
        Assert.Equal(1, Volatile.Read(ref changes));

        first.Close();
        await WaitUntilAsync(listener.Pending);
        Assert.True(adb.Connected);
        Assert.Equal(1, Volatile.Read(ref changes));

        using var second = await AcceptTrackerAsync(listener);
        await SendHandshakeAsync(second, "FAKE1\tdevice\n");
        await Task.Delay(150);
        Assert.True(adb.Connected);
        Assert.Equal(1, Volatile.Read(ref changes));
        Assert.DoesNotContain("devices", Calls());
        await StopAsync(adb, stopping);
    }

    [Fact]
    public async Task AFailReplyFallsBackToAdbDevices()
    {
        using var listener = Listen();
        var fake = FakeAdb(["FAKE1"]);
        using var adb = Agent(fake, Endpoint(listener));
        using var stopping = new CancellationTokenSource();
        await adb.StartAsync(stopping.Token);
        using var client = await AcceptTrackerAsync(listener);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes("FAIL0004nope"));

        await WaitUntilAsync(() => adb.Connected && Calls().Contains("devices"));
        Assert.True(adb.Connected);
        await StopAsync(adb, stopping);
    }

    [Fact]
    public async Task ARefusedConnectionKeepsPollingWithoutErrorStateChurn()
    {
        var listener = Listen();
        var endpoint = Endpoint(listener);
        listener.Stop();
        var fake = FakeAdb([]);
        var log = new ListLogger<AdbReverse>();
        using var adb = Agent(fake, endpoint, log: log,
            connectTrackServer: (_, _) => Task.FromException<Stream>(
                new SocketException((int)SocketError.ConnectionRefused)));
        using var stopping = new CancellationTokenSource();
        await adb.StartAsync(stopping.Token);

        await WaitUntilAsync(() => Calls().Count(call => call == "devices") >= 4);
        await StopAsync(adb, stopping);
        Assert.DoesNotContain(log.Lines, line => line.StartsWith("adb error:", StringComparison.Ordinal));
        Assert.Equal(1, log.Lines.Count(line => line == "no phone connected, waiting..."));
    }

    [Fact]
    public async Task AStalledHandshakeFeedsTheWatchdogAndRestartsOnlyTheFakeAdb()
    {
        using var listener = Listen();
        var fake = FakeAdb([]);
        var log = new ListLogger<AdbReverse>();
        using var adb = Agent(fake, Endpoint(listener), handshakeTimeout: TimeSpan.FromMilliseconds(100), log: log);
        Assert.False(adb.RestartDue(Environment.TickCount64 - 61_000));
        using var stopping = new CancellationTokenSource();

        await WithoutTheRealAdbServerAsync(async () =>
        {
            await adb.StartAsync(stopping.Token);
            using var client = await AcceptTrackerAsync(listener, readRequest: false);
            _ = await ReadRequestAsync(client); // keep the handshake open without answering it
            await WaitUntilAsync(() => Calls().Contains("kill-server")
                && log.Lines.Contains("adb error: ADB track-devices handshake timed out"));
            await StopAsync(adb, stopping);
        });
    }

    [Fact]
    public async Task APerDeviceTimeoutDropsTheTrackerAndReconnectsAfterRecovery()
    {
        using var listener = Listen();
        var fake = FakeAdb([]);
        var hang = Path.Combine(_dir, "hang");
        File.WriteAllText(hang, "");
        using var adb = Agent(fake, Endpoint(listener));
        using var stopping = new CancellationTokenSource();
        await adb.StartAsync(stopping.Token);
        using var first = await AcceptTrackerAsync(listener);
        await SendHandshakeAsync(first, "FAKE1\tdevice\n");
        await WaitUntilAsync(() => Calls().Contains("-s FAKE1 reverse --list"));

        await WaitUntilAsync(listener.Pending, TimeSpan.FromSeconds(20));
        File.Delete(hang);
        using var second = await AcceptTrackerAsync(listener);
        await SendHandshakeAsync(second, "FAKE1\tdevice\n");
        await WaitUntilAsync(() => Calls().Count(call => call == "-s FAKE1 reverse --list") >= 2);
        Assert.DoesNotContain("devices", Calls());
        await StopAsync(adb, stopping);
    }

    [Fact]
    public async Task ALegacyTransportTimeoutDropsTheTrackerAndReconnectsAfterRecovery()
    {
        using var listener = Listen();
        var fake = FakeAdb([], sdk: 23);
        var hang = Path.Combine(_dir, "hang-devices-l");
        File.WriteAllText(hang, "");
        using var adb = Agent(fake, Endpoint(listener));
        using var stopping = new CancellationTokenSource();
        await adb.StartAsync(stopping.Token);
        using var first = await AcceptTrackerAsync(listener);
        await SendHandshakeAsync(first, "FAKE1\tdevice\n");

        await WaitUntilAsync(listener.Pending, TimeSpan.FromSeconds(20));
        File.Delete(hang);
        using var second = await AcceptTrackerAsync(listener);
        await SendHandshakeAsync(second, "FAKE1\tdevice\n");
        await WaitUntilAsync(() => Calls().Count(call => call == "devices -l") >= 2);
        Assert.DoesNotContain("devices", Calls());
        await StopAsync(adb, stopping);
    }

    [Fact]
    public async Task SessionEndingDuringAPassClosesTheTrackerAndKeepsWaiting()
    {
        using var listener = Listen();
        var fake = FakeAdb([]);
        var firstConnection = 1;
        using var adb = Agent(fake, Endpoint(listener), connectTrackServer: async (endpoint, ct) =>
        {
            var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(endpoint, ct);
            if (Interlocked.Exchange(ref firstConnection, 0) == 1) AdbReverse.MarkSessionEnding();
            return new NetworkStream(socket, ownsSocket: true);
        });
        using var stopping = new CancellationTokenSource();
        try
        {
            await adb.StartAsync(stopping.Token);
            using var first = await AcceptTrackerAsync(listener);
            await SendHandshakeAsync(first, "FAKE1\tdevice\n");
            var buffer = new byte[1];
            Assert.Equal(0, await first.GetStream().ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(adb.ExecuteTask!.IsCompleted);

            AdbReverse.ResetSessionEnding();
            await WaitUntilAsync(listener.Pending);
            using var second = await AcceptTrackerAsync(listener);
            await SendHandshakeAsync(second, "");
            Assert.False(adb.ExecuteTask.IsCompleted);
        }
        finally
        {
            AdbReverse.ResetSessionEnding();
            await StopAsync(adb, stopping);
        }
    }

    [Fact]
    public async Task ARestoreTimeoutWithNoSelectedDeviceDropsTheTrackerAndRestoresOtherDevices()
    {
        using var listener = Listen();
        var fake = FakeAdb([]);
        var originals = Path.Combine(_dir, "standby-originals.json");
        File.WriteAllText(originals, JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["FAKE1"] = "3",
            ["FAKE2"] = "5",
        }));
        var hang = Path.Combine(_dir, "hang-restore-FAKE1");
        File.WriteAllText(hang, "");
        using var adb = Agent(fake, Endpoint(listener), deviceSerial: "UNPLUGGED");
        using var stopping = new CancellationTokenSource();
        await adb.StartAsync(stopping.Token);
        using var first = await AcceptTrackerAsync(listener);
        await SendHandshakeAsync(first, "FAKE1\tdevice\nFAKE2\tdevice\n");

        await WaitUntilAsync(listener.Pending, TimeSpan.FromSeconds(20));
        Assert.Contains("-s FAKE2 shell settings put global stay_on_while_plugged_in 5", Calls());
        Assert.Equal(new Dictionary<string, string> { ["FAKE1"] = "3" },
            JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(originals)));

        File.Delete(hang);
        using var second = await AcceptTrackerAsync(listener);
        await SendHandshakeAsync(second, "FAKE1\tdevice\nFAKE2\tdevice\n");
        await WaitUntilAsync(() =>
        {
            try
            {
                return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(originals)) is { } saved
                    && !saved.ContainsKey("FAKE1");
            }
            catch (Exception ex) when (ex is IOException or JsonException) { return false; }
        }, TimeSpan.FromSeconds(20));
        Assert.True(Calls().Count(call =>
            call == "-s FAKE1 shell settings put global stay_on_while_plugged_in 3") >= 2);
        Assert.Empty(JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(originals))!);
        Assert.DoesNotContain("devices", Calls());
        await StopAsync(adb, stopping);
    }

    private AdbReverse Agent(string fake, IPEndPoint endpoint,
        Microsoft.Extensions.Hosting.IHostApplicationLifetime? lifetime = null,
        TimeSpan? handshakeTimeout = null,
        ILogger<AdbReverse>? log = null,
        Func<IPEndPoint, CancellationToken, Task<Stream>>? connectTrackServer = null,
        string deviceSerial = "",
        TimeSpan? healthInterval = null,
        AdbWatchdog? watchdog = null)
    {
        var path = Path.Combine(_dir, "config.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            adbPath = fake,
            deviceSerial,
            display = new { homeScreen = false, keepAwake = false, openOnConnect = false, followComputerLock = false },
        }));
        var store = new ConfigStore(path);
        Assert.Equal(fake, AdbReverse.FindAdb(store.Get().AdbPath));
        return new AdbReverse(store, log ?? NullLogger<AdbReverse>.Instance, lifetime: lifetime)
        {
            PollInterval = TimeSpan.FromMilliseconds(50),
            TrackHandshakeTimeout = handshakeTimeout ?? TimeSpan.FromSeconds(2),
            TrackHealthInterval = healthInterval ?? TimeSpan.FromMinutes(1),
            Watchdog = watchdog ?? new(),
            ResolveTrackEndpoint = () => endpoint,
            ConnectTrackServer = connectTrackServer,
            StopBudget = TimeSpan.FromSeconds(10),
        };
    }

    private string FakeAdb(string[] devices, int sdk = 30)
    {
        if (OperatingSystem.IsWindows())
        {
            var cmd = Path.Combine(_dir, "adb.cmd");
            File.WriteAllText(cmd, string.Join("\r\n",
                "@echo off",
                ">>\"%~dp0calls.log\" echo %*",
                "if \"%1\"==\"devices\" if \"%2\"==\"-l\" if exist \"%~dp0hang-devices-l\" ping -n 31 127.0.0.1 >nul",
                "if \"%1\"==\"devices\" (echo List of devices attached" + string.Concat(devices.Select(d => "& echo " + d + "\tdevice")) + "& exit /b 0)",
                $"if \"%4\"==\"getprop\" (echo {sdk}& exit /b 0)",
                "if \"%2\"==\"FAKE1\" if \"%4\"==\"settings\" if \"%5\"==\"put\" if exist \"%~dp0hang-restore-FAKE1\" ping -n 31 127.0.0.1 >nul",
                "if \"%3\"==\"reverse\" if \"%4\"==\"--list\" (if exist \"%~dp0hang\" ping -n 31 127.0.0.1 >nul& exit /b 0)",
                "if \"%4\"==\"pm\" (echo package:/data/app/base.apk& exit /b 0)",
                "exit /b 0", ""));
            return cmd;
        }

        var sh = Path.Combine(_dir, "adb");
        File.WriteAllText(sh, string.Join("\n",
            "#!/bin/sh",
            "echo \"$*\" >> \"$(dirname \"$0\")/calls.log\"",
            "if [ \"$1\" = devices ] && [ \"$2\" = -l ] && [ -e \"$(dirname \"$0\")/hang-devices-l\" ]; then sleep 30; fi",
            "if [ \"$1\" = devices ]; then printf 'List of devices attached\\n" + string.Concat(devices.Select(d => d + "\\tdevice\\n")) + "'; exit 0; fi",
            $"if [ \"$4\" = getprop ]; then echo {sdk}; exit 0; fi",
            "if [ \"$2\" = FAKE1 ] && [ \"$4\" = settings ] && [ \"$5\" = put ] && [ -e \"$(dirname \"$0\")/hang-restore-FAKE1\" ]; then sleep 30; fi",
            "if [ \"$3\" = reverse ] && [ \"$4\" = --list ]; then if [ -e \"$(dirname \"$0\")/hang\" ]; then sleep 30; fi; exit 0; fi",
            "if [ \"$4\" = pm ]; then echo package:/data/app/base.apk; exit 0; fi",
            "exit 0", ""));
        File.SetUnixFileMode(sh, (UnixFileMode)0b111_101_101);
        return sh;
    }

    private string[] Calls()
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (!File.Exists(CallLog)) return [];
                using var stream = new FileStream(CallLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd().Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToArray();
            }
            catch (IOException) when (attempt < 50) { Thread.Sleep(20); }
        }
    }

    private static TcpListener Listen()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static IPEndPoint Endpoint(TcpListener listener) => (IPEndPoint)listener.LocalEndpoint;

    private static async Task<TcpClient> AcceptTrackerAsync(TcpListener listener, bool readRequest = true,
        TimeSpan? timeout = null)
    {
        using var deadline = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(5));
        var client = await listener.AcceptTcpClientAsync(deadline.Token);
        try
        {
            if (readRequest) _ = await ReadRequestAsync(client, deadline.Token);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task<NetworkStream> ReadRequestAsync(TcpClient client, CancellationToken ct = default)
    {
        var stream = client.GetStream();
        var request = new byte[22];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        await stream.ReadExactlyAsync(request, timeout.Token);
        Assert.Equal("0012host:track-devices", Encoding.ASCII.GetString(request));
        return stream;
    }

    private static async Task SendHandshakeAsync(TcpClient client, string payload)
    {
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes("OKAY"));
        await SendFrameAsync(client, payload);
    }

    private static async Task SendFrameAsync(TcpClient client, string payload)
    {
        var bytes = Encoding.UTF8.GetBytes(payload);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(bytes.Length.ToString("X4", CultureInfo.InvariantCulture)));
        if (bytes.Length > 0) await stream.WriteAsync(bytes);
    }

    private static async Task StopAsync(AdbReverse adb, CancellationTokenSource stopping)
    {
        stopping.Cancel();
        await adb.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
    }

    private static async Task WaitUntilAsync(Func<bool> done, TimeSpan? timeout = null)
    {
        var until = Stopwatch.StartNew();
        var limit = timeout ?? TimeSpan.FromSeconds(10);
        while (!done() && until.Elapsed < limit) await Task.Delay(20);
        Assert.True(done(), $"condition was not met within {limit}");
    }

    private static void WithAdbEnvironment(string? socket, string? port, string? address, Action test)
    {
        string[] names = ["ADB_SERVER_SOCKET", "ANDROID_ADB_SERVER_PORT", "ANDROID_ADB_SERVER_ADDRESS"];
        var saved = names.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable("ADB_SERVER_SOCKET", socket);
            Environment.SetEnvironmentVariable("ANDROID_ADB_SERVER_PORT", port);
            Environment.SetEnvironmentVariable("ANDROID_ADB_SERVER_ADDRESS", address);
            test();
        }
        finally
        {
            foreach (var (name, value) in saved) Environment.SetEnvironmentVariable(name, value);
        }
    }

    private static async Task WithoutTheRealAdbServerAsync(Func<Task> test)
    {
        var find = AdbReverse.FindServerPid;
        string[] names = ["ADB_SERVER_SOCKET", "ANDROID_ADB_SERVER_PORT", "ANDROID_ADB_SERVER_ADDRESS"];
        var saved = names.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        try
        {
            AdbReverse.FindServerPid = (_, _) => Task.FromResult<int?>(null);
            foreach (var name in names) Environment.SetEnvironmentVariable(name, null);
            await test();
        }
        finally
        {
            AdbReverse.FindServerPid = find;
            foreach (var (name, value) in saved) Environment.SetEnvironmentVariable(name, value);
        }
    }
}
