using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>The zcode and MiniMax Code session readers, over the folders the tools write themselves.</summary>
public sealed class ZcodeAndMiniMaxCodeSessionTests : IDisposable
{
    private const string NL = "\n";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pb-zcode-minimax-" + Guid.NewGuid());
    private readonly SessionMonitor _monitor = new(NullLogger<SessionMonitor>.Instance);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static void Write(string path, string body)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, body);
    }

    /// <summary>
    /// One agent's metadata file, as zcode writes it: the agent's own description, and the prompt of the task beside
    /// it. The prompt is never read.
    /// </summary>
    private void ZcodeAgent(string id, string agentId, string parent, string cwd, string description, string status,
        string created, string updated, bool old = false)
    {
        var path = Path.Combine(_root, "zcode", "agents", id, agentId, "metadata.json");
        var body = "{\"agentId\":" + JsonSerializer.Serialize(agentId)
            + ",\"parentSessionId\":" + JsonSerializer.Serialize(parent)
            + ",\"cwd\":" + JsonSerializer.Serialize(cwd)
            + ",\"description\":" + JsonSerializer.Serialize(description)
            + ",\"prompt\":\"PROMPT-MUST-NOT-APPEAR\""
            + ",\"status\":" + JsonSerializer.Serialize(status)
            + ",\"createdAt\":" + JsonSerializer.Serialize(created)
            + ",\"updatedAt\":" + JsonSerializer.Serialize(updated)
            + ",\"totalTokens\":1234,\"usage\":{\"inputTokens\":1000,\"outputTokens\":234}}";
        Write(path, body);
        // a file of hours ago: the write time is what the reader looks at
        if (old) File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-5));
    }

    /// <summary>One message line of the log, as MiniMax Code writes it.</summary>
    private static string MiniMaxLine(string role, string text, long timestamp) =>
        "{\"message_id\":\"m\",\"turn_id\":\"t\",\"message\":{\"role\":\"" + role + "\",\"content\":[{\"type\":\"text\",\"text\":"
            + JsonSerializer.Serialize(text) + "}],\"timestamp\":" + timestamp + "}}";

    // the session folders are dated: the session of today is the one that is shown
    private string MiniMaxSessionDir()
    {
        var today = DateTime.UtcNow;
        return Path.Combine(_root, "minimax", "v2", "sessions", today.ToString("yyyy"), today.ToString("MM"),
            today.ToString("dd"), "07-38-50-050-session_abc");
    }

    private string MiniMaxRoot() => Path.Combine(_root, "minimax", "v2", "sessions");

    [Fact]
    public void AZcodeSessionReportsItsProjectStatusAndTokens()
    {
        var now = DateTimeOffset.UtcNow;
        var created = now.AddMinutes(-20).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var updated = now.AddMinutes(-19).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        ZcodeAgent("sess_abcdef", "agent_1", "sess_abcdef", "/work/phonebox", "the widget review", "completed", created, updated);

        var session = Assert.Single(_monitor.ReadZcode(Path.Combine(_root, "zcode", "agents")));
        Assert.Equal("zcode:sess_abcdef", session.Id);
        Assert.Equal("zcode", session.Tool);
        Assert.Equal("idle", session.Status); // the agent finished
        Assert.Equal(1234, session.TotalTokens);
        Assert.Equal(1000, session.InputTokens);
        Assert.Equal(234, session.OutputTokens);
        Assert.Null(session.Title); // the titles are not shared yet
        Assert.Equal(now.AddMinutes(-19).ToUnixTimeMilliseconds(), session.Since);
        Assert.Equal(now.AddMinutes(-20).ToUnixTimeMilliseconds(), session.StartedAt);
        // without a title of its own the row shows the short name, so two sessions of one folder do not look alike
        Assert.Equal("phonebox-abcdef", session.Name);
        Assert.Equal("phonebox-abcdef", session.Project);
    }

    [Fact]
    public void AZcodeTitleIsOnlyReadWhileItIsShared()
    {
        var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        ZcodeAgent("sess_abcdef", "agent_1", "sess_abcdef", "/work/phonebox", "the widget review", "completed", now, now);

        var shared = Assert.Single(_monitor.ReadZcode(Path.Combine(_root, "zcode", "agents"), titles: true));
        Assert.Equal("the widget review", shared.Title);
        // the prompt of the task is never the title
        Assert.DoesNotContain("PROMPT-MUST-NOT-APPEAR", shared.Title ?? "");
        Assert.Equal("/work/phonebox", shared.Project); // the working directory goes under the title

        var hidden = Assert.Single(_monitor.ReadZcode(Path.Combine(_root, "zcode", "agents"), titles: false));
        Assert.Null(hidden.Title);
        Assert.Equal("phonebox-abcdef", hidden.Name);
        Assert.Equal("phonebox-abcdef", hidden.Project);
    }

    [Fact]
    public void ASubagentIsNotASessionOfItsOwn()
    {
        var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        ZcodeAgent("sess_abcdef", "agent_1", "sess_abcdef", "/work/phonebox", "the main agent", "completed", now, now);
        ZcodeAgent("sess_abcdef", "agent_2", "sess_other", "/work/phonebox", "the subagent", "completed", now, now);

        var session = Assert.Single(_monitor.ReadZcode(Path.Combine(_root, "zcode", "agents")));
        Assert.Equal("zcode:sess_abcdef", session.Id);
    }

    [Fact]
    public void ASessionFolderWithoutItsOwnAgentIsNoSession()
    {
        var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        ZcodeAgent("sess_abcdef", "agent_1", "sess_other", "/work/phonebox", "the subagent", "completed", now, now);
        Assert.Empty(_monitor.ReadZcode(Path.Combine(_root, "zcode", "agents")));
    }

    [Fact]
    public void ASessionWhoseMetadataIsOldIsNotShown()
    {
        var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        // the file is of hours ago: it is not read at all, so the session is not shown
        ZcodeAgent("sess_abcdef", "agent_1", "sess_abcdef", "/work/phonebox", "the widget review", "completed", now, now, old: true);

        Assert.Empty(_monitor.ReadZcode(Path.Combine(_root, "zcode", "agents")));
    }

    [Fact]
    public void AMiniMaxCodeSessionReportsItsModelAndTimes()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var dir = MiniMaxSessionDir();
        Write(Path.Combine(dir, "manifest.json"),
            "{\"schemaVersion\":1,\"sessionId\":\"mvs_abc\",\"createdAtMs\":" + (now - 600_000) + ",\"updatedAtMs\":" + now + "}");
        Write(Path.Combine(dir, "llm-call.json"),
            "{\"api\":\"anthropic-messages\",\"model\":\"MiniMax-M3.1-Flash\",\"provider\":\"minimax\"}");
        Write(Path.Combine(dir, "messages.jsonl"), MiniMaxLine("user", "Fix the widget", now - 600_000) + NL + MiniMaxLine("assistant", "Done", now));

        var session = Assert.Single(_monitor.ReadMiniMaxCode(MiniMaxRoot()));
        Assert.Equal("minimax-code:mvs_abc", session.Id);
        Assert.Equal("minimax-code", session.Tool);
        Assert.Equal("MiniMax-M3.1-Flash", session.Model);
        Assert.Equal("busy", session.Status); // it said something a moment ago
        Assert.Equal(now, session.Since);
        Assert.Equal(now - 600_000, session.StartedAt);
        Assert.Null(session.Title);
        Assert.Equal("MiniMax-M3.1-Flash-mvs_ab", session.Name);
    }

    [Fact]
    public void AMiniMaxCodeTitleIsOnlyReadWhileItIsShared()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var dir = MiniMaxSessionDir();
        Write(Path.Combine(dir, "manifest.json"),
            "{\"sessionId\":\"mvs_abc\",\"title\":\"Fix the widget\",\"createdAtMs\":" + (now - 600_000) + ",\"updatedAtMs\":" + now + "}");
        Write(Path.Combine(dir, "messages.jsonl"), MiniMaxLine("user", "Fix the widget", now - 600_000) + NL + MiniMaxLine("assistant", "Done", now));

        var shared = Assert.Single(_monitor.ReadMiniMaxCode(MiniMaxRoot(), titles: true));
        Assert.Equal("Fix the widget", shared.Title);

        var hidden = Assert.Single(_monitor.ReadMiniMaxCode(MiniMaxRoot(), titles: false));
        Assert.Null(hidden.Title);
        Assert.Equal("mvs_ab", hidden.Name);
    }

    [Fact]
    public void TheFirstQuestionIsNeverUsedForTheTitle()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var dir = MiniMaxSessionDir();
        Write(Path.Combine(dir, "manifest.json"),
            "{\"sessionId\":\"mvs_abc\",\"createdAtMs\":" + (now - 600_000) + ",\"updatedAtMs\":" + now + "}");
        Write(Path.Combine(dir, "messages.jsonl"), MiniMaxLine("user", "list the plugins", now - 600_000) + NL + MiniMaxLine("assistant", "Done", now));

        var session = Assert.Single(_monitor.ReadMiniMaxCode(MiniMaxRoot(), titles: true));
        Assert.Null(session.Title); // no title of its own: the row keeps its short name
        Assert.Equal("mvs_ab", session.Name);
    }

    [Fact]
    public void ASessionOfAnEarlierDayIsShownWhileItsOwnFilesAreFresh()
    {
        // a session that started five days ago and is still running: the day is over, the files are not
        var old = DateTime.UtcNow.AddDays(-5);
        var dir = Path.Combine(MiniMaxRoot(), old.ToString("yyyy"), old.ToString("MM"), old.ToString("dd"), "07-38-50-050-session_old");
        var stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Write(Path.Combine(dir, "manifest.json"), "{\"sessionId\":\"mvs_old\",\"createdAtMs\":" + (stamp - 600_000) + ",\"updatedAtMs\":" + stamp + "}");
        Write(Path.Combine(dir, "messages.jsonl"), MiniMaxLine("assistant", "Done", stamp) + NL);

        var session = Assert.Single(_monitor.ReadMiniMaxCode(MiniMaxRoot()));
        Assert.Equal("minimax-code:mvs_old", session.Id);
        Assert.Equal("busy", session.Status);
    }

    [Fact]
    public void ASessionWhoseFilesAreOldIsNotShown()
    {
        // a session of five days ago whose files are old too: nothing of it is read
        var old = DateTime.UtcNow.AddDays(-5);
        var dir = Path.Combine(MiniMaxRoot(), old.ToString("yyyy"), old.ToString("MM"), old.ToString("dd"), "07-38-50-050-session_old");
        var stamp = DateTimeOffset.UtcNow.AddDays(-4).ToUnixTimeMilliseconds();
        var manifest = Path.Combine(dir, "manifest.json");
        var messages = Path.Combine(dir, "messages.jsonl");
        Write(manifest, "{\"sessionId\":\"mvs_old\",\"createdAtMs\":" + stamp + ",\"updatedAtMs\":" + stamp + "}");
        Write(messages, MiniMaxLine("assistant", "Done", stamp) + NL);
        File.SetLastWriteTimeUtc(manifest, DateTime.UtcNow.AddDays(-5));
        File.SetLastWriteTimeUtc(messages, DateTime.UtcNow.AddDays(-5));

        Assert.Empty(_monitor.ReadMiniMaxCode(MiniMaxRoot()));
    }

    [Fact]
    public void ADayThatIsNotADateDoesNotHideTheOtherSessions()
    {
        // a folder like 2026/02/31: the name of the day is not read as a date, so it hides nothing
        var stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var broken = Path.Combine(MiniMaxRoot(), "2026", "02", "31", "07-38-50-050-session_broken");
        Write(Path.Combine(broken, "manifest.json"), "{\"sessionId\":\"mvs_broken\",\"createdAtMs\":" + stamp + ",\"updatedAtMs\":" + stamp + "}");
        var today = DateTime.UtcNow;
        var ok = Path.Combine(MiniMaxRoot(), today.ToString("yyyy"), today.ToString("MM"), today.ToString("dd"), "07-38-50-050-session_ok");
        Write(Path.Combine(ok, "manifest.json"), "{\"sessionId\":\"mvs_ok\",\"createdAtMs\":" + stamp + ",\"updatedAtMs\":" + stamp + "}");
        Write(Path.Combine(ok, "messages.jsonl"), MiniMaxLine("assistant", "Done", stamp) + NL);

        var sessions = _monitor.ReadMiniMaxCode(MiniMaxRoot()).ToList();
        Assert.Equal(2, sessions.Count);
        Assert.Contains(sessions, s => s.Id == "minimax-code:mvs_ok");
        Assert.Contains(sessions, s => s.Id == "minimax-code:mvs_broken");
    }

    [Fact]
    public void ARecordLongerThanTheTailIsReadFromItsOwnStart()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var dir = MiniMaxSessionDir();
        Write(Path.Combine(dir, "manifest.json"),
            "{\"sessionId\":\"mvs_abc\",\"createdAtMs\":" + (now - 600_000) + ",\"updatedAtMs\":" + (now - 600_000) + "}");
        // a record of 40 KiB: the tail of the log is a piece of it, so it is read from its own start
        var big = MiniMaxLine("assistant", new string('x', 40 * 1024), now);
        Write(Path.Combine(dir, "messages.jsonl"), MiniMaxLine("user", "Fix the widget", now - 600_000) + NL + big + NL);

        var session = Assert.Single(_monitor.ReadMiniMaxCode(MiniMaxRoot()));
        Assert.Equal(now, session.Since); // the time of the big record, not the manifest's
    }

    [Fact]
    public void AHandEditedNullSectionDoesNotBreakTheMonitor()
    {
        var path = Path.Combine(_root, "config.json");
        Directory.CreateDirectory(_root);
        File.WriteAllText(path, "{\"zcode\": null, \"minimaxCode\": null}");

        var config = new ConfigStore(path).Get();
        Assert.NotNull(config.Zcode);
        Assert.NotNull(config.MiniMaxCode);
        Assert.False(config.Zcode.Sessions);
        Assert.False(config.MiniMaxCode.Sessions);
    }

    [Fact]
    public void BothToolsAreOffByDefault()
    {
        var config = new AgentConfig();
        Assert.False(config.Zcode.Sessions);
        Assert.False(config.Zcode.ShareSessionTitles);
        Assert.False(config.MiniMaxCode.Sessions);
        Assert.False(config.MiniMaxCode.ShareSessionTitles);
    }
}
