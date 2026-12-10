using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>The Command Code session reader, over the folders the tool writes itself.</summary>
public sealed class CommandCodeSessionTests : IDisposable
{
    private const string NL = "\n";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pb-commandcode-" + Guid.NewGuid());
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

    /// <summary>One session's transcript, as Command Code writes it: the first line holds the session itself.</summary>
    private string Transcript(string id, string cwd, string timestamp)
    {
        var folder = Path.Combine(_root, "commandcode", "projects", "work");
        var path = Path.Combine(folder, id + ".jsonl");
        Write(path, "{\"type\":\"session\",\"version\":3,\"id\":" + JsonSerializer.Serialize(id)
            + ",\"timestamp\":" + JsonSerializer.Serialize(timestamp)
            + ",\"cwd\":" + JsonSerializer.Serialize(cwd) + "}" + NL);
        return path;
    }

    [Fact]
    public void ASessionReportsItsProjectStatusAndTimes()
    {
        var now = DateTimeOffset.UtcNow;
        var started = now.AddMinutes(-20).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        Transcript("51b466ee-9e53-4d43-bf8a-98c094de2341", "/work/phonebox", started);

        var session = Assert.Single(_monitor.ReadCommandCode(Path.Combine(_root, "commandcode", "projects")));
        Assert.Equal("commandcode:51b466ee-9e53-4d43-bf8a-98c094de2341", session.Id);
        Assert.Equal("commandcode", session.Tool);
        Assert.Equal("/work/phonebox", session.Project);
        Assert.Equal("busy", session.Status); // the transcript was just written
        Assert.Equal(now.AddMinutes(-20).ToUnixTimeMilliseconds(), session.StartedAt);
        Assert.Null(session.Title); // the titles are not shared yet
        Assert.Equal("phonebox-51b466", session.Name);
    }

    [Fact]
    public void ATitleIsOnlyReadWhileItIsShared()
    {
        var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var path = Transcript("51b466ee-9e53-4d43-bf8a-98c094de2341", "/work/phonebox", now);
        Write(Path.Combine(Path.GetDirectoryName(path)!, "51b466ee-9e53-4d43-bf8a-98c094de2341.meta.json"),
            "{\"title\":\"DSH Plugin Audit\"}");

        var shared = Assert.Single(_monitor.ReadCommandCode(Path.Combine(_root, "commandcode", "projects"), titles: true));
        Assert.Equal("DSH Plugin Audit", shared.Title);

        var hidden = Assert.Single(_monitor.ReadCommandCode(Path.Combine(_root, "commandcode", "projects"), titles: false));
        Assert.Null(hidden.Title);
        Assert.Equal("phonebox-51b466", hidden.Name);
    }

    [Fact]
    public void TheFirstQuestionIsTheTitleWhenTheSessionWroteNone()
    {
        var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var path = Transcript("51b466ee-9e53-4d43-bf8a-98c094de2341", "/work/phonebox", now);
        Write(Path.Combine(Path.GetDirectoryName(path)!, "51b466ee-9e53-4d43-bf8a-98c094de2341.checkpoints.jsonl"),
            "{\"id\":\"t\",\"turnNumber\":1,\"prompt\":\"list the plugins\",\"messageCount\":0}" + NL);

        var session = Assert.Single(_monitor.ReadCommandCode(Path.Combine(_root, "commandcode", "projects"), titles: true));
        Assert.Equal("list the plugins", session.Title);
    }

    [Fact]
    public void TheTurnsFileIsNoSessionOfItsOwn()
    {
        var folder = Path.Combine(_root, "commandcode", "projects", "work");
        Write(Path.Combine(folder, "51b466ee-9e53-4d43-bf8a-98c094de2341.checkpoints.jsonl"),
            "{\"id\":\"t\",\"turnNumber\":1,\"prompt\":\"list the plugins\",\"messageCount\":0}" + NL);

        Assert.Empty(_monitor.ReadCommandCode(Path.Combine(_root, "commandcode", "projects"), titles: true));
    }

    [Fact]
    public void ASessionOlderThanTheWindowIsNotShown()
    {
        var old = DateTimeOffset.UtcNow.AddHours(-5).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var path = Transcript("51b466ee-9e53-4d43-bf8a-98c094de2341", "/work/phonebox", old);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-5));

        Assert.Empty(_monitor.ReadCommandCode(Path.Combine(_root, "commandcode", "projects")));
    }

    [Fact]
    public void BothSwitchesAreOffByDefault()
    {
        var config = new AgentConfig();
        Assert.False(config.CommandCode.Sessions);
        Assert.False(config.CommandCode.ShareSessionTitles);
    }
}
