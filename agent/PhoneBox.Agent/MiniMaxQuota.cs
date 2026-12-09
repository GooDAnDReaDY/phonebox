using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// Reads MiniMax's Token Plan usage from <c>GET {host}/v1/token_plan/remains</c> with a subscription key (the
/// key from the Token Plan console, not a pay-as-you-go API key). The key comes from the settings, or else from
/// <c>MINIMAX_API_KEY</c> for the international site or <c>MINIMAX_CN_API_KEY</c> for the China site; the key's
/// source picks the site. The key is only read here: nothing in this type stores it, logs it, or puts it on a
/// <see cref="QuotaProvider"/>.
/// </summary>
internal static class MiniMaxQuota
{
    internal const string KeyVariable = "MINIMAX_API_KEY";
    internal const string ChinaKeyVariable = "MINIMAX_CN_API_KEY";
    internal const string UsagePath = "/v1/token_plan/remains";

    /// <summary>The international hosts, in the order they are tried.</summary>
    internal static readonly string[] InternationalHosts = ["https://www.minimax.io", "https://api.minimax.io"];

    /// <summary>The China hosts, in the order they are tried.</summary>
    internal static readonly string[] ChinaHosts = ["https://api.minimaxi.com", "https://www.minimaxi.com"];

    /// <summary>One reading: the windows, the plan and the line under the card.</summary>
    internal readonly record struct Reading(IReadOnlyList<QuotaLimit> Limits, string? Plan, string? Extra);

    /// <summary>The parsed reply: the reading, or the reason there is none.</summary>
    internal readonly record struct Reply(Reading? Reading, string? Error);

    /// <summary>The key and the site it belongs to.</summary>
    internal readonly record struct KeyInfo(string Key, bool China);

    /// <summary>The key saved in Settings wins; without one, the international key, then the China key.</summary>
    internal static KeyInfo? PickKey(string? saved, Func<string?> international, Func<string?> china)
    {
        if (!string.IsNullOrWhiteSpace(saved)) return new KeyInfo(saved.Trim(), false);
        var intl = international();
        if (!string.IsNullOrWhiteSpace(intl)) return new KeyInfo(intl.Trim(), false);
        var cn = china();
        return string.IsNullOrWhiteSpace(cn) ? null : new KeyInfo(cn.Trim(), true);
    }

    /// <summary>The key for the international site.</summary>
    internal static string? ReadInternationalKey() => Read(KeyVariable);

    /// <summary>The key for the China site.</summary>
    internal static string? ReadChinaKey() => Read(ChinaKeyVariable);

    /// <summary>
    /// The agent's own environment first. On Windows the user's and then the machine's saved variables too, so a key
    /// set with <c>setx</c> (or in System Properties) is used without restarting the agent.
    /// </summary>
    internal static string? Read(string variable)
    {
        var key = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(key) && OperatingSystem.IsWindows())
            key = Environment.GetEnvironmentVariable(variable, EnvironmentVariableTarget.User)
                ?? Environment.GetEnvironmentVariable(variable, EnvironmentVariableTarget.Machine);
        return string.IsNullOrWhiteSpace(key) ? null : key.Trim();
    }

    /// <summary>The hosts for a key: the China ones when the key came from the China variable.</summary>
    internal static IReadOnlyList<string> Hosts(bool china) => china ? ChinaHosts : InternationalHosts;

    /// <summary>
    /// The reply of the usage endpoint. <c>model_remains[]</c> holds one entry per model with the share left in the
    /// current 5-hour window and in the current week; the percentages are what is LEFT, so the card shows what is
    /// used (100 minus the rest). A quota of zero means the plan does not include that window, and the entry is
    /// left out. The plan name is in <c>current_subscribe_title</c> (or one of its other names), the model in
    /// <c>model_name</c>. When several models are left, the one with the least left is shown: that is the window that
    /// runs out first.
    /// </summary>
    internal static Reply Parse(string json)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return new Reply(null, "unrecognized"); }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new Reply(null, "unrecognized");

            var status = Prop(root, "base_resp");
            var code = Num(status, "status_code");
            if (code is { } c && c != 0)
            {
                var msg = Str(status, "status_msg");
                return new Reply(null, msg is null || string.IsNullOrWhiteSpace(msg)
                    ? $"the usage endpoint answered with status {c}"
                    : $"the usage endpoint answered: {msg.Trim()}");
            }

            var models = Prop(root, "model_remains");
            if (models.ValueKind != JsonValueKind.Array) return new Reply(null, "unrecognized");

            QuotaLimit? interval = null;
            QuotaLimit? weekly = null;
            string? model = null;
            string? plan = Plan(root);
            var tightest = -1d;
            foreach (var m in models.EnumerateArray())
            {
                if (m.ValueKind != JsonValueKind.Object) continue;
                var i = Window(m, "current_interval", 5 * 3600L, "end_time", null);
                var w = Window(m, "current_weekly", 7 * 86400L, "weekly_end_time", "weekly_quota");
                if (i is null && w is null) continue;
                plan ??= Plan(m);
                var used = Math.Max(i?.Percent ?? 0, w?.Percent ?? 0);
                if (used > tightest)
                {
                    tightest = used;
                    interval = i;
                    weekly = w;
                    model = Str(m, "model_name");
                }
            }

            var limits = new List<QuotaLimit>();
            if (interval is not null) limits.Add(interval);
            if (weekly is not null) limits.Add(weekly);
            if (limits.Count == 0) return new Reply(null, null);
            return new Reply(new Reading(limits, plan, model), null);
        }
    }

    /// <summary>
    /// One window: the share left (in percent, or in counts over the total), the quota that includes it (zero
    /// means the plan does not include this window) and the time it resets at.
    /// </summary>
    private static QuotaLimit? Window(JsonElement model, string prefix, long windowSec, string endField, string? otherQuota)
    {
        var quota = Num(model, prefix + "_quota") ?? (otherQuota is null ? null : Num(model, otherQuota)) ?? Num(model, "quota");
        if (quota is { } q && q <= 0) return null;

        var remaining = Num(model, prefix + "_remaining_percent");
        if (remaining is null)
        {
            var count = Num(model, prefix + "_remaining_count") ?? Num(model, prefix + "_usage_count");
            var total = Num(model, prefix + "_total_count");
            if (count is not { } c || total is not { } t || t <= 0) return null;
            remaining = c / t * 100;
        }

        var used = Math.Clamp(100 - remaining.Value, 0, 100);
        var label = prefix == "current_interval" ? "5-hour" : "Weekly";
        var resets = Num(model, endField);
        return new QuotaLimit(label, used, resets is > 0 ? (long)resets : null, windowSec,
            used >= 95 ? "critical" : used >= 80 ? "warning" : "normal");
    }

    /// <summary>The plan's name, under any of the names the console has used for it.</summary>
    private static string? Plan(JsonElement e)
    {
        foreach (var name in new[] { "current_subscribe_title", "plan_name", "subscribe_title", "plan", "subscribe_title_en" })
        {
            var value = Str(e, name);
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        }
        return null;
    }

    private static JsonElement Prop(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;

    private static double? Num(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            && v.TryGetDouble(out var d) && double.IsFinite(d) ? d : null;

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;
}