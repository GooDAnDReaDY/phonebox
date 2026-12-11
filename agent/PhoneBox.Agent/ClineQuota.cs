using System.Globalization;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// Reads Cline's account balance from <c>GET https://api.cline.bot/api/v1/users/{userId}/balance</c> with the token of
/// the Cline CLI sign-in on this computer (the access token the CLI keeps in its own settings file). The balance is in
/// millionths of a dollar, the way the Cline CLI itself reads it. Nothing in this type stores the token, logs it, or
/// puts it on a <see cref="QuotaProvider"/>.
/// </summary>
internal static class ClineQuota
{
    internal const string ApiBase = "https://api.cline.bot/api/v1";

    /// <summary>The prefix the Cline CLI puts in front of its access token; the token itself follows it.</summary>
    internal const string TokenPrefix = "workos:";

    /// <summary>
    /// The balance is in millionths of a dollar, like the credits the Cline CLI shows: the CLI divides the raw
    /// number by a million and prints it with a dollar sign, and its account page calls it the credits balance.
    /// </summary>
    internal const long Unit = 1_000_000;

    /// <summary>The reply says nothing this version reads: not a failure of the request, but an unknown shape.</summary>
    internal const string Unrecognized = "unrecognized";

    internal const string PlanPath = "/users/me/plan";

    /// <summary>One reading: the line under the card and the card's subtitle.</summary>
    internal readonly record struct Reading(IReadOnlyList<QuotaLimit> Limits, string? Extra, string? Plan = null);

    /// <summary>The parsed reply: the reading, or the reason there is none.</summary>
    internal readonly record struct Reply(Reading? Reading, string? Error);

    /// <summary>The sign-in of the Cline CLI: the token, the account it belongs to and when it expires.</summary>
    internal readonly record struct Credentials(string Token, string? AccountId, long? ExpiresAt);

    /// <summary>Where the Cline CLI keeps its data: CLINE_DATA_DIR, else CLINE_DIR/data, else ~/.cline/data.</summary>
    internal static string DataDir()
    {
        var data = Environment.GetEnvironmentVariable("CLINE_DATA_DIR")?.Trim();
        if (!string.IsNullOrWhiteSpace(data)) return data;
        var cline = Environment.GetEnvironmentVariable("CLINE_DIR")?.Trim();
        var home = string.IsNullOrWhiteSpace(cline)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cline")
            : cline;
        return Path.Combine(home, "data");
    }

    /// <summary>The CLI's own settings file, where it keeps the sign-in.</summary>
    internal static string SettingsPath(string? dataDir = null) =>
        Path.Combine(dataDir ?? DataDir(), "settings", "providers.json");

    /// <summary>
    /// The settings file, opened so that the CLI is never blocked while it writes its token: the file is the CLI's
    /// own, and it replaces it while it signs in or refreshes the sign-in.
    /// </summary>
    internal static FileStream OpenSettings(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>
    /// The sign-in the Cline CLI wrote: the access token (without the prefix the CLI puts in front of it), the
    /// account it belongs to and the time it expires. Null when the CLI is not signed in.
    /// </summary>
    internal static Credentials? ReadCredentials(string? settingsPath = null)
    {
        var path = settingsPath ?? SettingsPath();
        if (!File.Exists(path)) return null;
        try
        {
            using var file = OpenSettings(path);
            using var doc = JsonDocument.Parse(file);
            var auth = Prop(Prop(Prop(Prop(doc.RootElement, "providers"), "cline"), "settings"), "auth");
            var token = Str(auth, "accessToken");
            if (string.IsNullOrWhiteSpace(token)) return null;
            var bare = token.Trim();
            if (bare.StartsWith(TokenPrefix, StringComparison.OrdinalIgnoreCase)) bare = bare[TokenPrefix.Length..].Trim();
            if (bare.Length == 0) return null;
            var account = Str(auth, "accountId");
            return new Credentials(bare, string.IsNullOrWhiteSpace(account) ? null : account.Trim(), Num(auth, "expiresAt"));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>True when the sign-in is past its time. The Cline CLI refreshes it; PhoneBox never does.</summary>
    internal static bool Expired(Credentials credentials, long nowMs) =>
        credentials.ExpiresAt is { } expires && expires <= nowMs;

    /// <summary>The balance endpoint of one account.</summary>
    internal static string BalancePath(string accountId) => "/users/" + Uri.EscapeDataString(accountId) + "/balance";

    /// <summary>
    /// The balance reply: <c>{"balance": number, "userId": string}</c>, wrapped by the account API in
    /// <c>{"success": true, "data": {...}}</c>. The balance is in millionths of a dollar, so the card shows the
    /// dollars left. The plan name comes from the plan reply and goes in the line under the card.
    /// </summary>
    internal static Reply ParseBalance(string json, string? planName = null)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return new Reply(null, Unrecognized); }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return new Reply(null, Unrecognized);
            if (Failed(doc.RootElement) is { } failure) return new Reply(null, failure);
            var payload = Payload(doc.RootElement);
            if (Finite(Prop(payload, "balance")) is not { } balance) return new Reply(null, Unrecognized);
            var usd = balance / (double)Unit;
            var plan = "$" + usd.ToString("0.00", CultureInfo.InvariantCulture) + " left";
            return new Reply(new Reading([], planName, plan), null);
        }
    }

    /// <summary>
    /// The plan reply: <c>{"plan": {"displayName": ..., "name": ...}, ...}</c>, wrapped by the account API in
    /// <c>{"success": true, "data": {...}}</c>. Only the name of the plan is read; the period it runs to is not shown.
    /// </summary>
    internal static string? ParsePlanName(string json)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return null; }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (Failed(doc.RootElement) is not null) return null;
            var plan = Prop(Payload(doc.RootElement), "plan");
            if (plan.ValueKind != JsonValueKind.Object) return null;
            foreach (var name in new[] { "displayName", "name", "id" })
            {
                var value = Str(plan, name);
                if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
            }
            return null;
        }
    }

    /// <summary>
    /// The payload of a reply: the account API wraps its answers in <c>{"success": true, "data": {...}}</c>, so the
    /// payload sits in "data". A bare payload (no wrapper) is read as it is.
    /// </summary>
    private static JsonElement Payload(JsonElement root)
    {
        var data = Prop(root, "data");
        return data.ValueKind == JsonValueKind.Undefined ? root : data;
    }

    /// <summary>
    /// The reason a reply gives when it fails, or null when it does not fail: <c>{"success": false, "error": ...}</c>.
    /// Such a reply carries no reading, so the card shows the error instead of a number.
    /// </summary>
    private static string? Failed(JsonElement root)
    {
        if (Prop(root, "success").ValueKind != JsonValueKind.False) return null;
        var error = Str(root, "error");
        return string.IsNullOrWhiteSpace(error)
            ? "Cline refused the request"
            : "Cline refused the request: " + error.Trim();
    }

    private static JsonElement Prop(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private static long? Num(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            && v.TryGetInt64(out var value) ? value : null;

    private static double? Finite(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var n) && double.IsFinite(n) ? n : null;
}
