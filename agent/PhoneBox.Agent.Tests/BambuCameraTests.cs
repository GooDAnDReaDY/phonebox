using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// A Bambu Lab printer's camera: the stream's address, what ffmpeg is told, the states, who may ask for a picture, when
/// it stops, and the printer's own stream on port 6000 against a printer that stands in for one inside the test process.
/// Nothing here reaches a network but the loopback.
/// </summary>
public sealed class BambuCameraTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"phonebox-bambu-camera-{Guid.NewGuid():N}.json");
    private const string Code = "12345678";
    private const string Host = "127.0.0.1";
    private const string Serial = "01P00A123456789";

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
            {"bambu":{"enabled":true,"printers":[{"name":"X2D","host":"{{{Host}}}","serial":"{{{Serial}}}","accessCode":"{{{code ?? ""}}}"}]},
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
        var url = BambuCamera.Url(new BambuPrinter { Name = "X2D", Host = "192.168.1.20", AccessCode = Code });
        Assert.Equal($"rtsps://bblp:{Code}@192.168.1.20:322/streaming/live/1", url);
    }

    [Fact]
    public void TheAccessCodeIsEscapedInTheAddress()
    {
        var url = BambuCamera.Url(new BambuPrinter { Host = "192.168.1.20", AccessCode = "a b&c" });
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
        var url = BambuCamera.Url(new BambuPrinter { Host = "192.168.1.20", AccessCode = Code });
        var masked = CameraFeeds.Mask($"[rtsp @ 0x1] {url}: 401 Unauthorised", url);
        Assert.DoesNotContain(Code, masked);
        Assert.DoesNotContain("192.168.1.20", masked);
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
    public async Task APrinterWithoutFfmpegIsToldSo()
    {
        var (camera, runs, _) = Make(Store(), ffmpeg: null);
        using var _ = camera;
        camera.Frame(null, "p/w", "X2D");
        // the printer's own stream is tried too, and there is no printer: nothing is left to try
        for (var i = 0; i < 40 && camera.Frame(null, "p/w", "X2D").State == "starting"; i++)
        {
            camera.Tick();
            await Task.Delay(50);
        }
        var answer = camera.Frame(null, "p/w", "X2D");
        Assert.Equal((503, "no-ffmpeg"), (answer.Status, answer.State));
        Assert.Empty(runs);
    }

    // ---------------------------------------------------------------- the printer's own stream (port 6000)

    [Fact]
    public void TheLoginPacketIsTheUserAndTheCode()
    {
        var login = BambuJpegStream.Login(Code);
        Assert.Equal(BambuJpegStream.LoginSize, login.Length);
        Assert.Equal(0x40u, BitConverter.ToUInt32(login, 0));
        Assert.Equal(0x3000u, BitConverter.ToUInt32(login, 4));
        Assert.Equal(0u, BitConverter.ToUInt32(login, 8));
        Assert.Equal(0u, BitConverter.ToUInt32(login, 12));
        Assert.Equal("bblp", Encoding.ASCII.GetString(login, 16, 32).TrimEnd('\0'));
        Assert.Equal(Code, Encoding.ASCII.GetString(login, 48, 32).TrimEnd('\0'));
    }

    [Fact]
    public async Task ThePrintersOwnStreamLogsInAndWaitsForPictures()
    {
        using var printer = new FakePrinter(Jpeg(1), Jpeg(2));
        var stream = new BambuJpegStream(new BambuPrinter { Name = "X2D", Host = Host, Serial = Serial, AccessCode = Code }, _ => { });
        var login = await printer.WaitForLogin();
        Assert.NotNull(login);
        Assert.Null(stream.LastError);
        Assert.Null(printer.Error);
    }

    [Fact]
    public async Task ThePrintersOwnStreamIsPulledAndItsFirstBufferedPictureIsDropped()
    {
        // the printer sends the picture it had buffered first, which can be old, and then a live one
        using var printer = new FakePrinter(Jpeg(1), Jpeg(2));
        var (camera, runs, _) = Make(Store());
        using var _ = camera;
        var first = camera.Frame(null, "p/w", "X2D");
        Assert.Equal((503, "starting"), (first.Status, first.State));
        var login = await printer.WaitForLogin();
        Assert.NotNull(login);
        Assert.Equal("bblp", Encoding.ASCII.GetString(login!, 16, 32).TrimEnd('\0'));
        Assert.Equal(Code, Encoding.ASCII.GetString(login!, 48, 32).TrimEnd('\0'));
        // the live picture is the one the phone gets, not the buffered one
        var picture = await WaitForPicture(camera);
        Assert.Equal(Jpeg(2), picture);
        // the other way of serving a camera is closed then
        Assert.True(Assert.Single(runs).Run.Disposed);
    }

    private static async Task<byte[]?> WaitForPicture(BambuCamera camera)
    {
        for (var i = 0; i < 100; i++)
        {
            var (status, jpeg, _) = camera.Frame(null, "p/w", "X2D");
            if (status == 200 && jpeg is not null) return jpeg;
            await Task.Delay(50);
        }
        return null;
    }

    /// <summary>A printer that stands in for one on port 6000: TLS, the login packet and then the pictures it was given.</summary>
    private sealed class FakePrinter : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, BambuCamera.JpegPort);
        private readonly X509Certificate2 _cert = Certificate();
        private readonly byte[][] _pictures;
        private readonly CancellationTokenSource _stop = new();
        private byte[]? _login;
        /// <summary>What went wrong on the printer's side, if anything.</summary>
        public Exception? Error { get; private set; }

        public FakePrinter(params byte[][] pictures)
        {
            _pictures = pictures;
            _listener.Start();
            _ = Task.Run(ServeAsync);
        }

        /// <summary>The login packet the printer got, once it has it.</summary>
        public async Task<byte[]?> WaitForLogin()
        {
            for (var i = 0; i < 100; i++)
            {
                lock (_pictures) if (_login is not null) return _login;
                await Task.Delay(50);
            }
            return null;
        }

        private async Task ServeAsync()
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                using var ssl = new SslStream(client.GetStream(), false);
                await ssl.AuthenticateAsServerAsync(_cert, false, SslProtocols.None, false);
                var login = new byte[BambuJpegStream.LoginSize];
                if (!await ReadExact(ssl, login)) return;
                lock (_pictures) _login = login;
                foreach (var picture in _pictures)
                {
                    var header = new byte[BambuJpegStream.HeaderSize];
                    BitConverter.GetBytes((uint)picture.Length).CopyTo(header, 0);
                    BitConverter.GetBytes(1u).CopyTo(header, 8);
                    await ssl.WriteAsync(header);
                    await ssl.WriteAsync(picture);
                    await ssl.FlushAsync(_stop.Token);
                }
                // the connection stays open: the printer keeps sending
                while (!_stop.IsCancellationRequested) await Task.Delay(100, _stop.Token);
            }
            catch (Exception ex) { Error = ex; }
        }

        private static async Task<bool> ReadExact(Stream stream, byte[] buffer)
        {
            var read = 0;
            while (read < buffer.Length)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(read));
                if (n <= 0) return false;
                read += n;
            }
            return true;
        }

        public void Dispose()
        {
            try { _stop.Cancel(); } catch { }
            try { _listener.Stop(); } catch { }
            _cert.Dispose();
        }
    }

    /// <summary>The printer's own certificate: its own, made for its serial number.</summary>
    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest($"CN={Serial}", key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, false));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var made = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        // Windows' TLS wants the key in the user's store, not an ephemeral one (as in Lan.Certificate)
        var pfx = made.Export(X509ContentType.Pfx);
        return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
    }
}
