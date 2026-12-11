using System.Globalization;
using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

public sealed partial class SessionMonitor
{
    private const int ZcodeMaxSessions = 50;
    private static readonly TimeSpan ZcodeWindow = TimeSpan.FromHours(3);
    private static readonly TimeSpan ZcodeBusyWindow = TimeSpan.FromMinutes(3);
    /// <summary>How long the metadata of a session is remembered: the pass runs every 2 seconds.</summary>
    private const long ZcodeDiscoveryMs = 30_000;

    private readonly Lock _zcodeGate = new();
    /// <summary>The metadata of every session folder, as it was found the last time.</summary>
    private Dictionary<string, string?>? _zcodeMeta;
    /// <summary>When the metadata was looked for the last time.</summary>
    private long _zcodeMetaAt;

    /// <summary>
    /// Recent zcode sessions, from <paramref name="agentsRoot"/> (or ~/.zcode/cli/agents). Every session has a folder
    /// there, and inside it one metadata.json per agent (the session's own agents and its subagents). The metadata
    /// holds the working directory, the agent's description, the times and the token counters. Only the metadata is
    /// read: prompts, replies and tool arguments stay in the file.
    /// </summary>
    internal IEnumerable<AgentSession> ReadZcode(string? agentsRoot = null, bool titles = false)
    {
        var root = agentsRoot ?? Path.Combine(Home, ".zcode", "cli", "agents");
        if (!Directory.Exists(root)) yield break;

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var cutoff = now - (long)ZcodeWindow.TotalMilliseconds;
        var cutoffTime = DateTimeOffset.FromUnixTimeMilliseconds(cutoff).UtcDateTime;

        var shown = new List<(string Id, string Path, DateTime Updated)>();
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            try
            {
                var meta = ZcodeMainMetadata(dir, cutoffTime, now);
                if (meta is null) continue;
                var f = new FileInfo(meta);
                if (!f.Exists || f.LastWriteTimeUtc <= cutoffTime) continue;
                shown.Add((Path.GetFileName(dir), meta, f.LastWriteTimeUtc));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        foreach (var (id, meta, _) in shown.OrderByDescending(x => x.Updated).Take(ZcodeMaxSessions))
        {
            AgentSession? session = null;
            try
            {
                session = ZcodeSession(id, meta, titles, now);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                log.LogDebug("zcode sessions: {Msg}", ex.Message);
            }
            if (session is not null) yield return session;
        }
    }

    /// <summary>
    /// The metadata of the session's own agent: the file whose parentSessionId is the folder's own name. The subagents
    /// of the session have their own files, with their own agent ids, and are not sessions of their own.
    /// <para>
    /// The files are remembered for a while: the pass runs every 2 seconds and the history of the tool would be walked
    /// each time. What is inside them is looked at every pass, so a session that is still running is seen at once.
    /// </para>
    /// </summary>
    private string? ZcodeMainMetadata(string sessionDir, DateTime cutoffTime, long now)
    {
        lock (_zcodeGate)
        {
            if (_zcodeMeta is not null && now - _zcodeMetaAt < ZcodeDiscoveryMs)
                return _zcodeMeta.TryGetValue(sessionDir, out var known) ? known : null;
            var found = ZcodeFindMainMetadata(sessionDir, cutoffTime);
            _zcodeMeta ??= new Dictionary<string, string?>(StringComparer.Ordinal);
            _zcodeMeta[sessionDir] = found;
            _zcodeMetaAt = now;
            return found;
        }
    }

    /// <summary>
    /// The file of the session's own agent, the newest one that is fresh. A file that is not fresh is not parsed at
    /// all: the write time is read first, so the history of the tool is not parsed every 2 seconds.
    /// </summary>
    private static string? ZcodeFindMainMetadata(string sessionDir, DateTime cutoffTime)
    {
        var name = Path.GetFileName(sessionDir);
        string? newest = null;
        var newestWrite = DateTime.MinValue;
        foreach (var file in Directory.EnumerateFiles(sessionDir, "metadata.json", SearchOption.AllDirectories))
        {
            try
            {
                var write = new FileInfo(file).LastWriteTimeUtc;
                if (write <= cutoffTime) continue; // an old file is not read at all
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                var parent = ZcodeStr(doc.RootElement, "parentSessionId");
                if (parent is not null && parent != name) continue; // a subagent, not the session itself
                if (newest is null || write > newestWrite)
                {
                    newest = file;
                    newestWrite = write;
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException) { }
            catch (UnauthorizedAccessException) { }
        }
        return newest;
    }

    private AgentSession? ZcodeSession(string id, string metaPath, bool titles, long now)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
        var root = doc.RootElement;
        var cwd = ZcodeStr(root, "cwd") ?? ZcodeStr(root, "workspaceRoot") ?? "";
        var created = ZcodeTime(root, "createdAt");
        var updated = ZcodeTime(root, "updatedAt") ?? ZcodeTime(root, "completedAt");
        if (updated is null || created is null) return null;

        var status = ZcodeStr(root, "status");
        var finished = status is "completed" or "failed" or "stopped" or "cancelled";
        var recent = now - updated.Value < (long)ZcodeBusyWindow.TotalMilliseconds;
        var busy = !finished && recent;

        var title = titles ? ZcodeStr(root, "description") : null;
        var name = ZcodeName(cwd, id);
        // Without a title of its own the row shows the short name (the folder and the short id): the working directory
        // alone tells two sessions of the same folder apart by nothing.
        var project = title is null ? name : cwd;
        var tokens = ZcodeNum(root, "totalTokens");
        var usage = ZcodeProp(root, "usage");
        var input = usage is { } u ? ZcodeNum(u, "inputTokens") : null;
        var output = usage is { } u2 ? ZcodeNum(u2, "outputTokens") : null;

        return new AgentSession(
            Id: "zcode:" + id,
            Tool: "zcode",
            Name: name,
            Project: project,
            Status: busy ? "busy" : "idle",
            WaitingFor: null,
            Since: updated.Value,
            StartedAt: created.Value,
            TotalTokens: tokens,
            InputTokens: input,
            OutputTokens: output,
            Title: title,
            UntitledName: name);
    }

    /// <summary>The row's name without a shared title: the project folder and a short session id, as the other tools do it.</summary>
    private static string ZcodeName(string cwd, string id)
    {
        var folder = string.IsNullOrWhiteSpace(cwd) ? "" : Path.GetFileName(cwd.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) + "-";
        var shortId = id.StartsWith("sess_", StringComparison.Ordinal) ? id[5..] : id.StartsWith("session_", StringComparison.Ordinal) ? id[7..] : id;
        return folder + (shortId.Length > 6 ? shortId[..6] : shortId);
    }

    private static JsonElement? ZcodeProp(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : null;

    private static string? ZcodeStr(JsonElement e, string name) =>
        ZcodeProp(e, name) is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;

    private static long? ZcodeNum(JsonElement e, string name) =>
        ZcodeProp(e, name) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt64(out var v) ? v : null;

    /// <summary>An ISO timestamp (with or without a fraction) as milliseconds since the epoch.</summary>
    private static long? ZcodeTime(JsonElement e, string name)
    {
        var value = ZcodeStr(e, name);
        if (string.IsNullOrWhiteSpace(value)) return null;
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d)
            ? d.ToUnixTimeMilliseconds() : null;
    }
}