using System.Globalization;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// The account summary the Command Code app keeps on this computer: the credits left in the month, the plan and the end
/// of the paid period, and the 5-hour and weekly windows.
/// The app writes <c>app-state.json</c> in its app-data folder (Windows: <c>%APPDATA%\Command Code</c>, macOS:
/// <c>~/Library/Application Support/Command Code</c>) and refreshes it when it asks for the account. PhoneBox only reads that
/// file: nothing is requested from the network, and the API key in <c>auth.json</c> is never touched.
/// </summary>
internal static class CommandCodeQuota
{
    /// <summary>Where the Command Code app keeps its state on this system.</summary>
    internal static string DefaultStatePath => StatePath(
        OperatingSystem.IsWindows(),
        OperatingSystem.IsMacOS(),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));

    /// <summary>
    /// The path of the app's state file. .NET's ApplicationData is %APPDATA% on Windows but ~/.config on macOS, so the
    /// macOS path is ~/Library/Application Support and Linux follows XDG_CONFIG_HOME.
    /// </summary>
    internal static string StatePath(bool windows, bool macos, string home, string? xdgConfigHome, string windowsAppData)
    {
        var appData = windows ? windowsAppData
            : macos ? Path.Combine(home, "Library", "Application Support")
            : string.IsNullOrWhiteSpace(xdgConfigHome) ? Path.Combine(home, ".config") : xdgConfigHome;
        return Path.Combine(appData, "Command Code", "app-state.json");
    }

    /// <summary>
    /// The state file of an extra account: the path of an app-state.json, or a folder that holds it.
    /// </summary>
    internal static string ResolveStatePath(string path)
    {
        var trimmed = path.Trim();
        return trimmed.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? trimmed : Path.Combine(trimmed, "app-state.json");
    }

    /// <summary>The windows the app reports: the field in its state, the label on the card and the length of the window.</summary>
    internal static readonly (string Field, string Label, long WindowSec)[] Windows =
    [
        ("fiveHour", "5-hour", 5 * 3600),
        ("weekly", "Weekly", 7 * 86400),
    ];

    /// <summary>One reading: the windows, the line under them, the plan and when the app fetched the account.</summary>
    internal readonly record struct Reading(IReadOnlyList<QuotaLimit> Limits, string? Extra, string? Plan, long FetchedAt);

    /// <summary>
    /// The account summary in the app's state. <c>used</c> and <c>cap</c> are credits, so the share used is used / cap;
    /// without a cap there is no percentage, and that is "no data", not zero. The reading is the app's own: the time it
    /// fetched the account is when the numbers were current.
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
            var overview = Node(root, "accountCache", "result", "overview");
            if (overview is not { ValueKind: JsonValueKind.Object } ov) return null;

            var limits = new List<QuotaLimit>();
            if (ov.TryGetProperty("windowLimits", out var wl) && wl.ValueKind == JsonValueKind.Object)
            {
                foreach (var (field, label, windowSec) in Windows)
                {
                    if (!wl.TryGetProperty(field, out var win) || win.ValueKind != JsonValueKind.Object) continue;
                    var used = Num(win, "used");
                    var cap = Num(win, "cap");
                    if (used is not { } u || cap is not { } c || c <= 0) continue;
                    var pct = Math.Clamp(u / c * 100, 0, 100);
                    var resets = Num(win, "resetAt");
                    limits.Add(new QuotaLimit(label, pct, resets > 0 ? (long)resets : null, windowSec,
                        pct >= 95 ? "critical" : pct >= 80 ? "warning" : "normal"));
                }
            }

            var credits = ov.TryGetProperty("credits", out var cr) && cr.ValueKind == JsonValueKind.Object
                ? Num(cr, "monthlyCredits") : null;
            var sub = ov.TryGetProperty("subscription", out var su) && su.ValueKind == JsonValueKind.Object ? (JsonElement?)su : null;
            if (limits.Count == 0 && credits is null && sub is null) return null;

            string? extra = null;
            if (credits is { } left) extra = left.ToString("0.##", CultureInfo.InvariantCulture) + " credits left";
            if (sub is { } s && DateTimeOffset.TryParse(Str(s, "currentPeriodEnd"), out var end))
            {
                var until = "until " + end.ToLocalTime().ToString("d MMM", CultureInfo.InvariantCulture);
                extra = extra is null ? until : extra + " · " + until;
            }

            var fetchedNode = Node(root, "accountCache", "fetchedAt");
            var fetched = fetchedNode is { ValueKind: JsonValueKind.Number } fn && fn.TryGetInt64(out var ms) ? ms : 0L;

            return new Reading(limits, extra, sub is { } s2 ? PlanName(Str(s2, "planId")) : null, fetched);
        }
    }

    /// <summary>The plan's name from its id: "individual-goat" becomes "Individual Goat".</summary>
    internal static string? PlanName(string? planId)
    {
        if (string.IsNullOrWhiteSpace(planId)) return null;
        var parts = planId.Trim().Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        return string.Join(' ', parts.Select(p => p.Length == 0 ? p : char.ToUpperInvariant(p[0]) + p[1..]));
    }

    private static JsonElement? Node(JsonElement e, params string[] names)
    {
        var cur = e;
        foreach (var name in names)
        {
            if (cur.ValueKind != JsonValueKind.Object || !cur.TryGetProperty(name, out var next)) return null;
            cur = next;
        }
        return cur;
    }

    private static double? Num(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            && v.TryGetDouble(out var d) ? d : null;

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;
}
