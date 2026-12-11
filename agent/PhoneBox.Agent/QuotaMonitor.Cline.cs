using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace PhoneBox.Agent;

public sealed partial class QuotaMonitor
{
    /// <summary>The Cline CLI's settings file (read only). Tests point it at a file of their own.</summary>
    internal string ClineSettingsPath { get; init; } = ClineQuota.SettingsPath();

    private volatile QuotaProvider? _cline;
    private long _clineNextAt;
    private int _clineFailures;
    private int _clineOffline;
    private string? _clineRefused;
    private long _clineRefusedAt;
    private string? _clinePlan;
    private string? _clinePlanPrint;
    private long _clinePlanAt;

    internal const long ClineHealthyMs = 300_000;
    private const long ClineTokenRecheckMs = 60_000;
    private const long ClineRefusedRetryMs = 1_800_000;
    private const long ClineOfflineRetryMs = 30_000;
    internal const int ClineOfflineRetries = 3;
    private const long ClineUnrecognizedMs = 900_000;
    private const long ClineMaxWaitMs = 3_605_000;
    internal const long ClinePlanCacheMs = 6 * 3_600_000;
    private const string ClineName = "Cline";
    internal const string ClineNoLoginMessage = "Not signed in to Cline on this computer";
    internal const string ClineExpiredMessage = "The Cline sign-in has expired; sign in again with the Cline CLI";
    internal const string ClineNoAccountMessage = "The Cline sign-in on this computer names no account";
    private const string ClineRefusedMessage = "Cline did not accept the sign-in; it will refresh when the Cline CLI runs";

    private enum ClineResult { Ok, Limited, Refused, Offline, Unrecognized, Failed }

    /// <summary>Cline is polled only while an enabled page shows Cline quotas. Unit tests without a config poll it.</summary>
    internal bool IsClineEnabled() => config is null || config.Get().ShowClineQuota();

    /// <summary>
    /// One pass of the usage loop for Cline. The bearer of the Cline CLI sign-in goes to the Cline account host and
    /// nowhere else. It is not refreshed and not written into the quota snapshot.
    /// </summary>
    internal async Task ClineTickAsync(long nowMs, CancellationToken ct)
    {
        var started = Environment.TickCount64;
        // Only while an enabled page shows Cline quotas: otherwise the sign-in is not read and nothing is sent.
        if (!IsClineEnabled())
        {
            _cline = null;
            return;
        }
        // A clock set back would otherwise hold the next check for as long as it moved.
        if (_clineNextAt - nowMs > ClineMaxWaitMs) _clineNextAt = nowMs + ClineMaxWaitMs;
        if (nowMs < _clineNextAt) return;

        var credentials = ClineQuota.ReadCredentials(ClineSettingsPath);
        if (credentials is null)
        {
            _cline = KeepCline(ClineNoLoginMessage);
            _clineNextAt = nowMs + ClineTokenRecheckMs;
            return;
        }
        // The Cline CLI refreshes its own sign-in; an expired token is waited out here, never sent.
        if (ClineQuota.Expired(credentials.Value, nowMs))
        {
            _cline = KeepCline(ClineExpiredMessage);
            _clineNextAt = nowMs + ClineTokenRecheckMs;
            return;
        }
        if (credentials.Value.AccountId is not { Length: > 0 } account)
        {
            _cline = KeepCline(ClineNoAccountMessage);
            _clineNextAt = nowMs + ClineTokenRecheckMs;
            return;
        }

        var print = Fingerprint(credentials.Value.Token);
        if (print == _clineRefused && nowMs - _clineRefusedAt is >= 0 and < ClineRefusedRetryMs)
        {
            _cline = KeepCline(ClineRefusedMessage);
            _clineNextAt = nowMs + ClineTokenRecheckMs;
            return;
        }

        var (result, retryAfter) = await FetchCline(credentials.Value, account, nowMs, ct);
        // Retry-After counts from the answer, not from when the request left.
        var answeredMs = nowMs + Math.Max(0, Environment.TickCount64 - started);
        long next;
        switch (result)
        {
            case ClineResult.Ok:
                _clineFailures = _clineOffline = 0;
                next = nowMs + ClineHealthyMs;
                break;
            case ClineResult.Refused:
                _clineRefused = print;
                _clineRefusedAt = nowMs;
                next = nowMs + ClineTokenRecheckMs;
                break;
            case ClineResult.Offline when _clineOffline <= ClineOfflineRetries:
                next = nowMs + ClineOfflineRetryMs;
                break;
            case ClineResult.Unrecognized:
                next = nowMs + ClineUnrecognizedMs;
                break;
            case ClineResult.Limited:
                next = answeredMs + (long)Math.Clamp((retryAfter ?? TimeSpan.FromMinutes(5)).TotalMilliseconds, 0, 3_600_000);
                _cline = KeepCline("Cline is limiting quota checks; trying again at "
                    + DateTimeOffset.FromUnixTimeMilliseconds(next).ToLocalTime().ToString("HH:mm"));
                break;
            default:
                if (result != ClineResult.Offline) _clineOffline = 0;
                next = nowMs + ClineBackoffMs(++_clineFailures);
                break;
        }
        _clineNextAt = next;
    }

