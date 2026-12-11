using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace PhoneBox.Agent;

public sealed partial class SessionMonitor
{
    private const int ClineMaxSessions = 50;
    private const int ClineMaxTitle = 120;
    /// <summary>How often the store is walked again: the pass runs every 2 seconds, the folders rarely change.</summary>
    private const int ClineDiscoveryIntervalMs = 30_000;
    private static readonly TimeSpan ClineWindow = TimeSpan.FromHours(3);
    private static readonly TimeSpan ClineBusyWindow = TimeSpan.FromMinutes(3);

    // per root: when it is scanned again, and the sessions it holds
    private readonly ConcurrentDictionary<string, (long Next, (string Id, string File)[] Sessions)> _clineDiscovery = new(StringComparer.Ordinal);
    // per record file: what it says, reused while the file does not change
    private readonly ConcurrentDictionary<string, (string Stamp, bool Titles, ClineParsed Parsed)> _clineParsed = new();

    /// <summary>What the record of a session says about it, and when it was written last.</summary>
    private sealed record ClineParsed(string SessionId, string Cwd, string? Model, long Started, int? Pid,
        long? Input, long? Output, long? Cached, string? Title, string Status, DateTime Updated);

    /// <summary>
    /// Recent Cline sessions, from <paramref name="sessionsRoot"/> (or the Cline session store: CLINE_SESSION_DATA_DIR,
    /// else CLINE_DATA_DIR/sessions, else CLINE_DIR/data/sessions, else ~/.cline/data/sessions). Every session has a
    /// folder there, named after the session, with the session's own record (id.json): the id, the source (the CLI or
    /// the desktop app), the status, the model, the working directory, the times and, in its metadata, the title Cline
    /// wrote for it. Only that record is read: the messages of the session are never opened, and neither is its first
    /// question.
    /// </summary>
    /// <param name="titles">Whether the title Cline wrote may be shown.</param>
    /// <param name="isAlive">Whether the process of a session still runs: the record keeps saying "running" after
    /// Cline was killed, so the process itself decides whether the session is busy.</param>
    internal IEnumerable<AgentSession> ReadCline(string? sessionsRoot = null, bool titles = false, Func<int, bool>? isAlive = null)
    {
        var root = sessionsRoot ?? ClineSessionsRoot();
        if (!Directory.Exists(root)) yield break;

        var alive = isAlive ?? Alive;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var cutoff = now - (long)ClineWindow.TotalMilliseconds;
        var cutoffTime = DateTimeOffset.FromUnixTimeMilliseconds(cutoff).UtcDateTime;

        // The write time of a record comes from the record's own file, not from the walk of the store: that walk is
        // cached for 30 seconds, and a session written to a moment ago must not look half a minute old.
        var records = new List<(string Id, FileInfo Info)>();
        foreach (var (id, file) in ClineDiscover(root, cutoffTime))
        {
            try
            {
                var info = new FileInfo(file);
                if (!info.Exists || info.LastWriteTimeUtc <= cutoffTime) continue;
                records.Add((id, info));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        foreach (var (id, info) in records.OrderByDescending(r => r.Info.LastWriteTimeUtc).Take(ClineMaxSessions))
        {
            AgentSession? session = null;
            try { session = ClineSession(id, info, titles, now, alive); }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                log.LogDebug("cline sessions: {Msg}", ex.Message);
            }
            if (session is not null) yield return session;
        }
    }

    /// <summary>
    /// The sessions of the store, found again at most every 30 seconds. The pass runs every 2 seconds and would
    /// otherwise walk the whole store and look for every record each time. Only the folders are remembered: what a
    /// record says, and when it was written last, is read from the record's own file on every pass.
    /// </summary>
    private (string Id, string File)[] ClineDiscover(string root, DateTime cutoffTime)
    {
        if (_clineDiscovery.TryGetValue(root, out var cached) && Environment.TickCount64 < cached.Next) return cached.Sessions;

        var found = new List<(string Id, string File)>();
        foreach (var dir in ClineSessionDirs(root))
        {
            var file = ClineRecord(dir);
            if (file is null) continue;
            try
            {
                var info = new FileInfo(file);
                if (!info.Exists || info.LastWriteTimeUtc <= cutoffTime) continue;
                found.Add((Path.GetFileName(dir), info.FullName));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        var sessions = found.ToArray();
        // a session that is gone must not stay in the parsed cache
        var active = new HashSet<string>(sessions.Select(s => s.File), StringComparer.Ordinal);
        foreach (var gone in _clineParsed.Keys.Where(k => !active.Contains(k)).ToList()) _clineParsed.TryRemove(gone, out _);
        _clineDiscovery[root] = (Environment.TickCount64 + ClineDiscoveryIntervalMs, sessions);
        return sessions;
    }

    /// <summary>The session folders of the store.</summary>
    private static IEnumerable<string> ClineSessionDirs(string root)
    {
        string[] dirs;
        try { dirs = Directory.GetDirectories(root); }
        catch (IOException) { yield break; }
        catch (UnauthorizedAccessException) { yield break; }
        foreach (var dir in dirs) yield return dir;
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

    /// <summary>Forget every Cline session that was read, when the Cline switch is turned off.</summary>
    internal void ClearClineCache()
    {
        _clineParsed.Clear();
        _clineDiscovery.Clear();
    }

    /// <summary>True while the record of this file is still cached (for tests).</summary>
    internal bool HasCachedClineRecord(string file) => _clineParsed.ContainsKey(new FileInfo(file).FullName);

    /// <summary>True while this store is still in the discovery cache (for tests).</summary>
    internal bool HasClineDiscovery(string root) => _clineDiscovery.ContainsKey(root);

    /// <summary>
    /// The record of a session, read again only when its file changed: the pass runs every 2 seconds and the record of
    /// every session would be read each time. The write time comes from the record's own file, not from the walk of
    /// the store: that walk is cached for 30 seconds, and a session written to a moment ago must not look half a
    /// minute old.
    /// </summary>
    private ClineParsed? ClineParse(FileInfo info, bool titles)
    {
        var file = info.FullName;
        string stamp;
        DateTime updated;
        try
        {
            if (!info.Exists) return null;
            updated = info.LastWriteTimeUtc;
            stamp = updated.Ticks.ToString(CultureInfo.InvariantCulture)
                + ":" + info.Length.ToString(CultureInfo.InvariantCulture);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }

        if (_clineParsed.TryGetValue(file, out var cached) && cached.Stamp == stamp && cached.Titles == titles)
            return cached.Parsed;

        ClineParsed? parsed = null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var root = doc.RootElement;
            if (ClineTime(root, "started_at") is { } started)
            {
                var usage = ClineProp(root, "metadata") is { } meta ? ClineProp(meta, "usage") : null;
                parsed = new ClineParsed(
                    ClineStr(root, "session_id") ?? "",
                    ClineStr(root, "cwd") ?? "",
                    ClineStr(root, "model"),
                    started,
                    ClineNum(root, "pid") is { } pid ? (int)pid : null,
                    ClineNum(usage, "inputTokens"),
                    ClineNum(usage, "outputTokens"),
                    ClineNum(usage, "cacheReadTokens"),
                    titles ? ClineTitle(root) : null,
                    (ClineStr(root, "status") ?? "").Trim().ToLowerInvariant(),
                    updated);
            }
        }
        catch (JsonException) { return null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }

        if (parsed is not null) _clineParsed[file] = (stamp, titles, parsed);
        return parsed;
    }

    private AgentSession? ClineSession(string id, FileInfo info, bool titles, long now, Func<int, bool> alive)
    {
        var parsed = ClineParse(info, titles);
        if (parsed is null) return null;

        var sessionId = string.IsNullOrWhiteSpace(parsed.SessionId) ? id : parsed.SessionId;
        // when the record was written last, as the record's own file says: the walk of the store is cached and would
        // make the row and the busy check lag behind by up to 30 seconds
        var last = new DateTimeOffset(DateTime.SpecifyKind(parsed.Updated, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        // The record keeps saying "running" after Cline was killed: the process itself tells whether it still runs.
        var running = parsed.Pid is not { } pid || alive(pid);
        var status = ClineStatus(parsed.Status, now - last < (long)ClineBusyWindow.TotalMilliseconds, running);
        var name = ClineName(parsed.Cwd, sessionId);
        // Without a title of its own the row shows the short name (the folder and the short id): the working directory
        // alone tells two sessions of the same folder apart by nothing.
        var project = parsed.Title is null ? name : parsed.Cwd;

        return new AgentSession(
            Id: "cline:" + sessionId,
            Tool: "cline",
            Name: name,
            Project: project,
            Status: status,
            WaitingFor: null,
            Since: last,
            StartedAt: parsed.Started,
            Pid: running ? parsed.Pid : null,
            Model: parsed.Model,
            TotalTokens: ClineTotal(parsed.Input, parsed.Output),
            InputTokens: parsed.Input,
            OutputTokens: parsed.Output,
            CachedInputTokens: parsed.Cached,
            Title: parsed.Title,
            UntitledName: name);
    }

    /// <summary>
    /// The status of the session: the one Cline wrote, else what the times say. Cline writes idle, starting,
    /// running, pending, stopping, completed, cancelled, failed and error. A session whose process is gone is not busy:
    /// the record keeps its last status, but nothing runs any more.
    /// </summary>
    private static string ClineStatus(string status, bool fresh, bool running)
    {
        return status switch
        {
            "running" or "starting" or "pending" => running ? "busy" : "idle",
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
    /// The title of the session: the one Cline wrote for it, and nothing else. The first question is never used for
    /// the row, so no prompt text can reach the phone; with no title the row keeps its short name.
    /// </summary>
    private static string? ClineTitle(JsonElement root)
    {
        // a title of only spaces is no title at all: the row keeps its short name
        if (ClineProp(root, "metadata") is { } meta && ClineStr(meta, "title") is { } title && !string.IsNullOrWhiteSpace(title))
            return ClineClean(title);
        return null;
    }

    private static string ClineClean(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length > ClineMaxTitle ? trimmed[..ClineMaxTitle].TrimEnd() + "\u2026" : trimmed;
    }

    /// <summary>The tokens of the session: what it sent, what it got back, and what it read from the cache.</summary>
    private static long? ClineTotal(long? input, long? output)
    {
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
