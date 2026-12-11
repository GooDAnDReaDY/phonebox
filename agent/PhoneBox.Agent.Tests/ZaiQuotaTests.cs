using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PhoneBox.Agent;
using Xunit;

/// <summary>Z.ai (GLM Coding Plan) usage from fixture JSON. These tests never read ZAI_API_KEY or call the network.</summary>
public sealed class ZaiQuotaTests : IDisposable
{
    private const string Key = "fixture-zai-key";
    private readonly string _root = Directory.CreateTempSubdirectory("phonebox-zai-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static readonly long Now = DateTimeOffset.Parse("2026-12-04T12:00:00Z", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUnixTimeMilliseconds();

    // The reply the usage endpoint gives: one entry per window, the plan level beside them.
    private const string Body = """
        {"data":{"limits":[{"unit":3,"number":5,"usage":42.5,"currentValue":42.5,"remaining":57.5,"percentage":42.5,"nextResetTime":1764859200000},
                          {"unit":6,"number":1,"usage":8.1,"currentValue":8.1,"remaining":91.9,"percentage":8.1,"nextResetTime":1767225600000}],
                   "level":"pro"}}
        """;

    private (QuotaMonitor Agent, Script Http, ListLog Log) Agent(string? key = Key)
    {
        var http = new Script();
        var log = new ListLog();
        return (new QuotaMonitor(log) { ZaiKeySource = () => key, HttpHandler = http }, http, log);
    }

    [Fact]
    public void TheWindowsGiveTheShareAlreadyUsed()
    {
        var reading = ZaiQuota.Parse(Body);
        Assert.NotNull(reading);
        Assert.Equal("pro", reading.Value.Plan);
        Assert.Collection(reading.Value.Limits,
            five =>
            {
                Assert.Equal("5-hour", five.Label);
                Assert.Equal(42.5, five.Percent, 6);
                Assert.Equal(1764859200000L, five.ResetsAt);
                Assert.Equal(5 * 3600L, five.WindowSec);
            },
            weekly =>
            {
                Assert.Equal("Weekly", weekly.Label);
                Assert.Equal(8.1, weekly.Percent, 6);
                Assert.Equal(1767225600000L, weekly.ResetsAt);
                Assert.Equal(7 * 86400L, weekly.WindowSec);
            });
        Assert.Null(reading.Value.Extra);
    }

    [Fact]
    public void BadBodiesAreNotReadings()
    {
        Assert.Null(ZaiQuota.Parse("not json"));
        Assert.Null(ZaiQuota.Parse("[]"));
        Assert.Null(ZaiQuota.Parse("{}"));
        Assert.Null(ZaiQuota.Parse("""{"data":{}}"""));
        Assert.Null(ZaiQuota.Parse("""{"data":{"limits":[]}}"""));
        // a window without a percentage is "no data", not zero
        Assert.Null(ZaiQuota.Parse("""{"data":{"limits":[{"unit":3,"number":5}]}}"""));
    }

    [Fact]
    public void PercentsAreClampedAndAnUnknownWindowIsLeftOut()
    {
        var over = ZaiQuota.Parse("""{"data":{"limits":[{"unit":3,"number":5,"percentage":140}],"level":"lite"}}""");
        Assert.Equal(100, Assert.Single(over!.Value.Limits).Percent);
        Assert.Equal("lite", over.Value.Plan);

        var other = ZaiQuota.Parse("""{"data":{"limits":[{"unit":9,"number":1,"percentage":50}]}}""");
        Assert.Null(other);
    }

    [Fact]
    public void AWindowWithoutAResetHasNoResetTime()
    {
        var reading = ZaiQuota.Parse("""{"data":{"limits":[{"unit":3,"number":5,"percentage":10}]}}""");
        var limit = Assert.Single(reading!.Value.Limits);
        Assert.Null(limit.ResetsAt);
        Assert.Equal(5 * 3600L, limit.WindowSec);
        Assert.Null(reading.Value.Plan);
    }

    [Fact]
    public async Task AKeyPublishesTheUsageAndNeverTheKey()
    {
        var (agent, http, log) = Agent();
        http.Reply = _ => Json(Body);
        await agent.ZaiTickAsync(Now, default);

        var zai = Assert.Single(agent.Snapshot(Now), p => p.Id == "zai");
        Assert.Equal("Z.ai", zai.Name);
        Assert.Equal("pro", zai.Plan);
        Assert.Null(zai.Error);
        Assert.Equal(2, zai.Limits.Count);
        Assert.Equal(["https://api.z.ai/api/monitor/usage/quota/limit"], http.Urls);
        Assert.Equal([Key], http.Tokens);
        var published = JsonSerializer.Serialize(agent.Snapshot(Now), ConfigStore.WriteOpts);
        Assert.DoesNotContain(Key, published, StringComparison.Ordinal);
        Assert.DoesNotContain(log.Lines, line => line.Contains(Key, StringComparison.Ordinal));

        // Healthy: nothing more is asked for three minutes, as for the other providers.
        Assert.Equal(QuotaMonitor.GrokHealthyMs, QuotaMonitor.ZaiHealthyMs);
        await agent.ZaiTickAsync(Now + QuotaMonitor.ZaiHealthyMs - 1, default);
        Assert.Single(http.Urls);
        await agent.ZaiTickAsync(Now + QuotaMonitor.ZaiHealthyMs, default);
        Assert.Equal(2, http.Urls.Count);
    }

    [Fact]
    public async Task NoKeySaysHowToSetOneAndSendsNothing()
    {
        var (agent, http, _) = Agent(key: null);
        http.Reply = _ => throw new InvalidOperationException("a request went out without a key");
        await agent.ZaiTickAsync(Now, default);
        Assert.Empty(http.Urls);
        Assert.Equal(QuotaMonitor.ZaiNoKeyMessage, Assert.Single(agent.Snapshot(Now), p => p.Id == "zai").Error);
    }

    [Fact]
    public async Task ARefusedKeyIsNotLoggedAndNotSentAgainForHalfAnHour()
    {
        var (agent, http, log) = Agent();
        http.Reply = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);
        await agent.ZaiTickAsync(Now, default);
        await agent.ZaiTickAsync(Now + 60_000, default);
        await agent.ZaiTickAsync(Now + 29 * 60_000, default);
        Assert.Single(http.Urls);
        Assert.Contains("did not accept", Assert.Single(agent.Snapshot(Now), p => p.Id == "zai").Error, StringComparison.Ordinal);
        Assert.DoesNotContain(log.Lines, line => line.Contains(Key, StringComparison.Ordinal));

        await agent.ZaiTickAsync(Now + 31 * 60_000, default);
        Assert.Equal(2, http.Urls.Count);
    }

