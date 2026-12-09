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

    /// <summary>One agent's metadata file, as zcode writes it.</summary>
    private void ZcodeAgent(string id, string agentId, string parent, string cwd, string description, string status,
        string created, string updated)
    {
        var path = Path.Combine(_root, "zcode", "agents", id, agentId, "metadata.json");
        var body = "{\"agentId\":" + JsonSerializer.Serialize(agentId)
            + ",\"parentSessionId\":" + JsonSerializer.Serialize(parent)
            + ",\"cwd\":" + JsonSerializer.Serialize(cwd)
            + ",\"description\":" + JsonSerializer.Serialize(description)
            + ",\"status\":" + JsonSerializer.Serialize(status)
            + ",\"createdAt\":" + JsonSerializer.Serialize(created)
            + ",\"updatedAt\":" + JsonSerializer.Serialize(updated)
            + ",\"totalTokens\":1234,\"usage\":{\"inputTokens\":1000,\"outputTokens\":234}}";
        Write(path, body);
    }

    /// <summary>One message line of the log, as MiniMax Code writes it.</summary>
    private static string MiniMaxLine(string role, string text, long timestamp) =>
        "{\"message_id\":\"m\",\"turn_id\":\"t\",\"message\":{\"role\":\"" + role + "\",\"content\":[{\"type\":\"text\",\"text\":"
            + JsonSerializer.Serialize(text) + "}],\"timestamp\":" + timestamp + "}}";

    private string MiniMaxSessionDir() =>
        Path.Combine(_root, "minimax", "v2", "sessions", "2026", "12", "04", "07-38-50-050-session_abc");

    [Fact]
    public void AZcodeSessionReportsItsProjectStatusAndTokens()
    {
        var now = DateTimeOffset.UtcNow;
        var created = now.AddMinutes(-20).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var updated = now.AddMinutes(-19).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        ZcodeAgent("sess_abcdef", "agent_1", "sess_abcdef", "/work/phonebox", "Fix the widget", "completed", created, updated);

        var session = Assert.Single(_monitor.ReadZcode(Path.Combine(_root, "zcode", "agents")));
        Assert.Equal("zcode:sess_abcdef", session.Id);
        Assert.Equal("zcode", session.Tool);
        Assert.Equal("/work/phonebox", session.Project);
        Assert.Equal("idle", session.Status); // the agent finished
        Assert.Equal(1234, session.TotalTokens);
        Assert.Equal(1000, session.InputTokens);
        Assert.Equal(234, session.OutputTokens);
        Assert.Null(session.Title); // the titles are not shared yet
        Assert.Equal(now.AddMinutes(-19).ToUnixTimeMilliseconds(), session.Since);
        Assert.Equal(now.AddMinutes(-20).ToUnixTimeMilliseconds(), session.StartedAt);
    }

    [Fact]
    public void AZcodeTitleIsOnlyReadWhileItIsShared()
    {
        var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        ZcodeAgent("sess_abcdef", "agent_1", "sess_abcdef", "/work/phonebox", "Fix the widget", "completed", now, now);

        var shared = Assert.Single(_monitor.ReadZcode(Path.Combine(_root, "zcode", "agents"), titles: true));
        Assert.Equal("Fix the widget", shared.Title);

        var hidden = Assert.Single(_monitor.ReadZcode(Path.Combine(_root, "zcode", "agents"), titles: false));
        Assert.Null(hidden.Title);
        Assert.Equal("phonebox-abcdef", hidden.Name);
    }

    [Fact]
    public void ASubagentIsNotASessionOfItsOwn()
    {
        var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        ZcodeAgent("sess_abcdef", "agent_1", "sess_abcdef", "/work/phonebox", "Main", "completed", now, now);
        ZcodeAgent("sess_abcdef", "agent_2", "sess_other", "/work/phonebox", "Subagent", "completed", now, now);

        var session = Assert.Single(_monitor.ReadZcode(Path.Combine(_root, "zcode", "agents")));
        Assert.Equal("zcode:sess_abcdef", session.Id);
    }

    [Fact]
    public void ASessionFolderWithoutItsOwnAgentIsNoSession()
    {
        var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        ZcodeAgent("sess_abcdef", "agent_1", "sess_other", "/work/phonebox", "Subagent", "completed", now, now);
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

        var session = Assert.Single(_monitor.ReadMiniMaxCode(Path.Combine(_root, "minimax", "v2", "sessions")));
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
            "{\"sessionId\":\"mvs_abc\",\"createdAtMs\":" + (now - 600_000) + ",\"updatedAtMs\":" + now + "}");
        Write(Path.Combine(dir, "messages.jsonl"), MiniMaxLine("user", "Fix the widget", now - 600_000) + NL + MiniMaxLine("assistant", "Done", now));

        var shared = Assert.Single(_monitor.ReadMiniMaxCode(Path.Combine(_root, "minimax", "v2", "sessions"), titles: true));
        Assert.Equal("Fix the widget", shared.Title);

        var hidden = Assert.Single(_monitor.ReadMiniMaxCode(Path.Combine(_root, "minimax", "v2", "sessions"), titles: false));
        Assert.Null(hidden.Title);
        Assert.Equal("mvs_ab", hidden.Name);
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