using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// A browser extension the user listed in the camera settings (#1570), behind the agent's real request gate on real
/// sockets: it reaches the browser-tab camera's two paths on this computer's port and nothing else, never on the USB
/// tunnel or the Wi-Fi port, and an unlisted, malformed or removed one gets nothing. The list is empty by default.
/// </summary>
public sealed class TabExtensionGateTests : IAsyncLifetime
{
    private const string Listed = "chrome-extension://abcdefghijklmnopabcdefghijklmnop";
    private const string Other = "chrome-extension://ponmlkjihgfedcbaponmlkjihgfedcba";
    private const string UsbKey = "usb-key-0123456789abcdef0123456789abcdef";
    private const string WifiKey = "wifi-key-0123456789abcdef0123456789abcdef";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "pb-ext-gate-" + Guid.NewGuid());
    private readonly string _config;
    private readonly ConfigStore _store;
    private int _stamp;
    private WebApplication? _app;
    private X509Certificate2? _cert;
    private HttpClient? _http;
    private int _local, _usbPort, _wifi;

    public TabExtensionGateTests()
    {
        Directory.CreateDirectory(_root);
        _config = Path.Combine(_root, "config.json");
        _store = new ConfigStore(_config);
        WriteConfig("\"" + Listed + "\"");
    }

    /// <summary>The settings file with these extensions listed (JSON array items), the Wi-Fi link on.</summary>
    private void WriteConfig(string extensions)
    {
        File.WriteAllText(_config, "{\"lan\":{\"enabled\":true,\"token\":\"" + WifiKey + "\"},"
            + "\"cameras\":{\"desktop\":true,\"extensions\":[" + extensions + "]}}");
        // the store reloads a file it sees changed: each write gets its own time
        File.SetLastWriteTimeUtc(_config, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(++_stamp));
    }

    public async Task InitializeAsync()
    {
        _cert = Lan.Certificate(_root);
        for (var attempt = 0; ; attempt++)
        {
            (_local, _usbPort, _wifi) = (UsbLink.FreeLoopbackPort(), UsbLink.FreeLoopbackPort(), UsbLink.FreeLoopbackPort());
            if (_local == _usbPort || _local == _wifi || _usbPort == _wifi) continue;
            try { _app = await StartAsync(); break; }
            catch (IOException) when (attempt < 5) { /* another process took a port between picking and binding it */ }
        }
        var thumbprint = _cert.Thumbprint;
        _http = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            SslOptions = { RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null && cert.GetCertHashString() == thumbprint },
        }) { Timeout = TimeSpan.FromSeconds(20) };
    }

    private async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(IPAddress.Loopback, _local);
            k.Listen(IPAddress.Loopback, _usbPort, l => l.UseHttps(_cert!));
            k.Listen(IPAddress.Loopback, _wifi, l => l.UseHttps(_cert!));
        });
        var app = builder.Build();
        var usb = new UsbLink(_usbPort, "pin");
        usb.SetKey("serial1", UsbKey);
        var gate = new RequestGate(_local, [$"http://127.0.0.1:{_local}", $"http://localhost:{_local}"], usb, _wifi, _store,
            _ => false, NullLogger.Instance);
        app.UseRouting();
        app.Use(gate.InvokeAsync);
        // stand-ins: only the gate's answer is under test here
        app.MapPost("/api/camera/tab", () => Results.Json(new { wanted = false }));
        app.MapGet("/api/camera/tabs", () => Results.Json(new { tabs = Array.Empty<object>() }));
        app.MapGet("/api/settings", () => Results.Json(new { secret = "x" }));
        app.MapGet("/api/camera", () => Results.Ok());
        app.MapPost("/api/restart", () => Results.Ok());
        await app.StartAsync();
        return app;
    }

    public async Task DisposeAsync()
    {
        _http?.Dispose();
        if (_app is not null) { await _app.StopAsync(); await _app.DisposeAsync(); }
        _cert?.Dispose();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private async Task<HttpStatusCode> Send(HttpMethod method, string path, string origin, string site = "none",
        string via = "local", string? key = null)
    {
        var url = via switch
        {
            "local" => $"http://127.0.0.1:{_local}{path}",
            "usb" => $"https://127.0.0.1:{_usbPort}{path}",
            _ => $"https://127.0.0.1:{_wifi}{path}",
        };
        using var req = new HttpRequestMessage(method, url);
        req.Headers.TryAddWithoutValidation("Origin", origin);
        req.Headers.TryAddWithoutValidation("Sec-Fetch-Site", site);
        if (key is not null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (method == HttpMethod.Post) req.Content = new ByteArrayContent([]);
        using var res = await _http!.SendAsync(req);
        return res.StatusCode;
    }

    [Theory]
    [InlineData("none")]
    [InlineData("cross-site")]
    public async Task AListedExtensionReachesTheTabCamerasPaths(string site)
    {
        Assert.Equal(HttpStatusCode.OK, await Send(HttpMethod.Post, "/api/camera/tab?id=x", Listed, site));
        Assert.Equal(HttpStatusCode.OK, await Send(HttpMethod.Get, "/api/camera/tabs", Listed, site));
    }

    [Theory]
    [InlineData("GET", "/api/settings")]
    [InlineData("GET", "/api/camera")]
    [InlineData("POST", "/api/restart")]
    [InlineData("POST", "/api/camera/tab/x")]
    public async Task AListedExtensionReachesNothingElse(string method, string path) =>
        Assert.Equal(HttpStatusCode.Forbidden, await Send(new HttpMethod(method), path, Listed));

    [Theory]
    [InlineData(Other)]
    [InlineData("chrome-extension://abcdefghijklmnopabcdefghijklmnoq")] // a letter past p: not an extension ID
    [InlineData("chrome-extension://ABCDEFGHIJKLMNOPABCDEFGHIJKLMNOP")] // the browser sends it in lower case only
    [InlineData("moz-extension://abcdefghijklmnopabcdefghijklmnop")]
    [InlineData("https://example.com")]
    [InlineData("http://127.0.0.1:1")]
    public async Task NoOtherOriginGetsIn(string origin)
    {
        Assert.Equal(HttpStatusCode.Forbidden, await Send(HttpMethod.Post, "/api/camera/tab?id=x", origin, "cross-site"));
        Assert.Equal(HttpStatusCode.Forbidden, await Send(HttpMethod.Get, "/api/camera/tabs", origin, "cross-site"));
    }

    [Theory]
    [InlineData("usb", null)]
    [InlineData("usb", UsbKey)]
    [InlineData("wifi", null)]
    [InlineData("wifi", WifiKey)]
    public async Task TheListDoesNothingOnTheUsbOrWifiPorts(string via, string? key)
    {
        Assert.NotEqual(HttpStatusCode.OK, await Send(HttpMethod.Post, "/api/camera/tab?id=x", Listed, via: via, key: key));
        Assert.NotEqual(HttpStatusCode.OK, await Send(HttpMethod.Get, "/api/camera/tabs", Listed, via: via, key: key));
    }

    [Fact]
    public async Task AListedExtensionIsNotTakenForThePhone()
    {
        // an extension may send any header: the app's must not register a device or mark a phone as connected
        var device = "ext" + Guid.NewGuid().ToString("N")[..20];
        using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{_local}/api/camera/tabs");
        req.Headers.TryAddWithoutValidation("Origin", Listed);
        req.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "none");
        req.Headers.TryAddWithoutValidation("X-PhoneBox-App", "0.0.1");
        req.Headers.TryAddWithoutValidation("X-PhoneBox-Device", device);
        using var res = await _http!.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.DoesNotContain(PhoneRegistry.All(), p => p.Id == device);
    }

    [Fact]
    public async Task ClearingTheListShutsItOutAtOnce()
    {
        Assert.Equal(HttpStatusCode.OK, await Send(HttpMethod.Post, "/api/camera/tab?id=x", Listed));
        WriteConfig("");
        Assert.Equal(HttpStatusCode.Forbidden, await Send(HttpMethod.Post, "/api/camera/tab?id=x", Listed));
        Assert.Equal(HttpStatusCode.Forbidden, await Send(HttpMethod.Get, "/api/camera/tabs", Listed));
    }

    [Fact]
    public async Task WithTheListEmptyByDefaultNothingChanges()
    {
        File.WriteAllText(_config, "{}");
        File.SetLastWriteTimeUtc(_config, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(++_stamp));
        Assert.Empty(_store.Get().Cameras.Extensions);
        Assert.Equal(HttpStatusCode.Forbidden, await Send(HttpMethod.Post, "/api/camera/tab?id=x", Listed));
        // the settings page itself and a request with no Origin (a script on this computer) still get in, as before
        Assert.Equal(HttpStatusCode.OK, await Send(HttpMethod.Post, "/api/camera/tab?id=x", $"http://127.0.0.1:{_local}", "same-origin"));
        using var plain = await _http!.PostAsync($"http://127.0.0.1:{_local}/api/camera/tab?id=x", new ByteArrayContent([]));
        Assert.Equal(HttpStatusCode.OK, plain.StatusCode);
    }
}

