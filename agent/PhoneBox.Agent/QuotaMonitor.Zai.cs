using System.Net;
using System.Net.Http.Headers;

namespace PhoneBox.Agent;

public sealed partial class QuotaMonitor
{
    /// <summary>
    /// Where the Z.ai API key comes from: the key saved in Settings, else ZAI_API_KEY. Tests give a key of their own
    /// instead of the settings and the environment.
    /// </summary>
    internal Func<string?> ZaiKeySource { get; init; } = () => ZaiQuota.PickKey(config?.Get().Zai.ApiKey, ZaiQuota.ReadKey);

    private volatile QuotaProvider? _zai;
    private long _zaiNextAt;
    private int _zaiFailures;
    private int _zaiOffline;
    private string? _zaiRefused;
    private long _zaiRefusedAt;

    /// <summary>Z.ai's interval. The usage endpoint is asked every 3 minutes at most.</summary>
    internal const long ZaiHealthyMs = 180_000;
    private const long ZaiKeyRecheckMs = 60_000;
    private const long ZaiRefusedRetryMs = 1_800_000;
    private const long ZaiOfflineRetryMs = 30_000;
    internal const int ZaiOfflineRetries = 3;
    private const long ZaiUnrecognizedMs = 900_000;
    private const long ZaiMaxWaitMs = 3_605_000;
    private const string ZaiName = "Z.ai";
    private const string ZaiPlan = "GLM Coding Plan";
    private const string ZaiRefusedMessage = "Z.ai did not accept the API key";
    internal const string ZaiNoKeyMessage = "Add a Z.ai API key in Settings › AI quotas & CodexBar, or set ZAI_API_KEY";

    private enum ZaiResult { Ok, Limited, Refused, Offline, Unrecognized, Failed }

    /// <summary>Z.ai is polled only while an enabled page shows Z.ai quotas. Unit tests without a config poll it.</summary>
    internal bool IsZaiEnabled() => config is null || config.Get().ShowZaiQuota();

    /// <summary>
    /// One pass of the usage loop for Z.ai. The key is sent to api.z.ai and nowhere else, and it is not written into
    /// the quota snapshot or the log.
    /// </summary>
    internal async Task ZaiTickAsync(long nowMs, CancellationToken ct)
    {
        var started = Environment.TickCount64;
        // Only while an enabled page shows Z.ai quotas: otherwise the key is not read and nothing is sent.
        if (!IsZaiEnabled())
        {
            _zai = null;
            return;
        }
        // A clock set back would otherwise hold the next check for as long as it moved.
        if (_zaiNextAt - nowMs > ZaiMaxWaitMs) _zaiNextAt = nowMs + ZaiMaxWaitMs;
        if (nowMs < _zaiNextAt) return;

        var key = ZaiKeySource();
        if (key is null)
        {
            _zai = KeepZai(ZaiNoKeyMessage);
            _zaiNextAt = nowMs + ZaiKeyRecheckMs;
            return;
        }

        var print = Fingerprint(key);
        if (print == _zaiRefused && nowMs - _zaiRefusedAt is >= 0 and < ZaiRefusedRetryMs)
        {
            _zai = KeepZai(ZaiRefusedMessage);
            _zaiNextAt = nowMs + ZaiKeyRecheckMs;
            return;
        }

        var (result, retryAfter) = await FetchZai(key, nowMs, ct);
        // Retry-After counts from the answer, not from when the request left.
        var answeredMs = nowMs + Math.Max(0, Environment.TickCount64 - started);
        long next;
        switch (result)
        {
            case ZaiResult.Ok:
                _zaiFailures = _zaiOffline = 0;
                next = nowMs + ZaiHealthyMs;
                break;
            case ZaiResult.Refused:
                _zaiRefused = print;
                _zaiRefusedAt = nowMs;
                next = nowMs + ZaiKeyRecheckMs;
                break;
            case ZaiResult.Offline when _zaiOffline <= ZaiOfflineRetries:
                next = nowMs + ZaiOfflineRetryMs;
                break;
            case ZaiResult.Unrecognized:
                next = nowMs + ZaiUnrecognizedMs;
                break;
            case ZaiResult.Limited:
                next = answeredMs + (long)Math.Clamp((retryAfter ?? TimeSpan.FromMinutes(5)).TotalMilliseconds, 0, 3_600_000);
                _zai = KeepZai($"Z.ai is limiting quota checks; trying again at {DateTimeOffset.FromUnixTimeMilliseconds(next).ToLocalTime():HH:mm}");
                break;
            default:
                if (result != ZaiResult.Offline) _zaiOffline = 0;
                next = nowMs + ZaiBackoffMs(++_zaiFailures);
                break;
        }
        _zaiNextAt = next;
    }

    private async Task<(ZaiResult Result, TimeSpan? RetryAfter)> FetchZai(string key, long nowMs, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, ZaiQuota.UsageUrl);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            req.Headers.Accept.ParseAdd("application/json");
            req.Headers.UserAgent.ParseAdd(ZaiQuota.UserAgent);
            using var res = await Http.SendAsync(req, ct);
            _zaiOffline = 0;
            if (res.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                return (ZaiResult.Limited, RetryAfter(res.Headers.RetryAfter) ?? TimeSpan.FromMinutes(5));
            if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                _zai = KeepZai(ZaiRefusedMessage);
                return (ZaiResult.Refused, null);
            }
            if (!res.IsSuccessStatusCode)
            {
                log.LogDebug("zai quota: HTTP {Status}", (int)res.StatusCode);
                _zai = KeepZai($"Could not fetch quota (HTTP {(int)res.StatusCode})");
                return (ZaiResult.Failed, null);
            }
            var body = await res.Content.ReadAsStringAsync(ct);
            if (ZaiQuota.Parse(body) is not { } reading)
            {
                log.LogDebug("zai quota: unrecognized reply ({Length} bytes)", body.Length);
                _zai = KeepZai("Z.ai sent a quota reply this version doesn't recognize");
                return (ZaiResult.Unrecognized, null);
            }
            _zai = new QuotaProvider("zai", ZaiName, reading.Plan ?? ZaiPlan, reading.Limits, reading.Extra, nowMs, null);
            return (ZaiResult.Ok, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (HttpRequestException ex) when (ex.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError)
        {
            log.LogDebug("zai quota: {Msg}", ex.Message);
            if (++_zaiOffline > ZaiOfflineRetries || _zai is not { UpdatedAt: not null })
                _zai = KeepZai("Could not reach Z.ai: " + ex.Message);
            return (ZaiResult.Offline, null);
        }
        catch (Exception ex)
        {
            log.LogDebug("zai quota: {Msg}", ex.Message);
            _zai = KeepZai("Could not fetch quota: " + ex.Message);
            return (ZaiResult.Failed, null);
        }
    }

    private static long ZaiBackoffMs(int failures) =>
        (long)TimeSpan.FromMinutes(Math.Min(15, Math.Pow(2, Math.Clamp(failures, 1, 10) - 1))).TotalMilliseconds;

    /// <summary>
    /// The last good reading stays on the card with the error beside it; with none, a card with only the error.
    /// </summary>
    private QuotaProvider KeepZai(string error) =>
        _zai is { UpdatedAt: not null } prev ? prev with { Error = error }
            : new QuotaProvider("zai", ZaiName, ZaiPlan, [], null, null, error);
}
