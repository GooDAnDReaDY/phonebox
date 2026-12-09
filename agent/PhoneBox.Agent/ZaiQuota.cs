using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// The Z.ai (GLM Coding Plan) usage windows, from <c>GET https://api.z.ai/api/monitor/usage/quota/limit</c>.
/// The reply holds one entry per window: <c>unit</c> is the unit of the window (3 hours, 6 weeks) and <c>number</c> its
/// size, <c>percentage</c> is the share already used and <c>nextResetTime</c> is when the window starts over.
/// The plan's level is in <c>data.level</c>.
/// The key is a Z.ai API key (z.ai), read from the settings or from ZAI_API_KEY; it is only read here.
/// </summary>
internal static class ZaiQuota
{
    internal const string UsageUrl = "https://api.z.ai/api/monitor/usage/quota/limit";
    internal const string KeyVariable = "ZAI_API_KEY";
    internal const string UserAgent = "ZCode/3.10.1";

    /// <summary>The windows in the reply: the unit of the window and the label on the card.</summary>
    internal static readonly (int Unit, string Label)[] Windows =
    [
        (3, "5-hour"),
        (6, "Weekly"),
    ];

    /// <summary>One reading: the windows, the plan's level and the line under the card.</summary>
    internal readonly record struct Reading(IReadOnlyList<QuotaLimit> Limits, string? Plan, string? Extra);

    /// <summary>The key saved in Settings wins; without one, <paramref name="environment"/> (ZAI_API_KEY) is read.</summary>
    internal static string? PickKey(string? saved, Func<string?> environment) =>
        string.IsNullOrWhiteSpace(saved) ? environment() : saved.Trim();

    /// <summary>
    /// The agent's own environment first. On Windows the user's and then the machine's saved variables too, so a key set
    /// with <c>setx</c> is used without restarting the agent.
    /// </summary>
    internal static string? ReadKey()
    {
        var key = Environment.GetEnvironmentVariable(KeyVariable);
        if (string.IsNullOrWhiteSpace(key) && OperatingSystem.IsWindows())
            key = Environment.GetEnvironmentVariable(KeyVariable, EnvironmentVariableTarget.User)
                ?? Environment.GetEnvironmentVariable(KeyVariable, EnvironmentVariableTarget.Machine);
        return string.IsNullOrWhiteSpace(key) ? null : key.Trim();
    }

    /// <summary>
    /// The windows in the reply. A window without a percentage is left out: that is "no data", not zero.
    /// </summary>
    internal static Reading? Parse(string json)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return null; }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var data = Prop(root, "data");
            if (data is not { ValueKind: JsonValueKind.Object } d) return null;
            if (d.TryGetProperty("limits", out var limits) is false || limits.ValueKind != JsonValueKind.Array) return null;

            var found = new List<QuotaLimit>();
            foreach (var (unit, label) in Windows)
            {
                JsonElement? entry = null;
                foreach (var l in limits.EnumerateArray())
                {
                    if (l.ValueKind != JsonValueKind.Object) continue;
                    if (Num(l, "unit") is not { } u || (int)u != unit) continue;
                    entry = l;
                    break;
                }
                if (entry is not { } e) continue;
                var pct = Num(e, "percentage");
                if (pct is not { } p) continue;
                var used = Math.Clamp(p, 0, 100);
                var number = Num(e, "number") ?? 0;
                var windowSec = unit == 3 ? (long)number * 3600 : (long)number * 7 * 86400;
                var resets = Num(e, "nextResetTime");
                found.Add(new QuotaLimit(label, used, resets > 0 ? (long)resets : null, windowSec > 0 ? windowSec : null,
                    used >= 95 ? "critical" : used >= 80 ? "warning" : "normal"));
            }
            if (found.Count == 0) return null;

            var level = Str(d, "level");
            return new Reading(found, string.IsNullOrWhiteSpace(level) ? null : level.Trim(), null);
        }
    }

    private static JsonElement? Prop(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : null;

    private static double? Num(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            && v.TryGetDouble(out var d) ? d : null;

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;
}
