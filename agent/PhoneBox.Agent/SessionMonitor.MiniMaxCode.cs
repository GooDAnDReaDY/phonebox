using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

public sealed partial class SessionMonitor
{
    private const int MiniMaxCodeMaxSessions = 50;
    private static readonly TimeSpan MiniMaxCodeWindow = TimeSpan.FromHours(3);
    private static readonly TimeSpan MiniMaxCodeBusyWindow = TimeSpan.FromMinutes(3);
    // The tail of the message log is enough for the last timestamp, the head for the first question: the file is
    // read in pieces, never whole.
    private const int MiniMaxCodeTailBytes = 32 * 1024;
    private const int MiniMaxCodeHeadBytes = 64 * 1024;

    /// <summary>
    /// Recent MiniMax Code sessions, from <paramref name="sessionsRoot"/> (or ~/.minimax/v2/sessions). Every session
    /// has a folder there, named after the day it was started, with the session's manifest, its model and its
    /// messages. Only the metadata is read: the messages are read for their timestamps, and for the first question
    /// only while the titles are shared. Prompts, replies and tool arguments never leave the file.
    /// </summary>
    internal IEnumerable<AgentSession> ReadMiniMaxCode(string? sessionsRoot = null, bool titles = false)
    {
        var root = sessionsRoot ?? Path.Combine(Home, ".minimax", "v2", "sessions");
        if (!Directory.Exists(root)) yield break;

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var cutoff = now - (long)MiniMaxCodeWindow.TotalMilliseconds;

        var shown = new List<(string Dir, long Since)>();
        foreach (var dir in MiniMaxCodeSessionDirs(root))
        {
            try
            {
                var since = MiniMaxCodeSince(dir);
                if (since is null || since.Value < cutoff) continue;
                shown.Add((dir, since.Value));
            }
            catch (Exception ex) when (ex is IOException or JsonException) { }
        }

        foreach (var (dir, since) in shown.OrderByDescending(x => x.Since).Take(MiniMaxCodeMaxSessions))
        {
            AgentSession? session = null;
            try
            {
                session = MiniMaxCodeSession(dir, since, titles, now);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                log.LogDebug("minimax code sessions: {Msg}", ex.Message);
            }
            if (session is not null) yield return session;
        }
    }

    /// <summary>The session folders under the dated folders (year/month/day), newest first.</summary>
    private static IEnumerable<string> MiniMaxCodeSessionDirs(string root)
    {
        foreach (var year in Directory.EnumerateDirectories(root))
        foreach (var month in Directory.EnumerateDirectories(year))
        foreach (var day in Directory.EnumerateDirectories(month))
        foreach (var session in Directory.EnumerateDirectories(day))
        {
            if (File.Exists(Path.Combine(session, "manifest.json"))) yield return session;
        }
    }

    /// <summary>When the session last said something: the last message's own timestamp, else the manifest's.</summary>
    private static long? MiniMaxCodeSince(string dir)
    {
        var messages = Path.Combine(dir, "messages.jsonl");
        if (File.Exists(messages))
        {
            var line = MiniMaxCodeLastLine(messages);
            if (line is not null && MiniMaxCodeTimestamp(line) is { } stamp) return stamp;
        }
        var manifest = Path.Combine(dir, "manifest.json");
        if (!File.Exists(manifest)) return null;
        using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
        return MiniMaxCodeNum(doc.RootElement, "updatedAtMs") ?? MiniMaxCodeNum(doc.RootElement, "createdAtMs");
    }

