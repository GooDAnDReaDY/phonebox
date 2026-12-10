using System.Globalization;
using System.Text.Json;

namespace PhoneBox.Agent;

public sealed partial class SessionMonitor
{
    private const int CommandCodeMaxSessions = 50;
    private const int CommandCodeMaxTitle = 120;
    private static readonly TimeSpan CommandCodeWindow = TimeSpan.FromHours(3);
    private static readonly TimeSpan CommandCodeBusyWindow = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Recent Command Code sessions, from <paramref name="projectsRoot"/> (or ~/.commandcode/projects). One folder per
    /// working directory, and in it one file per session: the transcript (id.jsonl, whose first line holds the session id,
    /// the time it started and the working directory), the session's own metadata (id.meta.json, with the title Command
    /// Code wrote for it) and its turns (id.checkpoints.jsonl, whose first line holds the first question). Only the first
    /// line of the transcript and of the turns are read: prompts, replies and tool arguments stay in the file.
    /// </summary>
    internal IEnumerable<AgentSession> ReadCommandCode(string? projectsRoot = null, bool titles = false)
    {
        var root = projectsRoot ?? Path.Combine(Home, ".commandcode", "projects");
        if (!Directory.Exists(root)) yield break;

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var cutoff = now - (long)CommandCodeWindow.TotalMilliseconds;
        var cutoffTime = DateTimeOffset.FromUnixTimeMilliseconds(cutoff).UtcDateTime;

        var shown = new List<(string Id, string Transcript, DateTime Updated)>();
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir, "*.jsonl"); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (var file in files)
            {
                // the turns file sits next to the transcript and is not a session of its own
                if (file.EndsWith(".checkpoints.jsonl", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var info = new FileInfo(file);
                    if (!info.Exists || info.LastWriteTimeUtc <= cutoffTime) continue;
                    shown.Add((Path.GetFileNameWithoutExtension(file), file, info.LastWriteTimeUtc));
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        foreach (var (id, transcript, updated) in shown.OrderByDescending(x => x.Updated).Take(CommandCodeMaxSessions))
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

        return new AgentSession(
            Id: "commandcode:" + sessionId,
            Tool: "commandcode",
            Name: name,
            Project: cwd,
            Status: busy ? "busy" : "idle",
            WaitingFor: null,
            Since: last,
            StartedAt: started.Value,
            Title: titles ? CommandCodeTitle(transcript) : null,
            UntitledName: name);
    }

    /// <summary>
    /// The title of the session: the one Command Code wrote for it, else the first question of its turns file. Both are
    /// read only while the titles are shared.
    /// </summary>
    private static string? CommandCodeTitle(string transcript)
    {
        var id = Path.GetFileNameWithoutExtension(transcript);
        var folder = Path.GetDirectoryName(transcript) ?? "";
        var meta = Path.Combine(folder, id + ".meta.json");
        if (File.Exists(meta))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(meta));
                if (CommandCodeStr(doc.RootElement, "title") is { Length: > 0 } title) return CommandCodeClean(title);
            }
            catch (Exception ex) when (ex is IOException or JsonException) { }
        }

        var turns = Path.Combine(folder, id + ".checkpoints.jsonl");
        if (!File.Exists(turns)) return null;
        try
        {
            using var reader = new StreamReader(new FileStream(turns, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            var line = reader.ReadLine();
            if (string.IsNullOrWhiteSpace(line)) return null;
            using var doc = JsonDocument.Parse(line);
            return CommandCodeStr(doc.RootElement, "prompt") is { Length: > 0 } prompt ? CommandCodeClean(prompt) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException) { return null; }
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
