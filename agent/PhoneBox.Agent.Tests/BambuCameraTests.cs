using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// A Bambu Lab printer's camera: the stream's address, what ffmpeg is told, the states the phone shows and when a camera is
/// pulled. Nothing here reaches a network: ffmpeg is a stand-in.
/// </summary>
public sealed class BambuCameraTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"phonebox-bambu-camera-{Guid.NewGuid():N}.json");
    private const string Code = "12345678";
    private const string Host = "192.168.1.20";

    public void Dispose() { File.Delete(_path); File.Delete(_path + ".bak"); }

    private static byte[] Jpeg(byte fill, int size = 16)
    {
        var b = new byte[size];
        b[0] = 0xFF; b[1] = 0xD8;
        for (var i = 2; i < size - 2; i++) b[i] = fill;
        b[^2] = 0xFF; b[^1] = 0xD9;
        return b;
    }

    /// <summary>The settings: a printer on the local network and, unless it is left out, a Bambu widget on an enabled page.</summary>
    private ConfigStore Store(string camera = "snapshot", bool pageEnabled = true, string? code = Code)
    {
        File.WriteAllText(_path, $$$"""
            {"bambu":{"enabled":true,"printers":[{"name":"X2D","host":"{{{Host}}}","serial":"01P00A123456789","accessCode":"{{{code ?? ""}}}"}]},
             "pages":[{"id":"p","title":"P","enabled":{{{(pageEnabled ? "true" : "false")}}},"widgets":[{"id":"w","type":"bambu","x":0,"y":0,"w":4,"h":3,"options":{"camera":"{{{camera}}}"}}]},
                      {"id":"q","title":"Q","widgets":[{"id":"c","type":"clock","x":0,"y":0,"w":4,"h":3}]}]}
            """);
        return new ConfigStore(_path);
    }

    private sealed class FakeRun : ICameraRun
    {
        public bool HasEnded { get; set; }
        public string? LastError { get; set; }
        public bool Disposed;
        public void Dispose() => Disposed = true;
    }

    private (BambuCamera Camera, List<(FakeRun Run, Action<byte[]> Frame, string[] Args)> Runs, Action<int> Advance) Make(ConfigStore store, string? ffmpeg = "ffmpeg")
    {
        var runs = new List<(FakeRun, Action<byte[]>, string[])>();
        long now = 1_000_000;
        var camera = new BambuCamera(store, NullLogger<BambuCamera>.Instance, (_, args, onFrame) =>
        {
            var r = new FakeRun();
            runs.Add((r, onFrame, args));
            return r;
        }, () => now, () => ffmpeg, timer: false);
        return (camera, runs, ms => now += ms);
    }

    // ---------------------------------------------------------------- the stream

    [Fact]
    public void TheStreamIsThePrintersOwnOnItsPort()
    {
        var url = BambuCamera.Url(new BambuPrinter { Name = "X2D", Host = Host, AccessCode = Code });
        Assert.Equal($"rtsps://bblp:{Code}@{Host}:322/streaming/live/1", url);
    }

    [Fact]
    public void TheAccessCodeIsEscapedInTheAddress()
    {
        var url = BambuCamera.Url(new BambuPrinter { Host = Host, AccessCode = "a b&c" });
        Assert.Equal("rtsps://bblp:a%20b%26c@192.168.1.20:322/streaming/live/1", url);
    }

    [Fact]
    public void FfmpegIsToldToTakeTheStreamOverTcpAndToSkipThePrintersOwnCertificate()
    {
        var url = "rtsps://bblp:x@10.0.0.2:322/streaming/live/1";
        var args = BambuCamera.Arguments(url, 3);
        Assert.Equal("tcp", args[Array.IndexOf(args, "-rtsp_transport") + 1]);
        Assert.Equal("0", args[Array.IndexOf(args, "-tls_verify") + 1]);
        Assert.Contains(url, args);
        Assert.Contains("mjpeg", args);
        var line = string.Join(' ', args);
        Assert.Contains("fps=3", line);
        // a snapshot asks for fewer pictures than the live view
        Assert.Contains("fps=1", string.Join(' ', BambuCamera.Arguments(url, 1)));
    }

    [Theory]
    [InlineData("[rtsp @ 0x1] method DESCRIBE failed: 401 Unauthorised", "auth")]
    [InlineData("[rtsp @ 0x1] method DESCRIBE failed: 404 Not Found", "liveview")]
    [InlineData("Connection to tcp://10.0.0.9:322 failed: Connection timed out", "unreachable")]
    [InlineData("Connection refused", "unreachable")]
    [InlineData("Invalid data found when processing input", "no-picture")]
    [InlineData(null, "no-picture")]
    public void FfmpegsMessagesBecomeAFixedState(string? error, string state) => Assert.Equal(state, BambuCamera.Classify(error));

    [Fact]
    public void TheLogNeverGetsTheAddressOrTheCode()
    {
        var url = BambuCamera.Url(new BambuPrinter { Host = Host, AccessCode = Code });
        var masked = CameraFeeds.Mask($"[rtsp @ 0x1] {url}: 401 Unauthorised", url);
        Assert.DoesNotContain(Code, masked);
        Assert.DoesNotContain(Host, masked);
    }

    [Fact]
    public void TheAccessCodeNeverReachesThePhone()
    {
        var pub = JsonSerializer.Serialize(Store().Get().ToPublic());
        Assert.DoesNotContain(Code, pub);
    }

    // ---------------------------------------------------------------- the pictures

    [Fact]
    public void ABambuWidgetWithItsCameraOnGetsThePicture()
    {
        var (camera, runs, _) = Make(Store());
        using var _ = camera;
        var first = camera.Frame(null, "p/w", "X2D");
        Assert.Equal((503, "starting"), (first.Status, first.State));
        var (run, frame, args) = Assert.Single(runs);
        Assert.Contains($"rtsps://bblp:{Code}@{Host}:322/streaming/live/1", args);
        frame(Jpeg(1));
        var live = camera.Frame(null, "p/w", "X2D");
        Assert.Equal(200, live.Status);
        Assert.Equal(Jpeg(1), live.Jpeg);
        // the same phone asking again has nothing new
        Assert.Equal(204, camera.Frame(null, "p/w", "X2D").Status);
        // another phone has not had this picture yet
        Assert.Equal(200, camera.Frame("phone2", "p/w", "X2D").Status);
        // a widget that lost its picture asks for it again
        Assert.Equal(200, camera.Frame(null, "p/w", "X2D", fresh: true).Status);
        // asking again does not start a second ffmpeg
        camera.Frame(null, "p/w", "X2D");
        Assert.Single(runs);
    }

    [Fact]
    public void TheLiveViewPullsMorePicturesThanASnapshot()
    {
        var (camera, runs, _) = Make(Store("live"));
        using var _ = camera;
        camera.Frame(null, "p/w", "X2D");
        Assert.Contains("fps=3", string.Join(' ', Assert.Single(runs).Args));
    }

    [Theory]
    [InlineData("off", "p/w", "X2D", 404, "off")]           // the camera option is off
    [InlineData("snapshot", "p/nope", "X2D", 404, "unknown")] // no such widget
    [InlineData("snapshot", "q/c", "X2D", 404, "unknown")]    // a widget, but not a Bambu one
    [InlineData("snapshot", "p/w", "Nope", 404, "notFound")]  // no printer with this name
    public void OnlyABambuWidgetWithItsCameraOnGetsAPicture(string option, string widget, string printer, int status, string state)
    {
        var (camera, runs, _) = Make(Store(option));
        using var _ = camera;
        var answer = camera.Frame(null, widget, printer);
        Assert.Equal((status, state), (answer.Status, answer.State));
        Assert.Empty(runs); // no stream is pulled for a widget that may not have one
    }

    [Fact]
    public void APrinterWithoutAnAccessCodeHasNoStream()
    {
        var (camera, runs, _) = Make(Store(code: null));
        using var _ = camera;
        var answer = camera.Frame(null, "p/w", "X2D");
        Assert.Equal((404, "config"), (answer.Status, answer.State));
        Assert.Empty(runs);
    }

    [Fact]
    public void APageThatIsTurnedOffShowsNoCamera()
    {
        var (camera, runs, _) = Make(Store(pageEnabled: false));
        using var _ = camera;
        var answer = camera.Frame(null, "p/w", "X2D");
        Assert.Equal((404, "unknown"), (answer.Status, answer.State));
        Assert.Empty(runs);
    }

    [Fact]
    public void TheStreamStopsAFewSecondsAfterTheLastRequest()
    {
        var (camera, runs, advance) = Make(Store());
        using var _ = camera;
        camera.Frame(null, "p/w", "X2D");
        var run = Assert.Single(runs).Run;
        advance((int)BambuCamera.KeepMs + 1000);
        camera.Tick();
        Assert.True(run.Disposed);
        // and a new request starts it again
        camera.Frame(null, "p/w", "X2D");
        Assert.Equal(2, runs.Count);
    }

    [Fact]
    public void APrinterWithoutFfmpegIsToldSo()
    {
        var (camera, runs, _) = Make(Store(), ffmpeg: null);
        using var _ = camera;
        var answer = camera.Frame(null, "p/w", "X2D");
        Assert.Equal((503, "no-ffmpeg"), (answer.Status, answer.State));
        Assert.Empty(runs);
    }
}
