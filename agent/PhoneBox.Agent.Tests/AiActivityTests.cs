using System.Text.Json;
using System.Text.Json.Nodes;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// What Claude Code is doing, for the Pet widget: each hook event becomes an activity (reading, searching, working,
/// testing, a test result, a failed tool), kept per session and put on that session's row in the "work" frame.
/// </summary>
[Collection("AiActivity")]
public sealed class AiActivityTests : IDisposable
{
    public AiActivityTests() => AiActivity.Clear();
    public void Dispose() => AiActivity.Clear();

    private static void Hook(string json, long now)
    {
        using var doc = JsonDocument.Parse(json);
        AiActivity.Record(doc.RootElement, now);
    }

    private static AgentSession Row(string id, string tool = "claude") => new(id, tool, "n", "p", "busy", null, 0, 0);

    [Theory]
    [InlineData("""{"hook_event_name":"PreToolUse","tool_name":"Read"}""", "reading")]
    [InlineData("""{"hook_event_name":"PreToolUse","tool_name":"WebFetch"}""", "searching")]
    [InlineData("""{"hook_event_name":"PreToolUse","tool_name":"Edit"}""", "working")]
    [InlineData("""{"hook_event_name":"PreToolUse","tool_name":"Bash","tool_input":{"command":"npm test"}}""", "testing")]
    [InlineData("""{"hook_event_name":"PostToolUse","tool_name":"Bash","tool_input":{"command":"pytest -q"},"tool_response":{"stdout":"3 passed"}}""", "tests_ok")]
    [InlineData("""{"hook_event_name":"PostToolUse","tool_name":"Bash","tool_input":{"command":"pytest -q"},"tool_response":{"stdout":"1 failed, 2 passed"}}""", "tests_fail")]
    [InlineData("""{"hook_event_name":"PostToolUse","tool_name":"Bash","tool_input":{"command":"dotnet test"},"tool_response":{"stdout":"Passed!  - Failed:     0, Passed:     3"}}""", "tests_ok")]
    [InlineData("""{"hook_event_name":"PostToolUse","tool_name":"Bash","tool_input":{"command":"dotnet test"},"tool_response":{"stdout":"Failed!  - Failed:     2, Passed:     3"}}""", "tests_fail")]
    [InlineData("""{"hook_event_name":"PostToolUse","tool_name":"Bash","tool_input":{"command":"cargo test"},"tool_response":{"stdout":"0 errors, 0 warnings, test result: ok"}}""", "tests_ok")]
    [InlineData("""{"hook_event_name":"PostToolUse","tool_name":"Bash","tool_input":{"command":"pytest"},"tool_response":{"stdout":"FAILED tests/test_a.py::test_x"}}""", "tests_fail")]
    [InlineData("""{"hook_event_name":"PostToolUse","tool_name":"Bash","tool_input":{"command":"pytest"},"tool_response":{"stdout":"tests that fail fast are skipped; 4 passed"}}""", "tests_ok")]
    [InlineData("""{"hook_event_name":"PostToolUse","tool_name":"Bash","tool_input":{"command":"pytest"},"tool_response":{"stdout":"collected 3 items\n1 failed, 2 passed"}}""", "tests_fail")]
    [InlineData("""{"hook_event_name":"PostToolUse","tool_name":"Bash","tool_input":{"command":"pytest"},"tool_response":{"stdout":"header\nFAILED tests/test_a.py::test_x"}}""", "tests_fail")]
    [InlineData("""{"hook_event_name":"PostToolUse","tool_name":"Bash","tool_input":{"command":"python -m unittest | tail -3"},"tool_response":{"stdout":"Ran 4 tests\n\nFAILED (failures=1)"}}""", "tests_fail")]
    [InlineData("""{"hook_event_name":"PostToolUse","tool_name":"Bash","tool_input":{"command":"python -m unittest"},"tool_response":{"stdout":"","stderr":"Ran 4 tests\n\nFAILED (errors=2)"}}""", "tests_fail")]
    [InlineData("""{"hook_event_name":"PostToolUse","tool_name":"Bash","tool_input":{"command":"python -m unittest"},"tool_response":{"stdout":"Ran 4 tests\n\nOK"}}""", "tests_ok")]
    [InlineData("""{"hook_event_name":"PostToolUseFailure","tool_name":"Edit"}""", "error")]
    [InlineData("""{"hook_event_name":"PostToolUse","tool_name":"Edit"}""", "thinking")]
    [InlineData("""{"hook_event_name":"UserPromptSubmit"}""", "thinking")]
    [InlineData("""{"hook_event_name":"Stop"}""", "done")]
    [InlineData("""{"hook_event_name":"SessionStart"}""", null)]
    public void Claude_hook_events_become_activities(string json, string? expected)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(expected, AiActivity.Decide(doc.RootElement));
    }

    [Fact]
    public void A_failure_early_in_a_long_output_is_still_a_failure()
    {
        var output = "3 failed, 9 passed\n" + new string('.', 50_000);
        var json = JsonSerializer.Serialize(new { hook_event_name = "PostToolUse", tool_name = "Bash",
            tool_input = new { command = "pytest" }, tool_response = new { stdout = output } });
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("tests_fail", AiActivity.Decide(doc.RootElement));
    }

    [Fact]
    public void The_activity_goes_on_its_own_sessions_row_only()
    {
        Hook("""{"hook_event_name":"PreToolUse","tool_name":"Read","session_id":"a"}""", 1000);
        var rows = AiActivity.Annotate([Row("claude:a"), Row("claude:b"), Row("codex:a", "codex")], 2000);
        Assert.Equal("reading", rows[0].Activity);
        Assert.Null(rows[1].Activity);   // another Claude session is not given a's activity
        Assert.Null(rows[2].Activity);
    }

    [Fact]
    public void A_result_outlives_the_Stop_that_follows_it_for_its_moment_only()
    {
        Hook("""{"hook_event_name":"PostToolUseFailure","tool_name":"Edit","session_id":"a"}""", 1000);
        Hook("""{"hook_event_name":"Stop","session_id":"a"}""", 1100);
        Assert.Equal("error", AiActivity.For("a", 1200));
        Assert.Equal("error", AiActivity.For("a", 1000 + AiActivity.ResultMs - 1));
        Assert.Null(AiActivity.For("a", 1000 + AiActivity.ResultMs));   // the turn is over: nothing left
    }

    [Fact]
    public void After_a_result_a_working_session_goes_back_to_thinking_and_a_left_activity_fades()
    {
        Hook("""{"hook_event_name":"PostToolUse","tool_name":"Bash","tool_input":{"command":"pytest"},"tool_response":{"stdout":"2 passed"},"session_id":"a"}""", 1000);
        Assert.Equal("tests_ok", AiActivity.For("a", 1500));
        Assert.Equal("thinking", AiActivity.For("a", 1000 + AiActivity.ResultMs));
        Assert.Null(AiActivity.For("a", 1000 + AiActivity.StaleMs));
    }

    [Fact]
    public void Two_results_in_a_row_carry_different_marks()
    {
        const string ok = """{"hook_event_name":"PostToolUse","tool_name":"Bash","tool_input":{"command":"pytest"},"tool_response":{"stdout":"2 passed"},"session_id":"a"}""";
        Hook(ok, 1000);
        var first = AiActivity.Annotate([Row("claude:a")], 1100)[0];
        Hook(ok, 3000);
        var second = AiActivity.Annotate([Row("claude:a")], 3100)[0];
        Assert.Equal("tests_ok", second.Activity);
        Assert.NotEqual(first.ActivityId, second.ActivityId);
        Hook("""{"hook_event_name":"PreToolUse","tool_name":"Read","session_id":"a"}""", 3000 + AiActivity.ResultMs);
        Assert.Null(AiActivity.Annotate([Row("claude:a")], 3000 + AiActivity.ResultMs)[0].ActivityId);
    }

    [Fact]
    public void The_Pet_hook_is_its_own_installed_and_removed_apart_from_the_approval_hook()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pb-pet-hook-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "settings.json");
        try
        {
            File.WriteAllText(path, """{"model":"x","hooks":{"Stop":[{"hooks":[{"type":"command","command":"my-own-stop-hook"}]}]}}""");
            // the approval hook alone does not bring the Pet's
            Assert.Null(ClaudeHook.Configure(true, 18765, 30, path));
            Assert.False(ClaudeHook.PetInstalled(path));
            Assert.Null(ClaudeHook.ConfigurePet(true, 18765, path, windows: false));
            Assert.True(ClaudeHook.PetInstalled(path));
            Assert.True(ClaudeHook.Installed(path));
            // removing the Pet's leaves the approval hook and the user's own
            Assert.Null(ClaudeHook.ConfigurePet(false, 18765, path, windows: false));
            Assert.False(ClaudeHook.PetInstalled(path));
            Assert.True(ClaudeHook.Installed(path));
            var hooks = JsonNode.Parse(File.ReadAllText(path))!["hooks"]!.AsObject();
            Assert.Null(hooks["PreToolUse"]);
            Assert.Null(hooks["PostToolUseFailure"]);
            Assert.Contains(hooks["Stop"]!.AsArray(), g => (string?)g!["hooks"]![0]!["command"] == "my-own-stop-hook");
            Assert.Equal("x", (string?)JsonNode.Parse(File.ReadAllText(path))!["model"]);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void An_event_the_user_wrote_in_another_shape_does_not_keep_the_Pet_hook_from_counting_as_installed()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pb-pet-hook-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "settings.json");
        try
        {
            File.WriteAllText(path, """{"hooks":{"Stop":{"note":"the user's own shape"}}}""");
            Assert.False(ClaudeHook.PetInstalled(path));
            Assert.Null(ClaudeHook.ConfigurePet(true, 18765, path, windows: false));
            Assert.True(ClaudeHook.PetInstalled(path));
            // the user's entry is kept as it was
            Assert.Equal("the user's own shape", (string?)JsonNode.Parse(File.ReadAllText(path))!["hooks"]!["Stop"]!["note"]);
            Assert.Null(ClaudeHook.ConfigurePet(false, 18765, path, windows: false));
            Assert.False(ClaudeHook.PetInstalled(path));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Removing_the_Pet_hook_where_there_is_none_leaves_the_file_alone()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pb-pet-hook-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "settings.json");
        try
        {
            const string text = "{ // mine\n \"model\": \"x\" }";
            File.WriteAllText(path, text);
            Assert.Null(ClaudeHook.ConfigurePet(false, 18765, path, windows: false));
            Assert.Equal(text, File.ReadAllText(path));
            Assert.Null(ClaudeHook.ConfigurePet(false, 18765, Path.Combine(dir, "missing.json"), windows: false));
            Assert.False(File.Exists(Path.Combine(dir, "missing.json")));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Whether_the_Pet_hook_is_installed_is_asked_at_first_and_again_after_a_while()
    {
        AiActivity.Forget();
        var asked = 0;
        Assert.True(AiActivity.On(() => { asked++; return true; }, 1000));
        Assert.True(AiActivity.On(() => { asked++; return false; }, 2000));   // still the first answer
        Assert.Equal(1, asked);
        Assert.False(AiActivity.On(() => { asked++; return false; }, 6000));
        Assert.Equal(2, asked);
        AiActivity.Forget();
    }

    [Fact]
    public void An_event_without_a_session_is_ignored()
    {
        Hook("""{"hook_event_name":"PreToolUse","tool_name":"Read"}""", 1000);
        Assert.Same(AiActivity.Annotate([Row("claude:a")], 1000)[0].Activity, null);
    }
}

[CollectionDefinition("AiActivity", DisableParallelization = true)]
public sealed class AiActivityCollection;
