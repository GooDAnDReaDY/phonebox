using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace PhoneBox.Agent;

public sealed partial class SessionMonitor
{
    private const int CommandCodeMaxSessions = 50;
    private const int CommandCodeMaxTitle = 120;
    /// <summary>How often the store is walked again: the pass runs every 2 seconds, the folders rarely change.</summary>
    private const int CommandCodeDiscoveryIntervalMs = 30_000;
    private static readonly TimeSpan CommandCodeWindow = TimeSpan.FromHours(3);
    private static readonly TimeSpan CommandCodeBusyWindow = TimeSpan.FromMinutes(3);

    // per root: when it is scanned again, and the transcripts it holds
    private readonly ConcurrentDictionary<string, (long Next, (string Id, string Transcript)[] Sessions)> _commandCodeDiscovery = new(StringComparer.Ordinal);

    /// <summary>
    /// Recent Command Code sessions, from <paramref name="projectsRoot"/> (or ~/.commandcode/projects). One folder per
    /// working directory, and in it one file per session: the transcript (id.jsonl, whose first line holds the session id,
    /// the time it started and the working directory) and the session's own metadata (id.meta.json, with the title Command
    /// Code wrote for it). Only the first line of the transcript is read: prompts, replies and tool arguments stay in the
    /// file, and the first question of the session is never used for the row.
    /// </summary>
    internal IEnumerable<AgentSession> ReadCommandCode(string? projectsRoot = null, bool titles = false)
    {
        var root = projectsRoot ?? Path.Combine(Home, ".commandcode", "projects");
        if (!Directory.Exists(root)) yield break;

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var cutoff = now - (long)CommandCodeWindow.TotalMilliseconds;
        var cutoffTime = DateTimeOffset.FromUnixTimeMilliseconds(cutoff).UtcDateTime;

        // The transcript's own write time is read on every pass, not taken from the walk's cache: a session that is
        // resumed appends to its transcript, and the cached time would keep the row idle for up to 30 seconds.
        var fresh = new List<(string Id, string Transcript, DateTime Updated)>();
        foreach (var (id, transcript) in CommandCodeDiscover(root))
        {
            try
            {
                var info = new FileInfo(transcript);
                if (!info.Exists || info.LastWriteTimeUtc <= cutoffTime) continue;
                fresh.Add((id, transcript, info.LastWriteTimeUtc));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        foreach (var (id, transcript, updated) in fresh.OrderByDescending(x => x.Updated).Take(CommandCodeMaxSessions))
        {
            AgentSession? session = null;
            try { session = CommandCodeSession(id, transcript, updated, titles, now); }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                log.LogDebug("command code sessions: {Msg}", ex.Message);
            }
            if (session is not null) yield return session;
        }
    }

    /// <summary>
    /// The transcripts of the store, found again at most every 30 seconds. The pass runs every 2 seconds and would
    /// otherwise walk every folder of the store each time. Only the paths are kept: the write time of a transcript is
    /// read on every pass, so a session resumed in between is not idle until the next walk.
    /// </summary>
    private (string Id, string Transcript)[] CommandCodeDiscover(string root)
    {
        if (_commandCodeDiscovery.TryGetValue(root, out var cached) && Environment.TickCount64 < cached.Next) return cached.Sessions;

        var found = new List<(string Id, string Transcript)>();
        string[] dirs;
        try { dirs = Directory.GetDirectories(root); }
        catch (IOException) { dirs = []; }
        catch (UnauthorizedAccessException) { dirs = []; }
        foreach (var dir in dirs)
        {
            string[] files;
            try { files = Directory.GetFiles(dir, "*.jsonl"); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (var file in files)
            {
                // the turns file sits next to the transcript and is not a session of its own
                if (file.EndsWith(".checkpoints.jsonl", StringComparison.OrdinalIgnoreCase)) continue;
                found.Add((Path.GetFileNameWithoutExtension(file), file));
            }
        }

        var sessions = found.ToArray();
        _commandCodeDiscovery[root] = (Environment.TickCount64 + CommandCodeDiscoveryIntervalMs, sessions);
        return sessions;
    }

    private AgentSession? CommandCodeSession(string id, string transcript, DateTime updated, bool titles, long now)
    {
        using var reader = new StreamReader(new FileStream(transcript, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        var header = reader.ReadLine();
        if (string.IsNullOrWhiteSpace(header)) return null;
        using var doc = JsonDocument.Parse(header);
        var root = doc.RootElement;
        if (CommandCodeStr(root, "type") is not "session") return null;

        var sessionId = CommandCodeStr(root, "id") ?? id;
        var cwd = CommandCodeStr(root, "cwd") ?? "";
        var started = CommandCodeTime(root, "timestamp");
        if (started is null) return null;

        var last = new DateTimeOffset(DateTime.SpecifyKind(updated, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        var busy = now - last < (long)CommandCodeBusyWindow.TotalMilliseconds;
        var name = CommandCodeName(cwd, sessionId);
        var title = titles ? CommandCodeTitle(transcript) : null;
        // Without a title of its own the row shows the short name (the folder and the short id): the working directory
        // alone tells two sessions of the same folder apart by nothing.
        var project = title is null ? name : cwd;

        return new AgentSession(
            Id: "commandcode:" + sessionId,
            Tool: "commandcode",
            Name: name,
            Project: project,
            Status: busy ? "busy" : "idle",
            WaitingFor: null,
            Since: last,
            StartedAt: started.Value,
            Title: title,
            UntitledName: name);
    }

    /// <summary>
    /// The title of the session: the one Command Code wrote for it, and nothing else. The first question of its turns
    /// file is never used for the row, so no prompt text can reach the phone; with no title the row shows its short name.
    /// </summary>
    private static string? CommandCodeTitle(string transcript)
    {
        var id = Path.GetFileNameWithoutExtension(transcript);
        var folder = Path.GetDirectoryName(transcript) ?? "";
        var meta = Path.Combine(folder, id + ".meta.json");
        if (!File.Exists(meta)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(meta));
            if (CommandCodeStr(doc.RootElement, "title") is { Length: > 0 } title) return CommandCodeClean(title);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>Forget every Command Code session that was read, when the Command Code switch is turned off.</summary>
    internal void ClearCommandCodeCache()
    {
        _commandCodeDiscovery.Clear();
    }

    /// <summary>The row's name without a shared title: the project folder and a short session id, as the other tools do it.</summary>
    private static string CommandCodeName(string cwd, string id)
    {
        var folder = string.IsNullOrWhiteSpace(cwd) ? "" : Path.GetFileName(cwd.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) + "-";
        var shortId = id.Length > 6 ? id[..6] : id;
        return folder + shortId;
    }

    private static string CommandCodeClean(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length > CommandCodeMaxTitle ? trimmed[..CommandCodeMaxTitle].TrimEnd() + "\u2026" : trimmed;
    }

    private static string? CommandCodeStr(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>An ISO timestamp (with or without a fraction) as milliseconds since the epoch.</summary>
    private static long? CommandCodeTime(JsonElement e, string name)
    {
        var value = CommandCodeStr(e, name);
        if (string.IsNullOrWhiteSpace(value)) return null;
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d)
            ? d.ToUnixTimeMilliseconds() : null;
    }
}
