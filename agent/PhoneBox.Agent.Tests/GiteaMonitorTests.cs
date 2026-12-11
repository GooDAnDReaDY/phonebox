using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using PhoneBox.Agent;
using Xunit;

public sealed class GiteaMonitorTests : IDisposable
{
    private const string Host = "https://gitea.example.com";
    private const string Token = "0123456789abcdef0123456789abcdef01234567";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pb-gitea-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTime _time = new(DateTimeOffset.Parse("2026-12-08T12:00:00Z"));
    private readonly FakeGitea _gitea = new();
    private readonly ListLogger<GiteaMonitor> _log = new();

    public GiteaMonitorTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    // ---------------------------------------------------------------- set-up

    private static string Json(bool enabled = true, string? host = Host, string? token = Token, bool widget = true,
        bool pageEnabled = true, bool notes = false) =>
        JsonSerializer.Serialize(new
        {
            gitea = new { enabled, host, token },
            pages = new[]
            {
                new { id = "home", title = "Home", enabled = true, widgets = Array.Empty<object>() },
                new { id = "p", title = "P", enabled = pageEnabled, widgets = widget ? new object[] { new { id = "g", type = "gitea", x = 0, y = 0, w = 4, h = 4, options = new { notifications = notes } } } : [] },
            },
        });

