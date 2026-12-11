using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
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

    private string ProjectsRoot() => Path.Combine(_root, "commandcode", "projects");

    /// <summary>The rule that denies the content of a file to everyone, so that nobody can read it.</summary>
    [SupportedOSPlatform("windows")]
    private static FileSystemAccessRule DenyRead() =>
        new(new SecurityIdentifier("S-1-1-0"), FileSystemRights.ReadData, AccessControlType.Deny);

    /// <summary>The metadata file made unreadable for this user, as a file another program holds open would be.</summary>
    private static void MakeUnreadable(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            // only the content is denied, so the file is still seen and only the read of the title fails
            var file = new FileInfo(path);
            var acl = file.GetAccessControl();
            acl.AddAccessRule(DenyRead());
            file.SetAccessControl(acl);
            return;
        }
        File.SetUnixFileMode(path, UnixFileMode.None);
    }

    /// <summary>The file readable again, so the test folder can be removed.</summary>
    private static void MakeReadable(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var file = new FileInfo(path);
            var acl = file.GetAccessControl();
            acl.RemoveAccessRule(DenyRead());
            file.SetAccessControl(acl);
            return;
        }
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Fact]
    public void ASessionReportsItsProjectStatusAndTimes()
    {
        var now = DateTimeOffset.UtcNow;
        var started = now.AddMinutes(-20).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        Transcript("51b466ee-9e53-4d43-bf8a-98c094de2341", "/work/phonebox", started);

        var session = Assert.Single(_monitor.ReadCommandCode(ProjectsRoot()));
        Assert.Equal("commandcode:51b466ee-9e53-4d43-bf8a-98c094de2341", session.Id);
        Assert.Equal("commandcode", session.Tool);
        Assert.Equal("busy", session.Status); // the transcript was just written
        Assert.Equal(now.AddMinutes(-20).ToUnixTimeMilliseconds(), session.StartedAt);
        Assert.Null(session.Title); // the titles are not shared yet
        Assert.Equal("phonebox-51b466", session.Name);
        // without a title the row shows the short name, so two sessions of one folder do not look alike
        Assert.Equal("phonebox-51b466", session.Project);
    }

    [Fact]
    public void ATitleIsOnlyReadWhileItIsShared()
    {
        var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var path = Transcript("51b466ee-9e53-4d43-bf8a-98c094de2341", "/work/phonebox", now);
        Write(Path.Combine(Path.GetDirectoryName(path)!, "51b466ee-9e53-4d43-bf8a-98c094de2341.meta.json"),
            "{\"title\":\"DSH Plugin Audit\"}");

        var shared = Assert.Single(_monitor.ReadCommandCode(ProjectsRoot(), titles: true));
        Assert.Equal("DSH Plugin Audit", shared.Title);
        Assert.Equal("/work/phonebox", shared.Project); // the working directory goes under the title

        var hidden = Assert.Single(_monitor.ReadCommandCode(ProjectsRoot(), titles: false));
        Assert.Null(hidden.Title);
        Assert.Equal("phonebox-51b466", hidden.Name);
        Assert.Equal("phonebox-51b466", hidden.Project);
    }

    [Fact]
    public void TheFirstQuestionIsNeverUsedForTheTitle()
    {
        var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var path = Transcript("51b466ee-9e53-4d43-bf8a-98c094de2341", "/work/phonebox", now);
        Write(Path.Combine(Path.GetDirectoryName(path)!, "51b466ee-9e53-4d43-bf8a-98c094de2341.checkpoints.jsonl"),
            "{\"id\":\"t\",\"turnNumber\":1,\"prompt\":\"list the plugins\",\"messageCount\":0}" + NL);

        var session = Assert.Single(_monitor.ReadCommandCode(ProjectsRoot(), titles: true));
        Assert.Null(session.Title); // no title of its own: the row keeps its short name
        Assert.Equal("phonebox-51b466", session.Name);
        Assert.Equal("phonebox-51b466", session.Project);
    }

    [Fact]
    public void TheTurnsFileIsNoSessionOfItsOwn()
    {
        var folder = Path.Combine(_root, "commandcode", "projects", "work");
        Write(Path.Combine(folder, "51b466ee-9e53-4d43-bf8a-98c094de2341.checkpoints.jsonl"),
            "{\"id\":\"t\",\"turnNumber\":1,\"prompt\":\"list the plugins\",\"messageCount\":0}" + NL);

        Assert.Empty(_monitor.ReadCommandCode(ProjectsRoot(), titles: true));
    }

    [Fact]
    public void ASessionOlderThanTheWindowIsNotShown()
    {
        var old = DateTimeOffset.UtcNow.AddHours(-5).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var path = Transcript("51b466ee-9e53-4d43-bf8a-98c094de2341", "/work/phonebox", old);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-5));

        Assert.Empty(_monitor.ReadCommandCode(ProjectsRoot()));
    }

    [Fact]
    public void TheStoreIsWalkedAgainOnlyEveryThirtySeconds()
    {
        var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        Transcript("51b466ee-9e53-4d43-bf8a-98c094de2341", "/work/phonebox", now);
        Assert.Single(_monitor.ReadCommandCode(ProjectsRoot()));

        // The pass runs every 2 seconds and would walk every folder each time: the walk is cached for 30 seconds,
        // so a session started in between shows up with the next walk.
        Transcript("61b466ee-9e53-4d43-bf8a-98c094de2342", "/work/phonebox", now);
        Assert.Single(_monitor.ReadCommandCode(ProjectsRoot()));
    }

    [Fact]
    public void TheTranscriptsOwnWriteTimeIsReadOnEveryPass()
    {
        var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var path = Transcript("51b466ee-9e53-4d43-bf8a-98c094de2341", "/work/phonebox", now);
        var first = Assert.Single(_monitor.ReadCommandCode(ProjectsRoot()));

        // The walk of the store is cached for 30 seconds, but the row follows the transcript itself: a session that
        // is resumed must not look idle until the next walk.
        var resumed = new DateTime(DateTime.UtcNow.AddMinutes(-1).Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, resumed);
        var second = Assert.Single(_monitor.ReadCommandCode(ProjectsRoot()));

        Assert.Equal(new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds(), second.Since);
        Assert.NotEqual(first.Since, second.Since);
        Assert.Equal("busy", second.Status); // the transcript was just written, so the session is running
    }

    [Fact]
    public void TurningTheSettingOffForgetsWhatWasRead()
    {
        var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        Transcript("51b466ee-9e53-4d43-bf8a-98c094de2341", "/work/phonebox", now);
        Assert.Single(_monitor.ReadCommandCode(ProjectsRoot()));

        // The switch is off: the store is not walked at all, so what was read is forgotten and the next walk sees a
        // session started in between at once.
        _monitor.ClearCommandCodeCache();
        Transcript("61b466ee-9e53-4d43-bf8a-98c094de2342", "/work/phonebox", now);
        Assert.Equal(2, _monitor.ReadCommandCode(ProjectsRoot()).Count());
    }

    [Fact]
    public void AnUnreadableMetadataFileDoesNotDropTheRow()
    {
        var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var path = Transcript("51b466ee-9e53-4d43-bf8a-98c094de2341", "/work/phonebox", now);
        var meta = Path.Combine(Path.GetDirectoryName(path)!, "51b466ee-9e53-4d43-bf8a-98c094de2341.meta.json");
        Write(meta, "{\"title\":\"DSH Plugin Audit\"}");
        MakeUnreadable(meta);
        try
        {
            var session = Assert.Single(_monitor.ReadCommandCode(ProjectsRoot(), titles: true));
            Assert.Null(session.Title); // the title cannot be read
            Assert.Equal("phonebox-51b466", session.Name); // but the row is still there
            Assert.Equal("phonebox-51b466", session.Project);
        }
        finally { MakeReadable(meta); }
    }

    [Fact]
    public void AHandEditedNullSectionDoesNotBreakTheMonitor()
    {
        var path = Path.Combine(_root, "config.json");
        Directory.CreateDirectory(_root);
        File.WriteAllText(path, "{\"commandCode\": null}");

        var config = new ConfigStore(path).Get();
        Assert.NotNull(config.CommandCode);
        Assert.False(config.CommandCode.Sessions);
    }

    [Fact]
    public void BothSwitchesAreOffByDefault()
    {
        var config = new AgentConfig();
        Assert.False(config.CommandCode.Sessions);
        Assert.False(config.CommandCode.ShareSessionTitles);
    }
}