    [Fact]
    public async Task AFailureKeepsTheLastLimits()
    {
        var (agent, http, _) = Agent();
        http.Reply = _ => Json(Body);
        await agent.ZaiTickAsync(Now, default);
        http.Reply = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        await agent.ZaiTickAsync(Now + QuotaMonitor.ZaiHealthyMs, default);

        var zai = Assert.Single(agent.Snapshot(Now), p => p.Id == "zai");
        Assert.Equal(2, zai.Limits.Count);
        Assert.Contains("Could not fetch quota", zai.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnrecognizedReplySaysSo()
    {
        var (agent, http, _) = Agent();
        http.Reply = _ => Json("""{"something":"else"}""");
        await agent.ZaiTickAsync(Now, default);
        Assert.Contains("doesn't recognize", Assert.Single(agent.Snapshot(Now), p => p.Id == "zai").Error, StringComparison.Ordinal);
    }

    [Fact]
    public void ZaiIsKnownButOffByDefault()
    {
        var path = Path.Combine(_root, "config.json");
        File.WriteAllText(path, """{"codexBar":{"providers":["claude","zai","unknown"]}}""");
        Assert.Equal(["claude", "zai"], new ConfigStore(path).Get().CodexBar.Providers);

        var fresh = Path.Combine(_root, "fresh.json");
        File.WriteAllText(fresh, "{}");
        var config = new ConfigStore(fresh).Get();
        Assert.DoesNotContain("zai", config.CodexBar.Providers);
        Assert.False(config.ShowZaiQuota());
    }

    [Fact]
    public async Task AFreshConfigNeverAsksZai()
    {
        var path = Path.Combine(_root, "fresh.json");
        File.WriteAllText(path, "{}");
        var http = new Script { Reply = _ => throw new InvalidOperationException("Z.ai was asked with the default settings") };
        var keyRead = false;
        var agent = new QuotaMonitor(new ConfigStore(path), new ListLog())
        {
            ZaiKeySource = () => { keyRead = true; return Key; },
            HttpHandler = http,
        };
        await agent.ZaiTickAsync(Now, default);
        Assert.Empty(http.Urls);
        Assert.False(keyRead);
        Assert.DoesNotContain(agent.Snapshot(Now), p => p.Id == "zai");
    }

    [Fact]
    public void TheKeySavedInSettingsWinsOverTheEnvironment()
    {
        Assert.Equal("saved", ZaiQuota.PickKey(" saved ", () => "from-env"));
        Assert.Equal("from-env", ZaiQuota.PickKey(null, () => "from-env"));
        Assert.Equal("from-env", ZaiQuota.PickKey("  ", () => "from-env"));
        Assert.Null(ZaiQuota.PickKey(null, () => null));
    }

    [Fact]
    public void TheSavedKeyIsWriteOnlyAndNeverReachesThePhone()
    {
        var cfg = new AgentConfig { Zai = new() { ApiKey = Key } };
        var shown = JsonSerializer.SerializeToNode(cfg, ConfigStore.WriteOpts)!.AsObject();
        ZaiConfig.Redact(shown);
        Assert.DoesNotContain(Key, shown.ToJsonString(), StringComparison.Ordinal);
        Assert.True(shown["zai"]!["apiKeySet"]!.GetValue<bool>());

        foreach (var settingsPage in new[] { true, false })
        {
            var settings = JsonSerializer.SerializeToNode(cfg, ConfigStore.WriteOpts)!.AsObject();
            if (!settingsPage) SettingsSecrets.Redact(settings);
            ZaiConfig.Redact(settings);
            Assert.DoesNotContain(Key, settings.ToJsonString(ConfigStore.WriteOpts), StringComparison.Ordinal);
        }

        var none = JsonSerializer.SerializeToNode(new AgentConfig(), ConfigStore.WriteOpts)!.AsObject();
        ZaiConfig.Redact(none);
        Assert.False(none["zai"]!["apiKeySet"]!.GetValue<bool>());

        Assert.DoesNotContain(Key, JsonSerializer.Serialize(cfg.ToPublic(), ConfigStore.WriteOpts), StringComparison.Ordinal);
    }

    [Fact]
    public void ASaveWithoutTheKeyKeepsItAndAnEmptyOneClearsIt()
    {
        var path = Path.Combine(_root, "config.json");
        File.WriteAllText(path, "{\"zai\":{\"apiKey\":\"" + Key + "\"}}");
        var store = new ConfigStore(path);
        Assert.Equal(Key, store.Get().Zai.ApiKey);

        var page = JsonSerializer.Serialize(new { zai = new { apiKeySet = true } }); // what the page sends back
        var proposed = JsonSerializer.Deserialize<AgentConfig>(page, ConfigStore.ReadOpts);
        Assert.True(ConfigStore.KeepWriteOnly(proposed, store.Get()));
        Assert.Null(store.Save(JsonSerializer.Serialize(proposed, ConfigStore.WriteOpts)));
        Assert.Equal(Key, store.Get().Zai.ApiKey);

        var cleared = JsonSerializer.Serialize(new { zai = new { apiKey = "" } });
        Assert.False(ZaiConfig.KeepApiKey(JsonSerializer.Deserialize<AgentConfig>(cleared, ConfigStore.ReadOpts), store.Get().Zai));
        Assert.Null(store.Save(cleared));
        Assert.Null(store.Get().Zai.ApiKey);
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