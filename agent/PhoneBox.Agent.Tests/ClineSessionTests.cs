using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>The Cline session reader, over the records the tool writes itself.</summary>
public sealed class ClineSessionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pb-cline-" + Guid.NewGuid());
    private readonly SessionMonitor _monitor = new(NullLogger<SessionMonitor>.Instance);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    /// <summary>One session's own record, as Cline writes it.</summary>
    private string Record(string id, string body)
    {
        var folder = Path.Combine(_root, "cline", "data", "sessions", id);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, id + ".json");
        File.WriteAllText(path, body);
        return path;
    }

    private string Body(string id, string cwd, string started, string status, string? title = null, string? prompt = null, int pid = 53952)
    {
        var meta = title is null
            ? "{}"
            : "{\"title\":" + JsonSerializer.Serialize(title) + ",\"usage\":{\"inputTokens\":1000,\"outputTokens\":234,\"cacheReadTokens\":56}}";
        return "{\"version\":1,\"session_id\":" + JsonSerializer.Serialize(id)
            + ",\"source\":\"desktop\",\"pid\":" + pid + ",\"started_at\":" + JsonSerializer.Serialize(started)
            + ",\"status\":" + JsonSerializer.Serialize(status)
            + ",\"interactive\":true,\"provider\":\"cline-pass\",\"model\":\"cline-pass/glm-5.3\""
            + ",\"cwd\":" + JsonSerializer.Serialize(cwd)
            + ",\"workspace_root\":" + JsonSerializer.Serialize(cwd)
            + (prompt is null ? "" : ",\"prompt\":" + JsonSerializer.Serialize(prompt))
            + ",\"metadata\":" + meta + "}";
    }

    private string SessionsRoot() => Path.Combine(_root, "cline", "data", "sessions");

    [Fact]
    public void ASessionReportsItsModelStatusAndTokens()
    {
        var now = DateTimeOffset.UtcNow;
        var started = now.AddMinutes(-20).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        Record("session_1796490241005_6bqec", Body("session_1796490241005_6bqec", "/work/phonebox", started, "running", "DSH Plugin Audit"));

        var session = Assert.Single(_monitor.ReadCline(SessionsRoot(), isAlive: _ => true));
        Assert.Equal("cline:session_1796490241005_6bqec", session.Id);
        Assert.Equal("cline", session.Tool);
        // without a title of its own the row shows the short name, so two sessions of one folder do not look alike
        Assert.Equal("phonebox-6bqec", session.Project);
        Assert.Equal("busy", session.Status); // Cline says it is running, and the process is there
        Assert.Equal("cline-pass/glm-5.3", session.Model);
        Assert.Equal(53952, session.Pid);
        Assert.Equal(1234, session.TotalTokens);
        Assert.Equal(1000, session.InputTokens);
        Assert.Equal(234, session.OutputTokens);
        Assert.Equal(56, session.CachedInputTokens);
        Assert.Equal(now.AddMinutes(-20).ToUnixTimeMilliseconds(), session.StartedAt);
        Assert.Equal("phonebox-6bqec", session.Name);
    }

    [Fact]
    public void ASessionWhoseProcessIsGoneIsNotBusy()
    {
        var now = DateTimeOffset.UtcNow;
        var started = now.AddMinutes(-20).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        Record("session_1796490241005_6bqec", Body("session_1796490241005_6bqec", "/work/phonebox", started, "running"));

        // Cline was killed: the record still says "running", but no process is there
        var session = Assert.Single(_monitor.ReadCline(SessionsRoot(), isAlive: _ => false));
        Assert.Equal("idle", session.Status);
        Assert.Null(session.Pid);
    }

    [Fact]
    public void ATitleIsOnlyReadWhileItIsShared()
    {
        var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        Record("session_1796490241005_6bqec", Body("session_1796490241005_6bqec", "/work/phonebox", now, "idle", "DSH Plugin Audit"));

        var shared = Assert.Single(_monitor.ReadCline(SessionsRoot(), titles: true));
        Assert.Equal("DSH Plugin Audit", shared.Title);
        Assert.Equal("/work/phonebox", shared.Project); // the working directory goes under the title

        var hidden = Assert.Single(_monitor.ReadCline(SessionsRoot(), titles: false));
        Assert.Null(hidden.Title);
        Assert.Equal("phonebox-6bqec", hidden.Name);
        Assert.Equal("phonebox-6bqec", hidden.Project);
    }

    [Fact]
    public void TheFirstQuestionIsNeverUsedForTheTitle()
    {
        var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        Record("session_1796490241005_6bqec",
            Body("session_1796490241005_6bqec", "/work/phonebox", now, "idle", null, "<user_input mode=\"act\">list the plugins</user_input>"));

        var session = Assert.Single(_monitor.ReadCline(SessionsRoot(), titles: true));
        Assert.Null(session.Title); // no title of its own: the row keeps its short name
        Assert.Equal("phonebox-6bqec", session.Name);
    }

    [Theory]
    [InlineData("completed", "completed")]
    [InlineData("failed", "failed")]
    [InlineData("cancelled", "stopped")]
    [InlineData("idle", "idle")]
    public void TheStatusClineWroteIsTheStatusOfTheRow(string cline, string row)
    {
        var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        Record("session_1796490241005_6bqec", Body("session_1796490241005_6bqec", "/work/phonebox", now, cline));

        var session = Assert.Single(_monitor.ReadCline(SessionsRoot()));
        Assert.Equal(row, session.Status);
    }

    [Fact]
    public void TheStoreIsWalkedAgainOnlyEveryThirtySeconds()
    {
        var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        Record("session_1796490241005_6bqec", Body("session_1796490241005_6bqec", "/work/phonebox", now, "idle"));
        Assert.Single(_monitor.ReadCline(SessionsRoot()));

        // The pass runs every 2 seconds and would walk the whole store each time: the walk is cached for 30 seconds,
        // so a session started in between shows up with the next walk.
        Record("session_1796490242005_7abcd", Body("session_1796490242005_7abcd", "/work/other", now, "idle"));
        Assert.Single(_monitor.ReadCline(SessionsRoot()));
    }

    [Fact]
    public void BothSwitchesAreOffByDefault()
    {
        var config = new AgentConfig();
        Assert.False(config.Cline.Sessions);
        Assert.False(config.Cline.ShareSessionTitles);
    }
}