/// <summary>How the list of extensions is kept: an ID typed with or without its scheme is stored as the origin the browser
/// sends, and a line that isn't an extension ID makes the save fail with that line in the message.</summary>
public sealed class TabExtensionSettingsTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"pb-ext-settings-{Guid.NewGuid():N}.json");

    public void Dispose()
    {
        File.Delete(_path);
        File.Delete(_path + ".bak");
    }

    [Fact]
    public void AnIdIsKeptAsItsOrigin()
    {
        var store = new ConfigStore(_path);
        Assert.Null(store.Save("""
            { "cameras": { "extensions": [" ABCDEFGHIJKLMNOPABCDEFGHIJKLMNOP ", "chrome-extension://ponmlkjihgfedcbaponmlkjihgfedcba/",
              "abcdefghijklmnopabcdefghijklmnop", ""] } }
            """));
        Assert.Equal(["chrome-extension://abcdefghijklmnopabcdefghijklmnop", "chrome-extension://ponmlkjihgfedcbaponmlkjihgfedcba"],
            store.Get().Cameras.Extensions);
    }

    [Theory]
    [InlineData("abcdefghijklmnopabcdefghijklmnoq")]
    [InlineData("abcdefghijklmnop")]
    [InlineData("https://example.com")]
    [InlineData("moz-extension://abcdefghijklmnopabcdefghijklmnop")]
    public void ALineThatIsntAnIdIsRefused(string line)
    {
        var store = new ConfigStore(_path);
        var error = store.Save("{ \"cameras\": { \"extensions\": [\"" + line + "\"] } }");
        Assert.NotNull(error);
        Assert.Contains(line, error);
        Assert.Empty(store.Get().Cameras.Extensions);
    }

    [Fact]
    public void AtMostEightExtensions()
    {
        var ids = Enumerable.Range(0, CameraFeeds.MaxExtensions + 1).Select(i => "\"" + new string((char)('a' + i), 32) + "\"");
        Assert.NotNull(new ConfigStore(_path).Save("{ \"cameras\": { \"extensions\": [" + string.Join(",", ids) + "] } }"));
    }

    [Theory]
    [InlineData("abcdefghijklmnopabcdefghijklmnop", "chrome-extension://abcdefghijklmnopabcdefghijklmnop")]
    [InlineData("chrome-extension://abcdefghijklmnopabcdefghijklmnop", "chrome-extension://abcdefghijklmnopabcdefghijklmnop")]
    [InlineData("abcdefghijklmnopabcdefghijklmnopa", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ExtensionOriginReadsWhatTheUserTyped(string? typed, string? origin) =>
        Assert.Equal(origin, CameraFeeds.ExtensionOrigin(typed));
}
