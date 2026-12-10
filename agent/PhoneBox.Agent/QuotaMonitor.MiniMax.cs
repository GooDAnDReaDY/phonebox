using System.Net;
using System.Net.Http.Headers;

namespace PhoneBox.Agent;

public sealed partial class QuotaMonitor
{
    /// <summary>
    /// Where the MiniMax key comes from: the key saved in Settings, else MINIMAX_API_KEY (the international site)
    /// or MINIMAX_CN_API_KEY (the China site). Tests give a key of their own instead of the settings and the
    /// environment.
    /// </summary>
    internal Func<MiniMaxQuota.KeyInfo?> MiniMaxKeySource { get; init; } = () =>
        MiniMaxQuota.PickKey(config?.Get().MiniMax.ApiKey, MiniMaxQuota.ReadInternationalKey, MiniMaxQuota.ReadChinaKey);

    private volatile QuotaProvider? _minimax;
    private long _minimaxNextAt;
    private int _minimaxFailures;
    private int _minimaxOffline;
    private string? _minimaxRefused;
    private long _minimaxRefusedAt;

    /// <summary>MiniMax's interval. The usage endpoint is asked every 3 minutes at most.</summary>
    internal const long MiniMaxHealthyMs = 180_000;
    private const long MiniMaxKeyRecheckMs = 60_000;
    private const long MiniMaxRefusedRetryMs = 1_800_000;
    private const long MiniMaxOfflineRetryMs = 30_000;
    internal const int MiniMaxOfflineRetries = 3;
    private const long MiniMaxUnrecognizedMs = 900_000;
    private const long MiniMaxMaxWaitMs = 3_605_000;
    private const string MiniMaxName = "MiniMax";
    private const string MiniMaxPlan = "Token Plan";
    private const string MiniMaxRefusedMessage = "MiniMax did not accept the API key";
    internal const string MiniMaxNoKeyMessage =
        "Add a MiniMax Token Plan key in Settings › AI quotas & CodexBar, or set MINIMAX_API_KEY (MINIMAX_CN_API_KEY for the China site)";

    private enum MiniMaxResult { Ok, Limited, Refused, Offline, Unrecognized, Failed, Disabled }

    /// <summary>MiniMax is polled only while an enabled page shows MiniMax quotas. Unit tests without a config poll it.</summary>
    internal bool IsMiniMaxEnabled() => config is null || config.Get().ShowMiniMaxQuota();

    /// <summary>
    /// One pass of the usage loop for MiniMax. The key is sent to the MiniMax host of the key's own site and
    /// nowhere else, and it is not written into the quota snapshot or the log.
    /// </summary>
    internal async Task MiniMaxTickAsync(long nowMs, CancellationToken ct)
    {
        var started = Environment.TickCount64;
        // Only while an enabled page shows MiniMax quotas: otherwise the key is not read and nothing is sent.
        if (!IsMiniMaxEnabled())
        {
            _minimax = null;
            return;
        }
        // A clock set back would otherwise hold the next check for as long as it moved.
        if (_minimaxNextAt - nowMs > MiniMaxMaxWaitMs) _minimaxNextAt = nowMs + MiniMaxMaxWaitMs;
        if (nowMs < _minimaxNextAt) return;

        var key = MiniMaxKeySource();
        if (key is null)
        {
            _minimax = KeepMiniMax(MiniMaxNoKeyMessage);
            _minimaxNextAt = nowMs + MiniMaxKeyRecheckMs;
            return;
        }

        var print = Fingerprint(key.Value.Key);
        if (print == _minimaxRefused && nowMs - _minimaxRefusedAt is >= 0 and < MiniMaxRefusedRetryMs)
        {
            _minimax = KeepMiniMax(MiniMaxRefusedMessage);
            _minimaxNextAt = nowMs + MiniMaxKeyRecheckMs;
            return;
        }

        var (result, retryAfter, message) = await FetchMiniMax(key.Value, nowMs, ct);
        // Retry-After counts from the answer, not from when the request left.
        var answeredMs = nowMs + Math.Max(0, Environment.TickCount64 - started);
        long next;
        switch (result)
        {
            case MiniMaxResult.Ok:
                _minimaxFailures = _minimaxOffline = 0;
                next = nowMs + MiniMaxHealthyMs;
                break;
            case MiniMaxResult.Refused:
                _minimaxRefused = print;
                _minimaxRefusedAt = nowMs;
                next = nowMs + MiniMaxKeyRecheckMs;
                break;
            case MiniMaxResult.Offline when _minimaxOffline <= MiniMaxOfflineRetries:
                _minimax = KeepMiniMax(message ?? "Could not reach MiniMax");
                next = nowMs + MiniMaxOfflineRetryMs;
                break;
            case MiniMaxResult.Unrecognized:
                _minimax = KeepMiniMax(message ?? "MiniMax sent a quota reply this version doesn't recognize");
                next = nowMs + MiniMaxUnrecognizedMs;
                break;
            case MiniMaxResult.Limited:
                next = answeredMs + (long)Math.Clamp((retryAfter ?? TimeSpan.FromMinutes(5)).TotalMilliseconds, 0, 3_600_000);
                _minimax = KeepMiniMax($"MiniMax is limiting quota checks; trying again at {DateTimeOffset.FromUnixTimeMilliseconds(next).ToLocalTime():HH:mm}");
                break;
            case MiniMaxResult.Disabled:
                // Turned off while the pass was running: nothing is left on the card and nothing is asked again.
                _minimax = null;
                return;
            default:
                if (result != MiniMaxResult.Offline) _minimaxOffline = 0;
                _minimax = KeepMiniMax(message ?? "Could not fetch the quota");
                next = nowMs + MiniMaxBackoffMs(++_minimaxFailures);
                break;
        }
        _minimaxNextAt = next;
    }

