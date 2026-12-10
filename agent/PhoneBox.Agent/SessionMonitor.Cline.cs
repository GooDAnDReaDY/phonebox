using System.Globalization;
using System.Text.Json;

namespace PhoneBox.Agent;

public sealed partial class SessionMonitor
{
    private const int ClineMaxSessions = 50;
    private const int ClineMaxTitle = 120;
    private static readonly TimeSpan ClineWindow = TimeSpan.FromHours(3);
    private static readonly TimeSpan ClineBusyWindow = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Recent Cline sessions, from <paramref name="sessionsRoot"/> (or the Cline session store: CLINE_SESSION_DATA_DIR,
    /// else CLINE_DATA_DIR/sessions, else CLINE_DIR/data/sessions, else ~/.cline/data/sessions). Every session has a
    /// folder there, named after the session, with the session's own record (id.json): the id, the source (the CLI or
    /// the desktop app), the status, the model, the working directory, the times and, in its metadata, the title Cline
    /// wrote for it. Only that record is read: the messages of the session are never opened.
    /// </summary>
    internal IEnumerable<AgentSession> ReadCline(string? sessionsRoot = null, bool titles = false)
    {
        var root = sessionsRoot ?? ClineSessionsRoot();
        if (!Directory.Exists(root)) yield break;

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var cutoff = now - (long)ClineWindow.TotalMilliseconds;

        var shown = new List<(string Id, string File, DateTime Updated)>();
        foreach (var dir in ClineSessionDirs(root))
        {
            var file = ClineRecord(dir);
            if (file is null) continue;
            try
            {
                var info = new FileInfo(file);
                if (!info.Exists || info.LastWriteTimeUtc <= DateTimeOffset.FromUnixTimeMilliseconds(cutoff).UtcDateTime) continue;
                shown.Add((Path.GetFileName(dir), file, info.LastWriteTimeUtc));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        foreach (var (id, file, updated) in shown.OrderByDescending(x => x.Updated).Take(ClineMaxSessions))
        {
            AgentSession? session = null;
            try { session = ClineSession(id, file, updated, titles, now); }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                log.LogDebug("cline sessions: {Msg}", ex.Message);
            }
            if (session is not null) yield return session;
        }
    }

    /// <summary>The session folders of the store, the ones that hold a session record.</summary>
    private static IEnumerable<string> ClineSessionDirs(string root)
    {
        string[] dirs;
        try { dirs = Directory.GetDirectories(root); }
        catch (IOException) { yield break; }
        catch (UnauthorizedAccessException) { yield break; }
        foreach (var dir in dirs)
        {
            if (ClineRecord(dir) is not null) yield return dir;
        }
    }

    /// <summary>The session's own record: the file named after the folder, else the only other .json in it.</summary>
    private static string? ClineRecord(string dir)
    {
        var named = Path.Combine(dir, Path.GetFileName(dir) + ".json");
        if (File.Exists(named)) return named;
        try
        {
            foreach (var file in Directory.GetFiles(dir, "*.json"))
            {
                // the messages of the session are not a record of their own
                if (file.EndsWith(".messages.json", StringComparison.OrdinalIgnoreCase)) continue;
                return file;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>Where Cline keeps its sessions: the same folder the CLI itself uses.</summary>
    private static string ClineSessionsRoot()
    {
        var sessions = Environment.GetEnvironmentVariable("CLINE_SESSION_DATA_DIR")?.Trim();
        if (!string.IsNullOrWhiteSpace(sessions)) return sessions;
        var data = Environment.GetEnvironmentVariable("CLINE_DATA_DIR")?.Trim();
        if (!string.IsNullOrWhiteSpace(data)) return Path.Combine(data, "sessions");
        var cline = Environment.GetEnvironmentVariable("CLINE_DIR")?.Trim();
        var home = string.IsNullOrWhiteSpace(cline) ? Path.Combine(Home, ".cline") : cline;
        return Path.Combine(home, "data", "sessions");
    }

    private AgentSession? ClineSession(string id, string file, DateTime updated, bool titles, long now)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(file));
        var root = doc.RootElement;
        var sessionId = ClineStr(root, "session_id") ?? id;
        var cwd = ClineStr(root, "cwd") ?? "";
        var model = ClineStr(root, "model");
        var started = ClineTime(root, "started_at");
        if (started is null) return null;

        var last = new DateTimeOffset(DateTime.SpecifyKind(updated, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        var status = ClineStatus(root, now - last < (long)ClineBusyWindow.TotalMilliseconds);
        var name = ClineName(cwd, sessionId);
        var usage = ClineProp(root, "metadata") is { } meta ? ClineProp(meta, "usage") : null;

        return new AgentSession(
            Id: "cline:" + sessionId,
            Tool: "cline",
            Name: name,
            Project: cwd,
            Status: status,
            WaitingFor: null,
            Since: last,
            StartedAt: started.Value,
            Pid: ClineNum(root, "pid") is { } pid ? (int)pid : null,
            Model: string.IsNullOrWhiteSpace(model) ? null : model,
            TotalTokens: ClineTotal(usage),
            InputTokens: ClineNum(usage, "inputTokens"),
            OutputTokens: ClineNum(usage, "outputTokens"),
            CachedInputTokens: ClineNum(usage, "cacheReadTokens"),
            Title: titles ? ClineTitle(root) : null,
            UntitledName: name);
    }

    /// <summary>
    /// The status of the session: the one Cline wrote, else what the times say. Cline writes idle, starting,
    /// running, pending, stopping, completed, cancelled, failed and error.
    /// </summary>
    private static string ClineStatus(JsonElement root, bool fresh)
    {
        var status = (ClineStr(root, "status") ?? "").Trim().ToLowerInvariant();
        return status switch
        {
            "running" or "starting" or "pending" => "busy",
            "stopping" or "cancelled" => "stopped",
            "completed" => "completed",
            "failed" or "error" => "failed",
            "idle" => "idle",
            _ => fresh ? "busy" : "idle",
        };
    }

    /// <summary>The row's name without a shared title: the workspace folder and a short session id.</summary>
    private static string ClineName(string cwd, string id)
    {
        var folder = string.IsNullOrWhiteSpace(cwd) ? "" : Path.GetFileName(cwd.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) + "-";
        // the id ends in the part that tells the sessions apart
        var tail = id[(id.LastIndexOf('_') + 1)..];
        var shortId = tail.Length > 6 ? tail[^6..] : tail;
        return folder + shortId;
    }

    /// <summary>
    /// The title of the session: the one Cline wrote for it, else its first question. Both are read only while the
    /// titles are shared.
    /// </summary>
    private static string? ClineTitle(JsonElement root)
    {
        if (ClineProp(root, "metadata") is { } meta && ClineStr(meta, "title") is { Length: > 0 } title)
            return ClineClean(title);
        var prompt = ClineStr(root, "prompt");
        if (string.IsNullOrWhiteSpace(prompt)) return null;
        return ClineClean(ClinePromptText(prompt));
    }

    /// <summary>The text of the first question: Cline wraps it in a tag, and only the text is the question.</summary>
    private static string ClinePromptText(string prompt)
    {
        var text = prompt.Trim();
        var open = text.IndexOf('>');
        var close = text.LastIndexOf('<');
        if (open >= 0 && close > open) text = text[(open + 1)..close].Trim();
        return text;
    }

    private static string ClineClean(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length > ClineMaxTitle ? trimmed[..ClineMaxTitle].TrimEnd() + "\u2026" : trimmed;
    }

    /// <summary>The tokens of the session: what it sent, what it got back, and what it read from the cache.</summary>
    private static long? ClineTotal(JsonElement? usage)
    {
        var input = ClineNum(usage, "inputTokens");
        var output = ClineNum(usage, "outputTokens");
        if (input is null && output is null) return null;
        return (input ?? 0) + (output ?? 0);
    }

    private static JsonElement? ClineProp(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : null;

    private static string? ClineStr(JsonElement e, string name) =>
        ClineProp(e, name) is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;

    private static long? ClineNum(JsonElement? e, string name) =>
        e is { } v && ClineProp(v, name) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt64(out var value) ? value : null;

    /// <summary>An ISO timestamp as milliseconds since the epoch.</summary>
    private static long? ClineTime(JsonElement e, string name)
    {
        var value = ClineStr(e, name);
        if (string.IsNullOrWhiteSpace(value)) return null;
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d)
            ? d.ToUnixTimeMilliseconds() : null;
    }
}