    private (ConfigStore Store, GiteaMonitor Monitor) Start(string json)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, json);
        var store = new ConfigStore(path);
        return (store, new GiteaMonitor(store, _log, _gitea, _time));
    }

    private static void Save(ConfigStore store, string json)
    {
        File.WriteAllText(store.Path, json);
        File.SetLastWriteTimeUtc(store.Path, DateTime.UtcNow.AddSeconds(5)); // a new stamp, so the store reads it again
    }

    // ---------------------------------------------------------------- when it asks

    [Theory]
    [InlineData(false, Host, Token, true, true)]           // Gitea off
    [InlineData(true, null, Token, true, true)]           // no address
    [InlineData(true, Host, null, true, true)]            // no token
    [InlineData(true, Host, Token, false, true)]          // no widget
    [InlineData(true, Host, Token, true, false)]          // the widget's page is off
    [InlineData(true, "not-an-address", Token, true, true)] // an address that is not one: never sent
    [InlineData(true, Host, "with\"quote", true, true)]  // a token that could end the header early: never sent
    public async Task NoRequestWithoutTheAddressTheTokenOrAWidget(bool enabled, string? host, string? token, bool widget, bool pageEnabled)
    {
        var (_, monitor) = Start(Json(enabled, host, token, widget, pageEnabled));
        await monitor.Tick(CancellationToken.None);
        Assert.Empty(_gitea.Calls);
        Assert.Empty(monitor.Snapshot().ReviewRequests);
        Assert.Empty(monitor.Snapshot().MyPrs);
    }

    [Fact]
    public async Task OnlyGetRequestsToThatServerWithTheTokenInAHeaderNeverInTheAddress()
    {
        var (_, monitor) = Start(Json());
        await monitor.Tick(CancellationToken.None);
        Assert.NotEmpty(_gitea.Calls);
        foreach (var call in _gitea.Calls)
        {
            Assert.Equal(HttpMethod.Get, call.Method);
            Assert.Equal("gitea.example.com", call.Uri.Host);
            Assert.StartsWith("/api/v1/", call.Uri.AbsolutePath);
            Assert.DoesNotContain(Token, call.Uri.AbsoluteUri);
            Assert.Equal("token " + Token, call.Auth);
        }
    }

    [Fact]
    public async Task OneReadingEveryFiveMinutesHoweverManyAsk()
    {
        var (_, monitor) = Start(Json());
        await monitor.Tick(CancellationToken.None);
        var calls = _gitea.Calls.Count;
        for (var i = 0; i < 5; i++) { monitor.Snapshot(); await monitor.Tick(CancellationToken.None); }
        Assert.Equal(calls, _gitea.Calls.Count);
        _time.Now += GiteaMonitor.PollEvery;
        await monitor.Tick(CancellationToken.None);
        Assert.Equal(calls * 2, _gitea.Calls.Count);
    }

    // ---------------------------------------------------------------- what the phone gets

    [Fact]
    public async Task ThePullRequestsAndTheNotificationCountWithNoAddressAndNoToken()
    {
        var (_, monitor) = Start(Json());
        await monitor.Tick(CancellationToken.None);
        var s = monitor.Snapshot();
        Assert.Equal("vadim", s.User);
        Assert.Equal(3, s.Notifications);
        Assert.Equal("phonebox/agent", s.ReviewRequests[0].Repo);
        Assert.Equal(1514, s.ReviewRequests[0].Number);
        Assert.Equal("Stabilize the audio meter browser fixture", s.ReviewRequests[0].Title);
        Assert.Equal("someone", s.ReviewRequests[0].Author);
        Assert.False(s.ReviewRequests[0].Draft);
        Assert.Equal("SUCCESS", s.MyPrs[0].Ci);        // the CI state of the newest pull requests
        Assert.True(s.MyPrs[1].Draft);
        Assert.Null(s.Error);

        var json = JsonSerializer.Serialize(s);
        Assert.DoesNotContain("gitea.example.com", json);   // never the address
        Assert.DoesNotContain(Token, json);                 // never the token
        Assert.DoesNotContain("main", json);                // never a branch name
    }

    [Fact]
    public async Task TheNotificationTitlesOnlyTravelWithTheWidgetsOwnOption()
    {
        var (_, monitor) = Start(Json());
        await monitor.Tick(CancellationToken.None);
        Assert.Empty(monitor.Snapshot().NotificationItems);

        var (_, withOption) = Start(Json(notes: true));
        await withOption.Tick(CancellationToken.None);
        var items = withOption.Snapshot().NotificationItems;
        Assert.NotEmpty(items);
        Assert.Equal("Stabilize the audio meter browser fixture", items[0].Title);
        Assert.Equal("PullRequest", items[0].Type);
    }

    [Fact]
    public async Task TheTokenNeverReachesThePhoneTheSettingsPageOrTheLog()
    {
        var (store, monitor) = Start(Json());
        await monitor.Tick(CancellationToken.None);
        var cfg = store.Get();
        Assert.Equal(Token, cfg.Gitea.Token);

        var pub = JsonSerializer.Serialize(cfg.ToPublic());
        Assert.DoesNotContain(Token, pub);
        Assert.DoesNotContain(Host, pub);

        var settings = JsonSerializer.SerializeToNode(cfg, ConfigStore.WriteOpts)!.AsObject();
        GiteaConfig.Redact(settings);
        var page = settings.ToJsonString();
        Assert.DoesNotContain(Token, page);
        Assert.True(settings["gitea"]!["tokenSet"]!.GetValue<bool>());

        _gitea.Status = HttpStatusCode.Unauthorized;
        _time.Now += GiteaMonitor.PollEvery;
        await monitor.Tick(CancellationToken.None);
        Assert.All(_log.Lines, l => { Assert.DoesNotContain(Token, l); Assert.DoesNotContain(Host, l); });
        Assert.DoesNotContain(Token, monitor.Snapshot().Error ?? "");
    }

    [Fact]
    public void ASaveWithoutTheTokenKeepsItAndAnEmptyOneRemovesIt()
    {
        var stored = new GiteaConfig { Enabled = true, Host = Host, Token = Token };
        var proposed = new AgentConfig { Gitea = new GiteaConfig { Enabled = true, Host = Host } };
        Assert.True(GiteaConfig.KeepSecrets(proposed, stored));
        Assert.Equal(Token, proposed.Gitea.Token);

        var removed = new AgentConfig { Gitea = new GiteaConfig { Enabled = true, Host = Host, Token = "" } };
        GiteaConfig.KeepSecrets(removed, stored);
        Assert.Null(GiteaConfig.Normalized(removed.Gitea).Token);
    }

    [Fact]
    public async Task ARefusedTokenClearsThePullRequestsAndStopsAskingUntilItChanges()
    {
        var (store, monitor) = Start(Json());
        await monitor.Tick(CancellationToken.None);
        Assert.NotEmpty(monitor.Snapshot().ReviewRequests);

        _gitea.Status = HttpStatusCode.Unauthorized;
        _time.Now += GiteaMonitor.PollEvery;
        await monitor.Tick(CancellationToken.None);
        var s = monitor.Snapshot();
        Assert.Empty(s.ReviewRequests);
        Assert.Empty(s.MyPrs);
        Assert.Contains("refused", s.Error);

        var calls = _gitea.Calls.Count;
        _time.Now += TimeSpan.FromHours(2);
        await monitor.Tick(CancellationToken.None);
        Assert.Equal(calls, _gitea.Calls.Count);

        _gitea.Status = HttpStatusCode.OK;
        Save(store, Json(token: Token + "x"));
        await monitor.Tick(CancellationToken.None);
        Assert.True(_gitea.Calls.Count > calls);
        Assert.NotEmpty(monitor.Snapshot().ReviewRequests);
    }

    [Fact]
    public async Task AnOtherFailureKeepsTheLastPullRequestsAndBacksOff()
    {
        var (_, monitor) = Start(Json());
        await monitor.Tick(CancellationToken.None);
        _gitea.Status = HttpStatusCode.BadGateway;
        _time.Now += GiteaMonitor.PollEvery;
        await monitor.Tick(CancellationToken.None);
        var s = monitor.Snapshot();
        Assert.NotEmpty(s.ReviewRequests);
        Assert.Contains("HTTP 502", s.Error);
    }

    [Fact]
    public async Task TurningGiteaOffEmptiesTheList()
    {
        var (store, monitor) = Start(Json());
        await monitor.Tick(CancellationToken.None);
        Save(store, Json(enabled: false));
        Assert.Empty(monitor.Snapshot().ReviewRequests);
        await monitor.Tick(CancellationToken.None);
        Assert.Empty(monitor.Snapshot().ReviewRequests);
    }

    [Fact]
    public async Task TheSearchForMyOwnPullRequestsAsksForCreatedAndSkipsTheOtherUsers()
    {
        var (_, monitor) = Start(Json());
        await monitor.Tick(CancellationToken.None);

        // Gitea's issue search has no created_by parameter, so the query asks for created and the answer is checked here
        var mine = _gitea.Calls.Where(c => c.Uri.AbsolutePath == "/api/v1/repos/issues/search" && !c.Uri.Query.Contains("review_requested")).ToList();
        Assert.Single(mine);
        Assert.Contains("created=true", mine[0].Uri.Query);
        Assert.DoesNotContain("created_by", mine[0].Uri.Query);

        var s = monitor.Snapshot();
        Assert.Equal(2, s.MyPrs.Count);
        Assert.All(s.MyPrs, pr => Assert.Equal("vadim", pr.Author));
    }

    [Fact]
    public async Task TheCiBudgetGoesToTheUsersOwnPullRequestsOnly()
    {
        var (_, monitor) = Start(Json());
        await monitor.Tick(CancellationToken.None);

        // the review request gets no CI state: the budget is for the user's own pull requests
        Assert.DoesNotContain(_gitea.Calls, c => c.Uri.AbsolutePath.EndsWith("/pulls/1514"));
        Assert.Contains(_gitea.Calls, c => c.Uri.AbsolutePath.EndsWith("/pulls/1"));
    }

    [Fact]
    public void AChangedServerAddressClearsTheSavedToken()
    {
        var stored = new GiteaConfig { Enabled = true, Host = Host, Token = Token };

        var proposed = new AgentConfig { Gitea = new GiteaConfig { Enabled = true, Host = "https://other.example.com" } };
        Assert.False(GiteaConfig.KeepSecrets(proposed, stored));
        Assert.Null(proposed.Gitea.Token); // the token of one server is never sent to another

        var same = new AgentConfig { Gitea = new GiteaConfig { Enabled = true, Host = Host } };
        Assert.True(GiteaConfig.KeepSecrets(same, stored));
        Assert.Equal(Token, same.Gitea.Token);
    }

    [Fact]
    public void AChangedServerAddressDropsOnlyTheStoredToken()
    {
        var stored = new GiteaConfig { Enabled = true, Host = Host, Token = Token };
        const string typed = "fedcba9876543210fedcba9876543210fedcba98";

        // a token typed in the same save belongs to the new server and stays
        var proposed = new AgentConfig { Gitea = new GiteaConfig { Enabled = true, Host = "https://other.example.com", Token = typed } };
        Assert.False(GiteaConfig.KeepSecrets(proposed, stored));
        Assert.Equal(typed, proposed.Gitea.Token);

        // the first setup: there is no stored token, and the typed one is not lost either
        var first = new AgentConfig { Gitea = new GiteaConfig { Enabled = true, Host = "https://other.example.com", Token = typed } };
        Assert.False(GiteaConfig.KeepSecrets(first, new GiteaConfig { Enabled = true }));
        Assert.Equal(typed, first.Gitea.Token);
    }

    [Fact]
    public void APublicAddressWithATrailingDotIsNotLocal()
    {
        // the dot of a fully written address does not turn a public address into a local one
        Assert.False(GiteaConfig.LocalAddress("8.8.8.8."));
        Assert.Null(GiteaConfig.CleanHost("http://8.8.8.8./"));
        // and a local one stays local
        Assert.True(GiteaConfig.LocalAddress("127.0.0.1."));
        Assert.NotNull(GiteaConfig.CleanHost("http://127.0.0.1./"));
    }

    [Theory]
    [InlineData("https://gitea.example.com")]
    [InlineData("http://127.0.0.1:3000")]
    [InlineData("http://localhost:3000")]
    [InlineData("http://192.168.1.10:3000")]
    public void HttpsOrAServerOnThisComputerOrInTheLocalNetworkIsAnAddress(string address) =>
        Assert.NotNull(GiteaConfig.CleanHost(address));

    [Fact]
    public void PlainHttpIsRefusedForAPublicServer() => Assert.Null(GiteaConfig.CleanHost("http://gitea.example.com"));

    [Fact]
    public void ThePhoneMayAskTheAgentForTheGiteaAnswer()
    {
        Assert.True(Lan.AllowedOverLan(new PathString("/api/gitea")));
    }

    // ---------------------------------------------------------------- fakes

    private sealed class FakeTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>Gitea's API v1 as far as the monitor uses it.</summary>
    private sealed class FakeGitea : HttpMessageHandler
    {
        public readonly List<(HttpMethod Method, Uri Uri, string? Auth)> Calls = [];
        public HttpStatusCode Status = HttpStatusCode.OK;

        /// <summary>The limit the monitor asked for, exactly ("limit=1" is not "limit=12").</summary>
        private static string? Limit(string query) =>
            query.TrimStart('?').Split('&').FirstOrDefault(p => p.StartsWith("limit="))?.Substring("limit=".Length);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            lock (Calls) Calls.Add((request.Method, uri, request.Headers.TryGetValues("Authorization", out var a) ? a.Single() : null));
            if (Status != HttpStatusCode.OK)
                return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Status == HttpStatusCode.Unauthorized ? $"invalid token {Token}" : "") });

            var path = uri.AbsolutePath;
            var query = uri.Query;
            string body;
            long total = -1;
            if (path == "/api/v1/user") body = """{"login":"vadim"}""";
            else if (path == "/api/v1/repos/issues/search" && query.Contains("review_requested=true"))
                body = """[{"number":1514,"title":"Stabilize the audio meter browser fixture","state":"open","updated_at":"2026-12-08T09:00:00Z","user":{"login":"someone"},"repository":{"full_name":"phonebox/agent"},"pull_request":{"draft":false}}]""";
            else if (path == "/api/v1/repos/issues/search")
                body = """[{"number":1,"title":"Gitea: read the pull requests of your own server","state":"open","updated_at":"2026-12-08T10:00:00Z","user":{"login":"vadim"},"repository":{"full_name":"phonebox/agent"},"pull_request":{"draft":false}},{"number":2,"title":"Document the Gitea access token","state":"open","updated_at":"2026-12-08T10:00:00Z","user":{"login":"vadim"},"repository":{"full_name":"phonebox/agent"},"pull_request":{"draft":true}},{"number":3,"title":"Someone else's pull request","state":"open","updated_at":"2026-12-08T10:00:00Z","user":{"login":"someone"},"repository":{"full_name":"phonebox/agent"},"pull_request":{"draft":false}}]""";
            else if (path == "/api/v1/notifications" && Limit(query) == "1")
            {
                body = "[]";
                total = 3;
            }
            else if (path == "/api/v1/notifications")
                body = """[{"id":1,"unread":true,"updated_at":"2026-12-08T08:00:00Z","repository":{"full_name":"phonebox/agent"},"subject":{"title":"Stabilize the audio meter browser fixture","type":"PullRequest","url":"https://gitea.example.com/phonebox/agent/pulls/1514"}}]""";
            else if (path.EndsWith("/pulls/1") || path.EndsWith("/pulls/2") || path.EndsWith("/pulls/1514"))
                body = """{"number":1,"head":{"ref":"main","sha":"abc123"}}""";
            else if (path.Contains("/commits/"))
                body = """{"state":"success","statuses":[]}""";
            else throw new InvalidOperationException("unexpected call " + path + query);

            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (total >= 0) response.Headers.TryAddWithoutValidation("X-Total-Count", total.ToString());
            return Task.FromResult(response);
        }
    }
}