    /// <summary>
    /// The usage endpoint of the key's own site. The hosts of a site are tried in turn: the first one that
    /// answers wins, and a refused key is not tried again on the next host.
    /// </summary>
    private async Task<(MiniMaxResult Result, TimeSpan? RetryAfter, string? Message)> FetchMiniMax(
        MiniMaxQuota.KeyInfo key, long nowMs, CancellationToken ct)
    {
        string? last = null;
        var offline = true;
        foreach (var host in MiniMaxQuota.Hosts(key.China))
        {
            // The provider may have been turned off while the first host was being asked: then the next host is not asked.
            if (!IsMiniMaxEnabled()) return (MiniMaxResult.Disabled, null, null);
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, host + MiniMaxQuota.UsagePath);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Key);
                req.Headers.Accept.ParseAdd("application/json");
                using var res = await Http.SendAsync(req, ct);
                _minimaxOffline = 0;
                if (res.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                    return (MiniMaxResult.Limited, RetryAfter(res.Headers.RetryAfter) ?? TimeSpan.FromMinutes(5), null);
                if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    _minimax = KeepMiniMax(MiniMaxRefusedMessage);
                    return (MiniMaxResult.Refused, null, null);
                }
                if (!res.IsSuccessStatusCode)
                {
                    log.LogDebug("minimax quota: HTTP {Status}", (int)res.StatusCode);
                    offline = false;
                    last = $"Could not fetch quota (HTTP {(int)res.StatusCode})";
                    continue;
                }
                var body = await res.Content.ReadAsStringAsync(ct);
                var reply = MiniMaxQuota.Parse(body);
                if (reply.Reading is not { } reading)
                {
                    log.LogDebug("minimax quota: {Msg}", reply.Error ?? "unrecognized reply");
                    return (MiniMaxResult.Unrecognized, null, reply.Error);
                }
                _minimax = new QuotaProvider("minimax", MiniMaxName, reading.Plan ?? MiniMaxPlan, reading.Limits, reading.Extra, nowMs, null);
                return (MiniMaxResult.Ok, null, null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (HttpRequestException ex) when (ex.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError)
            {
                log.LogDebug("minimax quota: {Msg}", ex.Message);
                last = "Could not reach MiniMax: " + ex.Message;
                continue;
            }
            catch (Exception ex)
            {
                log.LogDebug("minimax quota: {Msg}", ex.Message);
                offline = false;
                last = "Could not fetch quota: " + ex.Message;
                continue;
            }
        }
        if (offline && last is not null)
        {
            // No host of the site answered: the counter grows with every such pass, so a network that stays down is not
            // asked every 30 seconds for ever; the back-off of 1, 2, 4, 8 and 15 minutes takes over.
            ++_minimaxOffline;
            return (MiniMaxResult.Offline, null, last);
        }
        return (MiniMaxResult.Failed, null, last);
    }

    private static long MiniMaxBackoffMs(int failures) =>
        (long)TimeSpan.FromMinutes(Math.Min(15, Math.Pow(2, Math.Clamp(failures, 1, 10) - 1))).TotalMilliseconds;

    /// <summary>
    /// The last good reading stays on the card with the error beside it; with none, a card with only the error.
    /// </summary>
    private QuotaProvider KeepMiniMax(string error) =>
        _minimax is { UpdatedAt: not null } prev ? prev with { Error = error }
            : new QuotaProvider("minimax", MiniMaxName, MiniMaxPlan, [], null, null, error);
}