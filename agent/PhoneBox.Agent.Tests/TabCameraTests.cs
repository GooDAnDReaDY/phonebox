using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// A browser tab as a Camera widget source: its pictures come from the /cast page on this computer, never from ffmpeg.
/// It follows the screen's switches (off by default, USB only unless Wi-Fi is allowed) and sign, a picture goes only to a
/// widget that asks for that tab right now, and anything that isn't a whole JPEG is refused.
/// </summary>
public sealed class TabCameraTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"phonebox-tab-{Guid.NewGuid():N}.json");
    private long _now = 1_000_000;

    public void Dispose() { File.Delete(_path); File.Delete(_path + ".bak"); }

    // a real 8×8 grey JPEG, as ffmpeg writes it (SOI, APP0, COM, DQT, SOF0, DHT, SOS, data, EOI)
    private static readonly byte[] Jpeg = Convert.FromBase64String(
        "/9j/4AAQSkZJRgABAgAAAQABAAD//gAQTGF2YzYyLjExLjEwMAD/2wBDAAgUFBcUFxsbGxsbGyAeICEhISAgICAhISEkJCQqKiokJCQhISQkKCgqKi4vLisrKisvLzIyMjw8OTlGRkhWVmf/xABKAAEAAAAAAAAAAAAAAAAAAAAAAQEAAAAAAAAAAAAAAAAAAAAAEAEAAAAAAAAAAAAAAAAAAAAAEQEAAAAAAAAAAAAAAAAAAAAA/8AAEQgACAAIAwEiAAIRAAMRAP/aAAwDAQACEQMRAD8AAA//2Q==");

    private ConfigStore Store(bool desktop, bool overWifi = false, string kind = "tab")
    {
        File.WriteAllText(_path, $$$"""
            {"cameras":{"desktop":{{{(desktop ? "true" : "false")}}},"desktopOverWifi":{{{(overWifi ? "true" : "false")}}},
              "sources":[{"id":"tab000001","kind":"{{{kind}}}","name":"Video","url":"rtsp://10.0.0.3/a"}]},
             "pages":[{"id":"p","title":"P","widgets":[{"id":"t","type":"camera","x":0,"y":0,"w":4,"h":3,"options":{"camera":"tab000001"}}]}]}
            """);
        return new ConfigStore(_path);
    }

    private CameraFeeds Make(ConfigStore store, List<CameraSource>? started = null, bool supported = true) =>
        new(store, NullLogger<CameraFeeds>.Instance, (_, source, _) =>
        {
            started?.Add(source);
            throw new InvalidOperationException("a tab never starts ffmpeg");
        }, () => _now, () => "ffmpeg", timer: false, desktopSupported: supported);

    [Fact]
    public void ATabKeepsNoAddressAndCountsAsThisComputersScreen()
    {
        var cfg = Store(desktop: true).Get();
        var tab = Assert.Single(cfg.Cameras.Sources);
        Assert.Equal(CameraFeeds.TabKind, tab.Kind);
        Assert.Equal("", tab.Url);
        Assert.True(CameraFeeds.ShowsComputer(tab.Kind));
        Assert.Contains("\"screen\":true", System.Text.Json.JsonSerializer.Serialize(cfg.ToPublic()));
    }

    [Fact]
    public void NothingIsSharedWhileTheScreenSwitchIsOff()
    {
        using var feeds = Make(Store(desktop: false));
        Assert.Equal((403, "screen-off"), (feeds.Frame(null, "p/t").Status, feeds.Frame(null, "p/t").State));
        Assert.Equal((403, false), feeds.PushTab("tab000001", Jpeg));
    }

    [Fact]
    public void ATabWorksWhereTheScreenCaptureDoesNot()
    {
        // gdigrab is Windows only; a tab comes from the browser, on any system
        var started = new List<CameraSource>();
        using var feeds = Make(Store(desktop: true), started, supported: false);
        Assert.Equal("tab-waiting", feeds.Frame(null, "p/t").State);
        Assert.Equal((200, true), feeds.PushTab("tab000001", Jpeg));
        var r = feeds.Frame(null, "p/t");
        Assert.Equal(200, r.Status);
        Assert.Equal(Jpeg, r.Jpeg);
        Assert.Empty(started);
    }

    [Fact]
    public void APictureNobodyAskedForIsDropped()
    {
        using var feeds = Make(Store(desktop: true));
        Assert.Equal((200, false), feeds.PushTab("tab000001", Jpeg));
        // the first request after it still has nothing: the page sends again only once it hears a widget wants the tab
        Assert.Equal((503, "tab-waiting"), (feeds.Frame(null, "p/t").Status, feeds.Frame(null, "p/t").State));
    }

    [Theory]
    [InlineData("page off")]
    [InlineData("other camera")]
    [InlineData("widget removed")]
    public void SavingSettingsWithoutTheWidgetStopsTheTabAtOnce(string change)
    {
        // without this the tab would still be wanted for KeepMs after the last request, and keep sending pictures
        var store = Store(desktop: true);
        using var feeds = Make(store);
        feeds.Frame(null, "p/t");
        Assert.Equal((200, true), feeds.PushTab("tab000001", Jpeg));
        var settings = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(_path))!;
        var page = settings["pages"]![0]!;
        switch (change)
        {
            case "page off": // another page stays on: the settings never turn every page off
                page["enabled"] = false;
                settings["pages"]!.AsArray().Add(System.Text.Json.Nodes.JsonNode.Parse("""{"id":"q","title":"Q","widgets":[]}"""));
                break;
            case "other camera": page["widgets"]![0]!["options"]!["camera"] = "elsewhere1"; break;
            default: page["widgets"] = new System.Text.Json.Nodes.JsonArray(); break;
        }
        Assert.Null(store.Save(settings.ToJsonString()));
        feeds.SettingsSaved();
        Assert.Equal((200, false), feeds.PushTab("tab000001", Jpeg));
    }

    [Fact]
    public void SavingSettingsKeepsATabAWidgetStillShows()
    {
        var store = Store(desktop: true);
        using var feeds = Make(store);
        feeds.Frame(null, "p/t");
        Assert.Null(store.Save(File.ReadAllText(_path).Replace("\"Video\"", "\"Film\"")));
        feeds.SettingsSaved();
        Assert.Equal((200, true), feeds.PushTab("tab000001", Jpeg));
    }

    [Fact]
    public void TheTabStopsBeingWantedWhenTheWidgetStopsAsking()
    {
        using var feeds = Make(Store(desktop: true));
        feeds.Frame(null, "p/t");
        Assert.True(feeds.PushTab("tab000001", null).Wanted);
        _now += CameraFeeds.KeepMs + 1;
        feeds.Tick();
        Assert.False(feeds.PushTab("tab000001", null).Wanted);
    }

    [Fact]
    public void AnOldPictureIsNeverShownAsLive()
    {
        using var feeds = Make(Store(desktop: true));
        feeds.Frame(null, "p/t");
        feeds.PushTab("tab000001", Jpeg);
        Assert.Equal(200, feeds.Frame(null, "p/t", fresh: true).Status);
        _now += CameraFeeds.FreshMs + 1; // the /cast page was closed
        Assert.Equal((503, "tab-waiting"), (feeds.Frame(null, "p/t").Status, feeds.Frame(null, "p/t").State));
    }

    [Theory]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A })] // a PNG
    [InlineData(new byte[] { 0xFF, 0xD8, 0x00, 0x00 })]             // a JPEG cut short
    [InlineData(new byte[] { 0xFF, 0xD9 })]
    [InlineData(new byte[] { 0xFF, 0xD8, 0x01, 0x02, 0xFF, 0xD9 })] // the markers with no picture between them
    public void OnlyAWholeJpegIsTaken(byte[] body)
    {
        using var feeds = Make(Store(desktop: true));
        feeds.Frame(null, "p/t");
        Assert.Equal(400, feeds.PushTab("tab000001", body).Status);
        Assert.Equal("tab-waiting", feeds.Frame(null, "p/t").State);
    }

    [Fact]
    public void TheMarkersAloneDontMakeAJpeg()
    {
        Assert.True(CameraFeeds.IsJpeg(Jpeg));
        // SOI and EOI with no picture between them
        Assert.False(CameraFeeds.IsJpeg([0xFF, 0xD8, 0x01, 0x02, 0xFF, 0xD9]));
        Assert.False(CameraFeeds.IsJpeg([0xFF, 0xD8, 0xFF, 0xD9]));
        var sos = IndexOf(Jpeg, 0xFF, 0xDA);
        var sof = IndexOf(Jpeg, 0xFF, 0xC0);
        // the scan header with no image data after it
        Assert.False(CameraFeeds.IsJpeg([.. Jpeg[..(sos + 2 + ((Jpeg[sos + 2] << 8) | Jpeg[sos + 3]))], 0xFF, 0xD9]));
        // cut inside the headers, with EOI stuck on
        Assert.False(CameraFeeds.IsJpeg([.. Jpeg[..(sof + 6)], 0xFF, 0xD9]));
        // no frame header (SOF) before the scan
        Assert.False(CameraFeeds.IsJpeg([.. Jpeg[..sof], .. Jpeg[(sof + 2 + ((Jpeg[sof + 2] << 8) | Jpeg[sof + 3]))..]]));
        // a frame 0 pixels wide
        var empty = (byte[])Jpeg.Clone();
        empty[sof + 7] = 0; empty[sof + 8] = 0;
        Assert.False(CameraFeeds.IsJpeg(empty));
    }

    private static int IndexOf(byte[] b, byte x, byte y)
    {
        for (var i = 2; i + 1 < b.Length; i++) if (b[i] == x && b[i + 1] == y) return i;
        return -1;
    }

    [Fact]
    public void ATooLargePictureIsRefused()
    {
        var big = new byte[CameraFeeds.MaxTabFrame + 1];
        big[0] = 0xFF; big[1] = 0xD8; big[^2] = 0xFF; big[^1] = 0xD9;
        Assert.False(CameraFeeds.IsJpeg(big));
    }

    [Fact]
    public void OnlyATabSourceTakesPictures()
    {
        using var feeds = Make(Store(desktop: true, kind: "rtsp"));
        Assert.Equal(404, feeds.PushTab("tab000001", Jpeg).Status);
        Assert.Equal(404, feeds.PushTab("nothere00", Jpeg).Status);
        Assert.Equal(404, feeds.PushTab(null, Jpeg).Status);
    }

    [Fact]
    public void TheTabGoesOverWifiOnlyWhenAllowed()
    {
        using (var feeds = Make(Store(desktop: true)))
        {
            Assert.Equal((403, "screen-wifi"), (feeds.Frame(null, "p/t", route: CameraRoute.Wifi).Status, feeds.Frame(null, "p/t", route: CameraRoute.Wifi).State));
            Assert.Equal("tab-waiting", feeds.Frame(null, "p/t", route: CameraRoute.Usb).State);
        }
        using (var feeds = Make(Store(desktop: true, overWifi: true)))
            Assert.Equal("tab-waiting", feeds.Frame(null, "p/t", route: CameraRoute.Wifi).State);
    }

    [Fact]
    public void TheTabGoesOnlyToAWidgetThatShowsTheScreenSign()
    {
        using var feeds = Make(Store(desktop: true));
        Assert.Equal((409, "screen-changed"), (feeds.Frame(null, "p/t", screenSign: false).Status, feeds.Frame(null, "p/t", screenSign: false).State));
        Assert.Equal("tab-waiting", feeds.Frame(null, "p/t", screenSign: true).State);
    }

    [Fact]
    public void TurningTheSwitchOffStopsTheTab()
    {
        var store = Store(desktop: true);
        var on = File.ReadAllText(_path);
        using var feeds = Make(store);
        feeds.Frame(null, "p/t");
        feeds.PushTab("tab000001", Jpeg);
        Assert.Null(store.Save(File.ReadAllText(_path).Replace("\"desktop\":true", "\"desktop\":false")));
        feeds.Tick();
        Assert.Equal(403, feeds.PushTab("tab000001", Jpeg).Status);
        Assert.Equal((403, "screen-off"), (feeds.Frame(null, "p/t").Status, feeds.Frame(null, "p/t").State));
        // the feed itself is gone, not just refused: back on (with no SettingsSaved), the old picture isn't shown again
        Assert.Null(store.Save(on));
        var r = feeds.Frame(null, "p/t");
        Assert.Equal((503, "tab-waiting"), (r.Status, r.State));
        Assert.Null(r.Jpeg);
    }

    [Fact]
    public void AListedExtensionSeesTheTabCamerasOnlyWhileTheScreenSwitchIsOn()
    {
        // #1570: turning the screen switch off shuts a listed extension out of the names as well as the pictures
        using var on = Make(Store(desktop: true));
        var list = System.Text.Json.JsonSerializer.SerializeToElement(on.TabSources());
        Assert.True(list.GetProperty("on").GetBoolean());
        Assert.Equal("tab000001", list.GetProperty("tabs")[0].GetProperty("Id").GetString());

        using var off = Make(Store(desktop: false));
        list = System.Text.Json.JsonSerializer.SerializeToElement(off.TabSources());
        Assert.False(list.GetProperty("on").GetBoolean());
        Assert.Equal(0, list.GetProperty("tabs").GetArrayLength());
    }

    [Fact]
    public void ARequestForTheRtspCameraBeforeItBecameATabDoesntCount()
    {
        // config.json edited by hand: the same id was an RTSP camera a widget was showing
        var store = Store(desktop: true, kind: "rtsp");
        using var feeds = new CameraFeeds(store, NullLogger<CameraFeeds>.Instance, (_, _, _) => new Running(), () => _now, () => "ffmpeg",
            timer: false, desktopSupported: true);
        var rtsp = File.ReadAllText(_path);
        Assert.Equal("starting", feeds.Frame(null, "p/t").State); // the RTSP feed runs, and holds the widget's request
        Assert.Null(store.Save(rtsp.Replace("\"kind\":\"rtsp\"", "\"kind\":\"tab\"")));
        Assert.Equal(CameraFeeds.TabKind, store.Get().Cameras.Sources[0].Kind);
        // no widget has asked for it as a tab yet: the page is told not to send
        Assert.Equal((200, false), feeds.PushTab("tab000001", Jpeg));
        // once one does, it is
        Assert.Equal("tab-waiting", feeds.Frame(null, "p/t").State);
        Assert.Equal((200, true), feeds.PushTab("tab000001", Jpeg));
    }

    [Fact]
    public void SeveralTabsMayBeAddedAndEachKeepsItsId()
    {
        File.WriteAllText(_path, """
            {"cameras":{"sources":[{"id":"tab000001","kind":"tab"},{"id":"tab000002","kind":"tab","name":"Music"}]}}
            """);
        var sources = new ConfigStore(_path).Get().Cameras.Sources;
        Assert.Equal(["tab000001", "tab000002"], sources.Select(s => s.Id));
        Assert.All(sources, s => Assert.Equal(CameraFeeds.TabKind, s.Kind));
    }

    private sealed class Running : ICameraRun
    {
        public bool HasEnded => false;
        public string? LastError => null;
        public void Dispose() { }
    }

    [Fact]
    public void TabsAndDecodersAreCountedApart()
    {
        // four RTSP cameras and four tabs, each on a widget of its own
        var rtsp = Enumerable.Range(1, CameraFeeds.MaxRunning).Select(i => $"cam00000{i}").ToArray();
        var tabs = Enumerable.Range(1, CameraFeeds.MaxRunningTabs).Select(i => $"tab00000{i}").ToArray();
        var sources = string.Join(",", rtsp.Select((id, i) => $$"""{"id":"{{id}}","name":"C{{i}}","url":"rtsp://10.0.0.{{i + 1}}/a"}""")
            .Concat(tabs.Select(id => $$"""{"id":"{{id}}","kind":"tab"}""")));
        var widgets = string.Join(",", rtsp.Concat(tabs).Select(id => $$$"""{"id":"{{{id}}}","type":"camera","x":0,"y":0,"w":4,"h":3,"options":{"camera":"{{{id}}}"}}"""));
        File.WriteAllText(_path, $$$"""{"cameras":{"desktop":true,"sources":[{{{sources}}}]},"pages":[{"id":"p","title":"P","widgets":[{{{widgets}}}]}]}""");
        var started = new List<CameraSource>();
        using var feeds = new CameraFeeds(new ConfigStore(_path), NullLogger<CameraFeeds>.Instance, (_, source, _) =>
        {
            started.Add(source);
            return new Running();
        }, () => _now, () => "ffmpeg", timer: false, desktopSupported: true);

        // the tabs first: they take none of the decoders' places
        Assert.All(tabs, id => Assert.Equal("tab-waiting", feeds.Frame(null, "p/" + id).State));
        Assert.All(rtsp, id => Assert.NotEqual("busy", feeds.Frame(null, "p/" + id).State));
        Assert.Equal(rtsp, started.Select(s => s.Id));
        // and a full set of decoders leaves the tabs alone too
        Assert.All(tabs, id => Assert.Equal("tab-waiting", feeds.Frame(null, "p/" + id).State));
    }
}