    private AgentSession? MiniMaxCodeSession(string dir, long since, bool titles, long now)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "manifest.json")));
        var root = doc.RootElement;
        var id = MiniMaxCodeStr(root, "sessionId") ?? Path.GetFileName(dir);
        var created = MiniMaxCodeNum(root, "createdAtMs") ?? since;
        var model = MiniMaxCodeModel(dir);

        var title = titles ? MiniMaxCodeTitle(Path.Combine(dir, "messages.jsonl")) : null;
        var busy = now - since < (long)MiniMaxCodeBusyWindow.TotalMilliseconds;
        var name = MiniMaxCodeName(model, id);

        return new AgentSession(
            Id: "minimax-code:" + id,
            Tool: "minimax-code",
            Name: name,
            Project: "",
            Status: busy ? "busy" : "idle",
            WaitingFor: null,
            Since: since,
            StartedAt: created,
            Model: model,
            Title: title,
            UntitledName: name);
    }

    /// <summary>The model the session runs on, from the call it was made with.</summary>
    private static string? MiniMaxCodeModel(string dir)
    {
        var path = Path.Combine(dir, "llm-call.json");
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var model = MiniMaxCodeStr(doc.RootElement, "model");
            return string.IsNullOrWhiteSpace(model) ? null : model.Trim();
        }
        catch (Exception ex) when (ex is IOException or JsonException) { return null; }
    }

    /// <summary>The row's name without a shared title: the model and a short session id.</summary>
    private static string MiniMaxCodeName(string? model, string id)
    {
        var shortId = id.Length > 6 ? id[..6] : id;
        return string.IsNullOrWhiteSpace(model) ? shortId : model + "-" + shortId;
    }

    /// <summary>The first question of the session, as the title (only while the titles are shared).</summary>
    private static string? MiniMaxCodeTitle(string messagesPath)
    {
        if (!File.Exists(messagesPath)) return null;
        foreach (var line in MiniMaxCodeFirstLines(messagesPath))
        {
            if (MiniMaxCodeRole(line) is not "user") continue;
            var text = MiniMaxCodeText(line);
            if (string.IsNullOrWhiteSpace(text)) continue;
            text = text.Trim();
            return text.Length > 120 ? text[..120].TrimEnd() + "\u2026" : text;
        }
        return null;
    }

    /// <summary>The last complete line of the message log.</summary>
    private static string? MiniMaxCodeLastLine(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var length = fs.Length;
            var take = (int)Math.Min(length, MiniMaxCodeTailBytes);
            fs.Seek(length - take, SeekOrigin.Begin);
            var buffer = new byte[take];
            fs.ReadExactly(buffer);
            var text = Encoding.UTF8.GetString(buffer);
            var lines = text.Split('\n');
            for (var i = lines.Length - 1; i >= 0; i--)
            {
                var line = lines[i].Trim();
                if (line.Length > 0 && line.EndsWith('}')) return line;
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The first lines of the message log.</summary>
    private static List<string> MiniMaxCodeFirstLines(string path)
    {
        var found = new List<string>();
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var take = (int)Math.Min(fs.Length, MiniMaxCodeHeadBytes);
            var buffer = new byte[take];
            fs.ReadExactly(buffer);
            var text = Encoding.UTF8.GetString(buffer);
            var lines = text.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].Trim();
                if (line.Length > 0 && line.EndsWith('}')) found.Add(line);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return found;
    }

    /// <summary>The timestamp of a message line, in milliseconds.</summary>
    private static long? MiniMaxCodeTimestamp(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var message = MiniMaxCodeProp(doc.RootElement, "message");
            return message is { } m ? MiniMaxCodeNum(m, "timestamp") : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The role of a message line.</summary>
    private static string? MiniMaxCodeRole(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var message = MiniMaxCodeProp(doc.RootElement, "message");
            return message is { } m ? MiniMaxCodeStr(m, "role") : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The first text of a message line.</summary>
    private static string? MiniMaxCodeText(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var message = MiniMaxCodeProp(doc.RootElement, "message");
            if (message is not { } m) return null;
            var content = MiniMaxCodeProp(m, "content");
            if (content is not { ValueKind: JsonValueKind.Array } blocks) return MiniMaxCodeStr(m, "text");
            foreach (var block in blocks.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object) continue;
                var text = MiniMaxCodeStr(block, "text");
                if (!string.IsNullOrWhiteSpace(text)) return text;
            }
            return null;
        }
        catch (JsonException) { return null; }
    }

    private static JsonElement? MiniMaxCodeProp(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : null;

    private static string? MiniMaxCodeStr(JsonElement e, string name) =>
        MiniMaxCodeProp(e, name) is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;

    private static long? MiniMaxCodeNum(JsonElement e, string name) =>
        MiniMaxCodeProp(e, name) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt64(out var v) ? v : null;
}