using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PhoneBox.Agent;
using Xunit;

/// <summary>MiniMax Token Plan usage from fixture JSON. These tests never read MINIMAX_API_KEY or call the network.</summary>
public sealed class MiniMaxQuotaTests : IDisposable
{
    private const string Key = "fixture-minimax-key";
    private readonly string _root = Directory.CreateTempSubdirectory("phonebox-minimax-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static readonly long Now = DateTimeOffset.Parse("2026-12-04T12:00:00Z", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUnixTimeMilliseconds();

    // The reply of the usage endpoint: one entry per model with what is left of each window.
    private const string Body = """
        {"base_resp":{"status_code":0,"status_msg":"success"},
         "model_remains":[{"model_name":"M2.1","current_interval_quota":200,"current_interval_remaining_percent":82.5,
                            "current_interval_remaining_count":165,"current_interval_total_count":200,"end_time":1764859200000,
                            "current_weekly_quota":1000,"current_weekly_remaining_percent":91,"current_weekly_remaining_count":910,
                            "current_weekly_total_count":1000,"weekly_end_time":1767225600000,"current_subscribe_title":"Max"}]}
        """;

    private (QuotaMonitor Agent, Script Http, ListLog Log) Agent(string? key = Key)
    {
        var http = new Script();
        var log = new ListLog();
        return (new QuotaMonitor(log) { MiniMaxKeySource = () => key is null ? null : new MiniMaxQuota.KeyInfo(key, false), HttpHandler = http }, http, log);
    }

    [Fact]
    public void TheWindowsGiveTheShareAlreadyUsed()
    {
        var reply = MiniMaxQuota.Parse(Body);
        var reading = reply.Reading;
        Assert.NotNull(reading);
        Assert.Null(reply.Error);
        Assert.Equal("Max", reading!.Value.Plan);
        Assert.Equal("M2.1", reading.Value.Extra);
        Assert.Collection(reading.Value.Limits,
            five =>
            {
                Assert.Equal("5-hour", five.Label);
                Assert.Equal(17.5, five.Percent, 6);
                Assert.Equal(1764859200000L, five.ResetsAt);
                Assert.Equal(5 * 3600L, five.WindowSec);
            },
            weekly =>
            {
                Assert.Equal("Weekly", weekly.Label);
                Assert.Equal(9, weekly.Percent, 6);
                Assert.Equal(1767225600000L, weekly.ResetsAt);
                Assert.Equal(7 * 86400L, weekly.WindowSec);
            });
    }

    [Fact]
    public void CountsAreUsedWhenThereIsNoPercentage()
    {
        var reply = MiniMaxQuota.Parse("""
            {"base_resp":{"status_code":0},"model_remains":[{"model_name":"M2.1","current_interval_quota":200,
             "current_interval_remaining_count":50,"current_interval_total_count":200,"current_weekly_quota":100,
             "current_weekly_remaining_count":100,"current_weekly_total_count":100}]}
            """);
        var reading = reply.Reading;
        Assert.NotNull(reading);
        Assert.Collection(reading!.Value.Limits,
            five => Assert.Equal(75, five.Percent, 6),
            weekly => Assert.Equal(0, weekly.Percent, 6));
        Assert.Null(reading.Value.Plan);
    }

    [Fact]
    public void AWindowWithoutAQuotaIsLeftOut()
    {
        var reply = MiniMaxQuota.Parse("""
            {"base_resp":{"status_code":0},"model_remains":[{"model_name":"M2.1","current_interval_quota":0,
             "current_interval_remaining_percent":50,"current_weekly_quota":100,"current_weekly_remaining_percent":80}]}
            """);
        var reading = reply.Reading;
        Assert.NotNull(reading);
        var weekly = Assert.Single(reading!.Value.Limits);
        Assert.Equal("Weekly", weekly.Label);
        Assert.Equal(20, weekly.Percent, 6);
    }

    [Fact]
    public void TheTightestModelIsTheOneShown()
    {
        var reply = MiniMaxQuota.Parse("""
            {"base_resp":{"status_code":0},"model_remains":[
             {"model_name":"M2.1","current_interval_quota":200,"current_interval_remaining_percent":80},
             {"model_name":"M2.5","current_interval_quota":200,"current_interval_remaining_percent":20}]}
            """);
        var reading = reply.Reading;
        Assert.NotNull(reading);
        var limit = Assert.Single(reading!.Value.Limits);
        Assert.Equal(80, limit.Percent, 6); // M2.5 has the least left
        Assert.Equal("M2.5", reading.Value.Extra);
    }

    [Fact]
    public void AnAnswerWithAnErrorIsNotAReading()
    {
        var reply = MiniMaxQuota.Parse("""{"base_resp":{"status_code":1004,"status_msg":"invalid api key"}}""");
        Assert.Null(reply.Reading);
        Assert.Contains("invalid api key", reply.Error!, StringComparison.Ordinal);
    }

    [Fact]
    public void BadBodiesAreNotReadings()
    {
        Assert.Null(MiniMaxQuota.Parse("not json").Reading);
        Assert.Null(MiniMaxQuota.Parse("[]").Reading);
        Assert.Null(MiniMaxQuota.Parse("{}").Reading);
        Assert.Null(MiniMaxQuota.Parse("""{"model_remains":[]}""").Reading);
        Assert.Null(MiniMaxQuota.Parse("""{"model_remains":[{"model_name":"M2.1"}]}""").Reading);
    }

    [Fact]
    public void PercentsAreClamped()
    {
        var reply = MiniMaxQuota.Parse("""
            {"base_resp":{"status_code":0},"model_remains":[{"model_name":"M2.1","current_interval_quota":200,
             "current_interval_remaining_percent":-20}]}
            """);
        Assert.Equal(100, Assert.Single(reply.Reading!.Value.Limits).Percent);
    }

    [Fact]
    public void TheKeyAndItsSiteArePicked()
    {
        Assert.Equal("saved", MiniMaxQuota.PickKey(" saved ", () => "from-env", () => "from-cn")!.Value.Key);
        Assert.False(MiniMaxQuota.PickKey(" saved ", () => "from-env", () => "from-cn")!.Value.China);
        var intl = MiniMaxQuota.PickKey(null, () => "from-env", () => "from-cn")!.Value;
        Assert.Equal("from-env", intl.Key);
        Assert.False(intl.China);
        var cn = MiniMaxQuota.PickKey(null, () => null, () => "from-cn")!.Value;
        Assert.Equal("from-cn", cn.Key);
        Assert.True(cn.China);
        Assert.Null(MiniMaxQuota.PickKey(null, () => null, () => null));
        Assert.Equal("https://www.minimax.io", MiniMaxQuota.Hosts(false)[0]);
        Assert.Equal("https://api.minimaxi.com", MiniMaxQuota.Hosts(true)[0]);
    }

    [Fact]
    public async Task AKeyPublishesTheUsageAndNeverTheKey()
    {
        var (agent, http, log) = Agent();
        http.Reply = _ => Json(Body);
        await agent.MiniMaxTickAsync(Now, default);

        var minimax = Assert.Single(agent.Snapshot(Now), p => p.Id == "minimax");
        Assert.Equal("MiniMax", minimax.Name);
        Assert.Equal("Max", minimax.Plan);
        Assert.Null(minimax.Error);
        Assert.Equal(2, minimax.Limits.Count);
        Assert.Equal(["https://www.minimax.io/v1/token_plan/remains"], http.Urls);
        Assert.Equal([Key], http.Tokens);
        var published = JsonSerializer.Serialize(agent.Snapshot(Now), ConfigStore.WriteOpts);
        Assert.DoesNotContain(Key, published, StringComparison.Ordinal);
        Assert.DoesNotContain(log.Lines, line => line.Contains(Key, StringComparison.Ordinal));

        Assert.Equal(QuotaMonitor.GrokHealthyMs, QuotaMonitor.MiniMaxHealthyMs);
        await agent.MiniMaxTickAsync(Now + QuotaMonitor.MiniMaxHealthyMs - 1, default);
        Assert.Single(http.Urls);
        await agent.MiniMaxTickAsync(Now + QuotaMonitor.MiniMaxHealthyMs, default);
        Assert.Equal(2, http.Urls.Count);
    }

    [Fact]
    public async Task AChinaKeyGoesToTheChinaSite()
    {
        var (agent, http, _) = Agent();
        var china = new QuotaMonitor(new ListLog())
        {
            MiniMaxKeySource = () => new MiniMaxQuota.KeyInfo(Key, true),
            HttpHandler = http,
        };
        http.Reply = _ => Json(Body);
        await china.MiniMaxTickAsync(Now, default);
        Assert.Equal(["https://api.minimaxi.com/v1/token_plan/remains"], http.Urls);
        await agent.MiniMaxTickAsync(Now, default);
        Assert.Equal(2, http.Urls.Count);
    }

    [Fact]
    public async Task TheNextHostIsTriedWhenTheFirstDoesNotAnswer()
    {
        var (agent, http, _) = Agent();
        http.Reply = request => request.RequestUri!.Host == "www.minimax.io"
            ? throw new HttpRequestException(HttpRequestError.ConnectionError, "no route")
            : Json(Body);
        await agent.MiniMaxTickAsync(Now, default);
        Assert.Equal(2, http.Urls.Count);
        Assert.Equal("https://api.minimax.io/v1/token_plan/remains", http.Urls[1]);
        Assert.Equal(2, Assert.Single(agent.Snapshot(Now), p => p.Id == "minimax").Limits.Count);
    }

    [Fact]
    public async Task OfflineChecksRetryQuicklyThenBackOff()
    {
        var (agent, http, _) = Agent();
        http.Reply = _ => throw new HttpRequestException(HttpRequestError.ConnectionError, "no route");
        var t = Now;
        // Each pass asks both hosts of the site.
        for (var i = 0; i <= QuotaMonitor.MiniMaxOfflineRetries; i++)
        {
            await agent.MiniMaxTickAsync(t, default);
            Assert.Equal((i + 1) * 2, http.Urls.Count);
            t += 30_000;
        }
        // The retries are used up: the next check backs off for a minute instead of 30 seconds.
        await agent.MiniMaxTickAsync(t, default);
        Assert.Equal(QuotaMonitor.MiniMaxOfflineRetries * 2 + 2, http.Urls.Count);
        await agent.MiniMaxTickAsync(t + 30_000, default);
        Assert.Equal(QuotaMonitor.MiniMaxOfflineRetries * 2 + 4, http.Urls.Count);
        Assert.Contains("Could not reach MiniMax", Assert.Single(agent.Snapshot(Now), p => p.Id == "minimax").Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSecondHostIsNotTriedWhenMiniMaxIsTurnedOff()
    {
        var configPath = Path.Combine(_root, "config.json");
        await File.WriteAllTextAsync(configPath, Config("minimax"));
        var store = new ConfigStore(configPath);
        var http = new Script();
        var agent = new QuotaMonitor(store, new ListLog())
        {
            MiniMaxKeySource = () => new MiniMaxQuota.KeyInfo(Key, false),
            HttpHandler = http,
        };
        http.Reply = _ =>
        {
            // MiniMax is turned off while the first host is being asked.
            store.Save(Config(null));
            throw new HttpRequestException(HttpRequestError.ConnectionError, "no route");
        };

        await agent.MiniMaxTickAsync(Now, default);

        Assert.Single(http.Urls); // the second host is not asked
        Assert.DoesNotContain(agent.Snapshot(Now), p => p.Id == "minimax");
    }

    // A page with a quota ring on MiniMax, or one on another provider when the provider is null.
    private static string Config(string? provider)
    {
        var options = provider is null ? "{}" : "{ \"provider\": \"" + provider + "\" }";
        return "{ \"pages\": [ { \"id\": \"p\", \"title\": \"P\", \"enabled\": true, \"widgets\": [ { \"id\": \"w\", \"type\": \"quotaring\","
            + " \"x\": 0, \"y\": 0, \"w\": 3, \"h\": 3, \"options\": " + options + " } ] } ] }";
    }

    [Fact]
    public async Task NoKeySaysHowToSetOneAndSendsNothing()
    {
        var (agent, http, _) = Agent(key: null);
        http.Reply = _ => throw new InvalidOperationException("a request went out without a key");
        await agent.MiniMaxTickAsync(Now, default);
        Assert.Empty(http.Urls);
        Assert.Equal(QuotaMonitor.MiniMaxNoKeyMessage, Assert.Single(agent.Snapshot(Now), p => p.Id == "minimax").Error);
    }

    [Fact]
    public async Task ARefusedKeyIsNotLoggedAndNotSentAgainForHalfAnHour()
    {
        var (agent, http, log) = Agent();
        http.Reply = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);
        await agent.MiniMaxTickAsync(Now, default);
        await agent.MiniMaxTickAsync(Now + 29 * 60_000, default);
        Assert.Single(http.Urls);
        Assert.Contains("did not accept", Assert.Single(agent.Snapshot(Now), p => p.Id == "minimax").Error, StringComparison.Ordinal);
        Assert.DoesNotContain(log.Lines, line => line.Contains(Key, StringComparison.Ordinal));

        await agent.MiniMaxTickAsync(Now + 31 * 60_000, default);
        Assert.Equal(2, http.Urls.Count);
    }

    [Fact]
    public async Task AFailureKeepsTheLastLimits()
    {
        var (agent, http, _) = Agent();
        http.Reply = _ => Json(Body);
        await agent.MiniMaxTickAsync(Now, default);
        http.Reply = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        await agent.MiniMaxTickAsync(Now + QuotaMonitor.MiniMaxHealthyMs, default);

        var minimax = Assert.Single(agent.Snapshot(Now), p => p.Id == "minimax");
        Assert.Equal(2, minimax.Limits.Count);
        Assert.NotNull(minimax.Error);
    }

    [Fact]
    public void MiniMaxIsKnownButOffByDefault()
    {
        var path = Path.Combine(_root, "config.json");
        File.WriteAllText(path, """{"codexBar":{"providers":["claude","minimax","unknown"]}}""");
        Assert.Equal(["claude", "minimax"], new ConfigStore(path).Get().CodexBar.Providers);

        var fresh = Path.Combine(_root, "fresh.json");
        File.WriteAllText(fresh, "{}");
        var config = new ConfigStore(fresh).Get();
        Assert.DoesNotContain("minimax", config.CodexBar.Providers);
        Assert.False(config.ShowMiniMaxQuota());
    }

    [Fact]
    public async Task AFreshConfigNeverAsksMiniMax()
    {
        var path = Path.Combine(_root, "fresh.json");
        File.WriteAllText(path, "{}");
        var http = new Script { Reply = _ => throw new InvalidOperationException("MiniMax was asked with the default settings") };
        var keyRead = false;
        var agent = new QuotaMonitor(new ConfigStore(path), new ListLog())
        {
            MiniMaxKeySource = () => { keyRead = true; return new MiniMaxQuota.KeyInfo(Key, false); },
            HttpHandler = http,
        };
        await agent.MiniMaxTickAsync(Now, default);
        Assert.Empty(http.Urls);
        Assert.False(keyRead);
        Assert.DoesNotContain(agent.Snapshot(Now), p => p.Id == "minimax");
    }

    [Fact]
    public void TheSavedKeyIsWriteOnlyAndNeverReachesThePhone()
    {
        var cfg = new AgentConfig { MiniMax = new() { ApiKey = Key } };
        var shown = JsonSerializer.SerializeToNode(cfg, ConfigStore.WriteOpts)!.AsObject();
        MiniMaxConfig.Redact(shown);
        Assert.DoesNotContain(Key, shown.ToJsonString(), StringComparison.Ordinal);
        Assert.True(shown["minimax"]!["apiKeySet"]!.GetValue<bool>());

        var none = JsonSerializer.SerializeToNode(new AgentConfig(), ConfigStore.WriteOpts)!.AsObject();
        MiniMaxConfig.Redact(none);
        Assert.False(none["minimax"]!["apiKeySet"]!.GetValue<bool>());

        Assert.DoesNotContain(Key, JsonSerializer.Serialize(cfg.ToPublic(), ConfigStore.WriteOpts), StringComparison.Ordinal);
    }

    [Fact]
    public void ASaveWithoutTheKeyKeepsItAndAnEmptyOneClearsIt()
    {
        var path = Path.Combine(_root, "config.json");
        File.WriteAllText(path, "{\"minimax\":{\"apiKey\":\"" + Key + "\"}}");
        var store = new ConfigStore(path);
        Assert.Equal(Key, store.Get().MiniMax.ApiKey);

        var page = JsonSerializer.Serialize(new { minimax = new { apiKeySet = true } }); // what the page sends back
        var proposed = JsonSerializer.Deserialize<AgentConfig>(page, ConfigStore.ReadOpts);
        Assert.True(ConfigStore.KeepWriteOnly(proposed, store.Get()));
        Assert.Null(store.Save(JsonSerializer.Serialize(proposed, ConfigStore.WriteOpts)));
        Assert.Equal(Key, store.Get().MiniMax.ApiKey);

        var cleared = JsonSerializer.Serialize(new { minimax = new { apiKey = "" } });
        Assert.False(MiniMaxConfig.KeepApiKey(JsonSerializer.Deserialize<AgentConfig>(cleared, ConfigStore.ReadOpts), store.Get().MiniMax));
        Assert.Null(store.Save(cleared));
        Assert.Null(store.Get().MiniMax.ApiKey);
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