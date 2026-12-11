using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PhoneBox.Agent;
using Xunit;

/// <summary>Cline's account balance, read with the sign-in of the Cline CLI. These tests never read ~/.cline or call the network.</summary>
public sealed class ClineQuotaTests : IDisposable
{
    private const string Token = "fixture-bearer";
    private readonly string _root = Directory.CreateTempSubdirectory("phonebox-cline-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static long At(string iso) =>
        DateTimeOffset.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUnixTimeMilliseconds();

    private static readonly long Now = At("2026-12-10T12:00:00Z");

    private string SettingsPath => Path.Combine(_root, "providers.json");

    private void WriteSignIn(string token = Token, long? expiresAt = null, string account = "usr-01TEST")
    {
        var expires = expiresAt ?? At("2026-12-20T00:00:00Z");
        File.WriteAllText(SettingsPath,
            "{\"version\":1,\"providers\":{\"cline\":{\"settings\":{\"provider\":\"cline\",\"auth\":{\"accessToken\":\""
            + token + "\",\"refreshToken\":\"fixture-refresh\",\"expiresAt\":" + expires
            + ",\"accountId\":\"" + account + "\"}},\"tokenSource\":\"oauth\"}}}");
    }

    private (QuotaMonitor Agent, Script Http, ListLog Log) Agent()
    {
        var http = new Script();
        var log = new ListLog();
        return (new QuotaMonitor(log) { ClineSettingsPath = SettingsPath, HttpHandler = http }, http, log);
    }

    [Fact]
    public void TheSignInIsReadWithoutThePrefixTheCliPutsInFront()
    {
        WriteSignIn("workos:" + Token);
        var credentials = ClineQuota.ReadCredentials(SettingsPath);
        Assert.NotNull(credentials);
        Assert.Equal(Token, credentials!.Value.Token);
        Assert.Equal("usr-01TEST", credentials.Value.AccountId);
        Assert.Equal(At("2026-12-20T00:00:00Z"), credentials.Value.ExpiresAt);
    }

    [Fact]
    public void TheCliCanWriteItsTokenWhileTheFileIsRead()
    {
        WriteSignIn();
        // the file is the CLI's own, and it writes the token while PhoneBox reads it: our handle must not block that
        // (the CLI writes it the way Node does, with the file shared)
        using var reader = ClineQuota.OpenSettings(SettingsPath);
        using var writer = new FileStream(SettingsPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
    }

    [Fact]
    public void TheSignInIsReadWhileTheCliWritesIt()
    {
        WriteSignIn();
        using var writer = new FileStream(SettingsPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        var credentials = ClineQuota.ReadCredentials(SettingsPath);
        Assert.NotNull(credentials);
    }

    [Fact]
    public void ClineIsAskedForACardOnly()
    {
        // Cline has no limits: a clock's status line and a quota ring would show nothing, so they are not asked for
        var clock = Path.Combine(_root, "clock.json");
        File.WriteAllText(clock, """{"pages":[{"id":"p","title":"P","enabled":true,"widgets":[{"id":"w","type":"clock","x":0,"y":0,"w":4,"h":3,"options":{"status":true,"providers":["cline"]}}]}]}""");
        Assert.False(new ConfigStore(clock).Get().ShowClineQuota());
        var ring = Path.Combine(_root, "ring.json");
        File.WriteAllText(ring, """{"pages":[{"id":"p","title":"P","enabled":true,"widgets":[{"id":"w","type":"quotaring","x":0,"y":0,"w":4,"h":3,"options":{"provider":"cline"}}]}]}""");
        Assert.False(new ConfigStore(ring).Get().ShowClineQuota());
        var card = Path.Combine(_root, "card.json");
        File.WriteAllText(card, """{"pages":[{"id":"p","title":"P","enabled":true,"widgets":[{"id":"w","type":"quotas","x":0,"y":0,"w":4,"h":3,"options":{"providers":["cline"]}}]}]}""");
        Assert.True(new ConfigStore(card).Get().ShowClineQuota());
    }

    [Fact]
    public void NoSignInIsNoCredentials()
    {
        Assert.Null(ClineQuota.ReadCredentials(Path.Combine(_root, "missing.json")));
        File.WriteAllText(SettingsPath, "{\"providers\":{}}");
        Assert.Null(ClineQuota.ReadCredentials(SettingsPath));
    }

    [Fact]
    public void TheBalanceIsReadAsDollars()
    {
        var reply = ClineQuota.ParseBalance("{\"balance\":12400000,\"userId\":\"usr-01TEST\"}", "Pro");
        Assert.NotNull(reply.Reading);
        Assert.Equal("$12.40 left", reply.Reading!.Value.Plan);
        Assert.Equal("Pro", reply.Reading.Value.Extra);
        Assert.Empty(reply.Reading.Value.Limits);
    }

    [Fact]
    public void TheWrappedBalanceIsReadAsDollars()
    {
        // the account API wraps its answers in {"success": true, "data": {...}}
        var reply = ClineQuota.ParseBalance(
            "{\"success\":true,\"data\":{\"balance\":12400000,\"userId\":\"usr-01TEST\"}}", "Pro");
        Assert.NotNull(reply.Reading);
        Assert.Equal("$12.40 left", reply.Reading!.Value.Plan);
        Assert.Equal("Pro", reply.Reading.Value.Extra);
        Assert.Empty(reply.Reading.Value.Limits);
    }

    [Fact]
    public void AFailedReplyIsAnError()
    {
        // {"success": false} carries no reading, so the card shows the error instead of a number
        var reply = ClineQuota.ParseBalance(
            "{\"success\":false,\"error\":\"Not enough credits available\"}");
        Assert.Null(reply.Reading);
        Assert.Contains("Not enough credits available", reply.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void ABadReplyIsNoReading()
    {
        Assert.Null(ClineQuota.ParseBalance("not json").Reading);
        Assert.Null(ClineQuota.ParseBalance("{\"balance\":\"12\"}").Reading);
        Assert.Null(ClineQuota.ParseBalance("{\"success\":true,\"data\":{\"balance\":\"12\"}}").Reading);
    }

    [Fact]
    public void ThePlanNameIsRead()
    {
        Assert.Equal("Pro", ClineQuota.ParsePlanName("{\"plan\":{\"displayName\":\"Pro\"},\"currentPeriodEnd\":\"2027-01-01T00:00:00Z\"}"));
        Assert.Equal("Pro", ClineQuota.ParsePlanName("{\"plan\":{\"name\":\"Pro\"}}"));
        Assert.Null(ClineQuota.ParsePlanName("{\"plan\":{}}"));
    }

    [Fact]
    public void TheWrappedPlanNameIsRead()
    {
        // the account API wraps its answers in {"success": true, "data": {...}}
        Assert.Equal("ClinePass Monthly", ClineQuota.ParsePlanName(
            "{\"success\":true,\"data\":{\"plan\":{\"id\":\"plan-1\",\"displayName\":\"ClinePass Monthly\",\"interval\":\"Monthly\"},\"planHistoryId\":\"history-1\",\"subscriptionId\":\"sub-1\",\"userId\":\"usr-01TEST\"}}"));
        Assert.Null(ClineQuota.ParsePlanName("{\"success\":false,\"error\":\"Not signed in\"}"));
    }

    [Fact]
    public async Task ASignedInAccountPublishesTheBalance()
    {
        WriteSignIn();
        var (agent, http, log) = Agent();
        // the account API wraps its answers in {"success": true, "data": {...}}
        http.Reply = req => req.RequestUri!.AbsolutePath.EndsWith("/plan", StringComparison.Ordinal)
            ? Json("{\"success\":true,\"data\":{\"plan\":{\"id\":\"plan-1\",\"displayName\":\"Pro\",\"interval\":\"Monthly\"},\"planHistoryId\":\"history-1\",\"subscriptionId\":\"sub-1\",\"userId\":\"usr-01TEST\"}}")
            : Json("{\"success\":true,\"data\":{\"balance\":12400000,\"userId\":\"usr-01TEST\"}}");
        await agent.ClineTickAsync(Now, default);

        var cline = Assert.Single(agent.Snapshot(Now), p => p.Id == "cline");
        Assert.Equal("$12.40 left", cline.Plan);
        Assert.Equal("Pro", cline.Extra);
        Assert.Contains(http.Urls, u => u.Contains("/users/usr-01TEST/balance", StringComparison.Ordinal));
        Assert.All(http.Tokens, t => Assert.Equal(Token, t));
        var published = JsonSerializer.Serialize(agent.Snapshot(Now), ConfigStore.WriteOpts);
        Assert.DoesNotContain(Token, published, StringComparison.Ordinal);
        Assert.DoesNotContain(log.Lines, line => line.Contains(Token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFailedReplyShowsTheErrorOnTheCard()
    {
        WriteSignIn();
        var (agent, http, _) = Agent();
        http.Reply = _ => Json("{\"success\":false,\"error\":\"Not enough credits available\"}");
        await agent.ClineTickAsync(Now, default);

        var cline = Assert.Single(agent.Snapshot(Now), p => p.Id == "cline");
        Assert.Contains("Not enough credits available", cline.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("$", cline.Plan, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnExpiredSignInIsNotSent()
    {
        WriteSignIn(expiresAt: At("2020-01-01T00:00:00Z"));
        var (agent, http, _) = Agent();
        http.Reply = _ => throw new InvalidOperationException("the expired token was sent");
        await agent.ClineTickAsync(Now, default);
        Assert.Empty(http.Urls);
        var cline = Assert.Single(agent.Snapshot(Now), p => p.Id == "cline");
        Assert.Contains("expired", cline.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task NoSignInSaysSoAndAsksNothing()
    {
        var (agent, http, _) = Agent();
        await agent.ClineTickAsync(Now, default);
        Assert.Empty(http.Urls);
        Assert.Contains("Not signed in", Assert.Single(agent.Snapshot(Now), p => p.Id == "cline").Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARefusedTokenIsNotSentAgain()
    {
        WriteSignIn();
        var (agent, http, log) = Agent();
        http.Reply = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);
        await agent.ClineTickAsync(Now, default);
        await agent.ClineTickAsync(Now + 60_000, default);
        Assert.Single(http.Urls);
        Assert.Contains("did not accept", Assert.Single(agent.Snapshot(Now), p => p.Id == "cline").Error, StringComparison.Ordinal);
        Assert.DoesNotContain(log.Lines, line => line.Contains(Token, StringComparison.Ordinal));
    }

    [Fact]
    public void ClineIsNotInTheDefaultProviderList()
    {
        var path = Path.Combine(_root, "config.json");
        File.WriteAllText(path, "{\"codexBar\":{\"providers\":[\"claude\",\"codex\"]}}");
        Assert.DoesNotContain("cline", new ConfigStore(path).Get().CodexBar.Providers);

        var fresh = Path.Combine(_root, "fresh.json");
        File.WriteAllText(fresh, "{}");
        Assert.DoesNotContain("cline", new ConfigStore(fresh).Get().CodexBar.Providers);
    }

    private static HttpResponseMessage Json(string body)
    {
        var res = new HttpResponseMessage(HttpStatusCode.OK);
        res.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return res;
    }

    private sealed class Script : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];
        public List<string> Tokens { get; } = [];
        public Func<HttpRequestMessage, HttpResponseMessage> Reply { get; set; } = static _ => new HttpResponseMessage(HttpStatusCode.NotFound);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri!.AbsoluteUri);
            Tokens.Add(request.Headers.Authorization?.Parameter ?? "");
            return Task.FromResult(Reply(request));
        }
    }

    private sealed class ListLog : ILogger<QuotaMonitor>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception));
    }
}