    private async Task<(ClineResult Result, TimeSpan? RetryAfter)> FetchCline(
        ClineQuota.Credentials credentials, string account, long nowMs, CancellationToken ct)
    {
        try
        {
            using var req = ClineRequest(ClineQuota.ApiBase + ClineQuota.BalancePath(account), credentials.Token);
            using var res = await Http.SendAsync(req, ct);
            _clineOffline = 0;
            if (res.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                return (ClineResult.Limited, RetryAfter(res.Headers.RetryAfter) ?? TimeSpan.FromMinutes(5));
            if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                _cline = KeepCline(ClineRefusedMessage);
                return (ClineResult.Refused, null);
            }
            if (!res.IsSuccessStatusCode)
            {
                log.LogDebug("cline quota: HTTP {Status}", (int)res.StatusCode);
                _cline = KeepCline($"Could not fetch quota (HTTP {(int)res.StatusCode})");
                return (ClineResult.Failed, null);
            }
            var body = await res.Content.ReadAsStringAsync(ct);
            var plan = await ClinePlan(credentials.Token, nowMs, ct);
            var reply = ClineQuota.ParseBalance(body, plan);
            if (reply.Reading is not { } reading)
            {
                log.LogDebug("cline quota: {Msg}", reply.Error ?? "unrecognized reply");
                // A reply that says it failed names the reason; a shape this version does not know gets the usual text.
                var refused = reply.Error is { Length: > 0 } && reply.Error != ClineQuota.Unrecognized;
                _cline = KeepCline(refused ? reply.Error! : "Cline sent a quota reply this version doesn't recognize");
                return (refused ? ClineResult.Failed : ClineResult.Unrecognized, null);
            }
            _cline = new QuotaProvider("cline", ClineName, reading.Plan ?? "Cline", reading.Limits, reading.Extra, nowMs, null);
            return (ClineResult.Ok, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (HttpRequestException ex) when (ex.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError)
        {
            log.LogDebug("cline quota: {Msg}", ex.Message);
            if (++_clineOffline > ClineOfflineRetries)
                _cline = KeepCline("Could not reach Cline: " + ex.Message);
            return (ClineResult.Offline, null);
        }
        catch (Exception ex)
        {
            log.LogDebug("cline quota: {Msg}", ex.Message);
            _cline = KeepCline("Could not fetch quota: " + ex.Message);
            return (ClineResult.Failed, null);
        }
    }

    /// <summary>
    /// The name of the plan, kept for a few hours: it rarely changes, and this halves the requests. Asked again for
    /// another sign-in, and never once Cline is no longer shown (the setting can change mid-request).
    /// </summary>
    private async Task<string?> ClinePlan(string token, long nowMs, CancellationToken ct)
    {
        var print = Fingerprint(token);
        if (_clinePlan is { } cached && print == _clinePlanPrint && nowMs - _clinePlanAt is >= 0 and < ClinePlanCacheMs)
            return cached;
        if (!IsClineEnabled()) return print == _clinePlanPrint ? _clinePlan : null;
        var plan = await PlanFromCline(token, ct);
        if (plan is not null)
        {
            _clinePlan = plan;
            _clinePlanPrint = print;
            _clinePlanAt = nowMs;
        }
        return plan ?? (print == _clinePlanPrint ? _clinePlan : null);
    }

    /// <summary>The plan name is optional. Two seconds is the whole budget, so a stuck call cannot hold the balance we already have.</summary>
    private async Task<string?> PlanFromCline(string token, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var req = ClineRequest(ClineQuota.ApiBase + ClineQuota.PlanPath, token);
            using var res = await Http.SendAsync(req, budget.Token);
            if (!res.IsSuccessStatusCode) return null;
            var body = await res.Content.ReadAsStringAsync(budget.Token);
            return ClineQuota.ParsePlanName(body);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException)
        {
            log.LogDebug("cline plan: {Msg}", ex.Message);
            return null;
        }
    }

    private static HttpRequestMessage ClineRequest(string url, string token)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Accept.ParseAdd("application/json");
        return req;
    }

    private static long ClineBackoffMs(int failures) =>
        (long)TimeSpan.FromMinutes(Math.Min(15, Math.Pow(2, Math.Clamp(failures, 1, 10) - 1))).TotalMilliseconds;

    /// <summary>The last good reading stays on the card with the error beside it; with none, a card with only the error.</summary>
    private QuotaProvider KeepCline(string error) =>
        _cline is { UpdatedAt: not null } prev ? prev with { Error = error }
            : new QuotaProvider("cline", ClineName, ClineName, [], null, null, error);
}
