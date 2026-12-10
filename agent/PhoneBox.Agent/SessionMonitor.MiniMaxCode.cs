using System.Globalization;
using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

public sealed partial class SessionMonitor
{
    private const int MiniMaxCodeMaxSessions = 50;
    private const int MiniMaxCodeMaxTitle = 120;
    private static readonly TimeSpan MiniMaxCodeWindow = TimeSpan.FromHours(3);
    private static readonly TimeSpan MiniMaxCodeBusyWindow = TimeSpan.FromMinutes(3);
    // The tail of the message log is enough for the last timestamp; the file is read in pieces, never whole.
    private const int MiniMaxCodeTailBytes = 32 * 1024;
    // A record longer than this is not read whole: the tail of it is a piece, not a record.
    private const long MiniMaxCodeMaxRecordBytes = 1024 * 1024;

    /// <summary>
    /// Recent MiniMax Code sessions, from <paramref name="sessionsRoot"/> (or ~/.minimax/v2/sessions). Every session
    /// has a folder there, named after the day it was started, with the session's manifest, its model and its
    /// messages. Only the metadata is read: the messages are read for their timestamps, and the title MiniMax Code
    /// wrote for the session only while the titles are shared. Prompts, replies and tool arguments never leave the
    /// file, and the first question of a session is never read.
    /// </summary>
    internal IEnumerable<AgentSession> ReadMiniMaxCode(string? sessionsRoot = null, bool titles = false)
    {
        var root = sessionsRoot ?? Path.Combine(Home, ".minimax", "v2", "sessions");
        if (!Directory.Exists(root)) yield break;

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var cutoff = now - (long)MiniMaxCodeWindow.TotalMilliseconds;
        var cutoffTime = DateTimeOffset.FromUnixTimeMilliseconds(cutoff).UtcDateTime;
        // the folders are dated, so the days that are over are left alone: their files are not read at all
        var cutoffDay = DateOnly.FromDateTime(cutoffTime);

        var shown = new List<(string Dir, long Since)>();
        foreach (var dir in MiniMaxCodeSessionDirs(root, cutoffDay))
        {
            try
            {
                var since = MiniMaxCodeSince(dir, cutoffTime);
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

    /// <summary>
    /// The session folders under the dated folders (year/month/day). A day that is over is skipped before anything
    /// inside it is read: the pass runs every 2 seconds and the history of the tool would be walked each time.
    /// </summary>
    private static IEnumerable<string> MiniMaxCodeSessionDirs(string root, DateOnly cutoffDay)
    {
        foreach (var year in Directory.EnumerateDirectories(root))
        foreach (var month in Directory.EnumerateDirectories(year))
        foreach (var day in Directory.EnumerateDirectories(month))
        {
            var date = MiniMaxCodeDay(Path.GetFileName(year), Path.GetFileName(month), Path.GetFileName(day));
            if (date is { } d && d < cutoffDay) continue;
            foreach (var session in Directory.EnumerateDirectories(day))
            {
                if (File.Exists(Path.Combine(session, "manifest.json"))) yield return session;
            }
        }
    }

    /// <summary>The date of the year/month/day folders, or null when the names are not a date.</summary>
    private static DateOnly? MiniMaxCodeDay(string year, string month, string day)
    {
        if (int.TryParse(year, NumberStyles.None, CultureInfo.InvariantCulture, out var y)
            && int.TryParse(month, NumberStyles.None, CultureInfo.InvariantCulture, out var m)
            && int.TryParse(day, NumberStyles.None, CultureInfo.InvariantCulture, out var d)
            && y is >= 1 and <= 9999 && m is >= 1 and <= 12 && d is >= 1 and <= 31)
            return new DateOnly(y, m, d);
        return null;
    }

    /// <summary>When the session last said something: the last message's own timestamp, else the manifest's.</summary>
    private static long? MiniMaxCodeSince(string dir, DateTime cutoffTime)
    {
        var messages = Path.Combine(dir, "messages.jsonl");
        if (File.Exists(messages) && MiniMaxCodeFresh(messages, cutoffTime))
        {
            var line = MiniMaxCodeLastLine(messages);
            if (line is not null && MiniMaxCodeTimestamp(line) is { } stamp) return stamp;
        }
        var manifest = Path.Combine(dir, "manifest.json");
        if (!File.Exists(manifest) || !MiniMaxCodeFresh(manifest, cutoffTime)) return null;
        using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
        return MiniMaxCodeNum(doc.RootElement, "updatedAtMs") ?? MiniMaxCodeNum(doc.RootElement, "createdAtMs");
    }

    /// <summary>Whether the file itself is newer than the window: an older one is not read at all.</summary>
    private static bool MiniMaxCodeFresh(string path, DateTime cutoffTime)
    {
        try { return new FileInfo(path).LastWriteTimeUtc > cutoffTime; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private AgentSession? MiniMaxCodeSession(string dir, long since, bool titles, long now)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "manifest.json")));
        var root = doc.RootElement;
        var id = MiniMaxCodeStr(root, "sessionId") ?? Path.GetFileName(dir);
        var created = MiniMaxCodeNum(root, "createdAtMs") ?? since;
        var model = MiniMaxCodeModel(dir);

        var title = titles ? MiniMaxCodeTitle(root) : null;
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

    /// <summary>
    /// The title of the session: the one MiniMax Code wrote for it, in its manifest. Nothing else is used for the
    /// row: the first question of the session is never read, so no prompt text can reach the phone, and a session
    /// without a title of its own keeps its short name.
    /// </summary>
    private static string? MiniMaxCodeTitle(JsonElement manifest)
    {
        var title = MiniMaxCodeStr(manifest, "title") ?? MiniMaxCodeStr(manifest, "name");
        if (string.IsNullOrWhiteSpace(title)) return null;
        var trimmed = title.Trim();
        return trimmed.Length > MiniMaxCodeMaxTitle ? trimmed[..MiniMaxCodeMaxTitle].TrimEnd() + "\u2026" : trimmed;
    }

    /// <summary>The last complete line of the message log.</summary>
    private static string? MiniMaxCodeLastLine(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var length = fs.Length;
            var take = (int)Math.Min(length, MiniMaxCodeTailBytes);
            var start = length - take;
            var clipped = false;
            if (length > take)
            {
                // The tail starts in the middle of a record. That record is read from its own start, so a clipped piece
                // is never read as a whole record; a record longer than the cap is left alone.
                var from = MiniMaxCodeRecordStart(fs, start);
                if (from is { } at && length - at <= MiniMaxCodeMaxRecordBytes)
                {
                    start = at;
                    take = (int)(length - start);
                }
                else clipped = true;
            }
            fs.Seek(start, SeekOrigin.Begin);
            var buffer = new byte[take];
            fs.ReadExactly(buffer);
            var text = Encoding.UTF8.GetString(buffer);
            var lines = text.Split('\n');
            for (var i = lines.Length - 1; i >= (clipped ? 1 : 0); i--)
            {
                var line = lines[i].Trim();
                if (line.Length > 0 && line.EndsWith('}')) return line;
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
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

    /// <summary>Where the record that is cut at <paramref name="at"/> begins: the newline before it.</summary>
    private static long? MiniMaxCodeRecordStart(FileStream fs, long at)
    {
        const int chunk = 4096;
        var pos = at;
        var buffer = new byte[chunk];
        while (pos > 0)
        {
            var read = (int)Math.Min(chunk, pos);
            pos -= read;
            fs.Seek(pos, SeekOrigin.Begin);
            fs.ReadExactly(buffer.AsSpan(0, read));
            for (var i = read - 1; i >= 0; i--)
                if (buffer[i] == (byte)'\n') return pos + i + 1;
        }
        return 0; // the whole file is one record
    }

    private static JsonElement? MiniMaxCodeProp(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : null;

    private static string? MiniMaxCodeStr(JsonElement e, string name) =>
        MiniMaxCodeProp(e, name) is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;

    private static long? MiniMaxCodeNum(JsonElement e, string name) =>
        MiniMaxCodeProp(e, name) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt64(out var v) ? v : null;
}
