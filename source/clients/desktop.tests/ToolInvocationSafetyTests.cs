using System.Text.Json;
using Xunit;

namespace Cercano.Desktop.Tests;

/// <summary>The always-visible line of a sub-agent call shows only values from known vocabularies
/// and checked paths. Every credential here is synthetic.</summary>
public sealed class ToolInvocationSafetyTests
{
    private const string Canary = "hunter2canary";

    private static string Line(string tool, string? args)
    {
        var name = TaskTranscript.ToolName(tool);
        return TranscriptPresentation.Describe(new("r", TranscriptKind.Tool, name)
        { Invocation = ToolInvocation.Summarize(name, args, "/work/repo") });
    }

    // Shapes that no credential pattern recognises.
    [Theory]
    [InlineData("Bash", """{"cmd":["mysql","-phunter2canary","db"]}""")]
    [InlineData("Bash", """{"cmd":["curl","-u","me:hunter2canary","https://x.io"]}""")]
    [InlineData("Bash", """{"cmd":["sshpass","-p","hunter2canary","ssh","host"]}""")]
    [InlineData("Bash", """{"cmd":["curl","-H","Cookie: session=hunter2canary"]}""")]
    [InlineData("Bash", """{"cmd":["bash","-lc","echo hunter2canary | docker login --password-stdin"]}""")]
    [InlineData("Bash", """{"cmd":["bash","-lc","PGPASS=hunter2canary go test ./..."]}""")]
    [InlineData("Bash", """{"cmd":["go","test","hunter2canary"]}""")]
    [InlineData("Bash", """{"cmd":["hunter2canary"]}""")]
    [InlineData("Bash", """{"command":"git push https://hunter2canary:@x.io/r"}""")]
    [InlineData("Bash", """{"command":"cat <<EOF\nhunter2canary\nEOF"}""")]
    [InlineData("Grep", """{"pattern":"hunter2canary","path":"src"}""")]
    [InlineData("Glob", """{"pattern":"hunter2canary"}""")]
    [InlineData("fetch", """{"url":"https://hooks.x.io/services/hunter2canary?sig=hunter2canary"}""")]
    [InlineData("fetch", """{"url":"https://hunter2canary@x.io/"}""")]
    [InlineData("research", """{"query":"why does hunter2canary fail"}""")]
    [InlineData("dispatch", """{"task":"log in with hunter2canary"}""")]
    [InlineData("budget_request", """{"reason":"hunter2canary"}""")]
    [InlineData("git_commit", """{"message":"rotate hunter2canary"}""")]
    [InlineData("git_stash", """{"action":"hunter2canary"}""")]
    [InlineData("git_push", """{"remote":"https://me:hunter2canary@x.io/r","branch":"main"}""")]
    [InlineData("github_issue_close", """{"number":"hunter2canary"}""")]
    [InlineData("task_wait", """{"task_id":"hunter2canary"}""")]
    [InlineData("custom", """{"pin":"hunter2canary"}""")]
    [InlineData("custom", """{"hunter2canary":true}""")]
    [InlineData("Read", """{"path":"/work/repo/x?key=hunter2canary"}""")]
    [InlineData("Bash", """{"cmd":["mysql","-phunter2canary","cut o""")]
    public void UnrecognisedCredentialShapesNeverReachTheLine(string tool, string args) =>
        Assert.DoesNotContain(Canary, Line(tool, args));

    [Theory]
    [InlineData("sk-live-SECRETSECRET")]
    [InlineData("ghp_abcdefghij0123456789")]
    [InlineData("a1b2c3d4e5f6a7b8c9d0e1f2")]
    public void KeyShapedPathPartsAndToolNamesAreWithheld(string key)
    {
        Assert.Equal("Read · a/•••/b.go", Line("Read", JsonSerializer.Serialize(new { path = $"a/{key}/b.go" })));
        Assert.Equal("Tool", Line(key, "{}"));
    }

    // A URL can sit in a path or branch field, with a credential before its "@".
    [Theory]
    [InlineData("Read", "path")]
    [InlineData("git_push", "branch")]
    [InlineData("git_worktree", "branch")]
    [InlineData("git_land", "feature")]
    [InlineData("plan_experiment", "test")]
    public void UrlCredentialsInPathAndBranchFieldsAreWithheld(string tool, string field)
    {
        foreach (var url in new[]
        {
            "https://hunter2canary@x.io/r", "ssh://hunter2canary@x.io/r", "https:/hunter2canary@x.io/r",
            "https://me/hunter2canary/z@x.io/r", "/tmp/https://hunter2canary@x.io/r"
        })
            Assert.DoesNotContain(Canary, Line(tool, JsonSerializer.Serialize(new Dictionary<string, string> { [field] = url })));
        Assert.EndsWith(" · a/@scope/b@2x.png", Line(tool, JsonSerializer.Serialize(new Dictionary<string, string> { [field] = "a/@scope/b@2x.png" })));
    }

    // Parsing a URL lowercases its host, which must not hide a case-sensitive key prefix.
    [Theory]
    [InlineData("https://AIzaSy_Canary-Canary_Canary.x.io/a", "https://•••.x.io/…")]
    [InlineData("https://eyJCanary-Canary_x.x.io/a", "https://•••.x.io/…")]
    [InlineData("https://AKIACANARYCANARYCANA.x.io", "https://•••.x.io")]
    [InlineData("https://asia-east1.X.io/a", "https://asia-east1.x.io/…")]
    public void KeyShapedHostPartsAreWithheld(string url, string expected) =>
        Assert.Equal("Fetch · " + expected, Line("fetch", JsonSerializer.Serialize(new { url })));

    // Moves a credential across the 200-character line limit and the 4 KB saved-argument cut.
    [Fact]
    public void NoTruncationPointExposesPartOfACredential()
    {
        for (var pad = 150; pad < 215; pad++)
        {
            var path = string.Join('/', Enumerable.Repeat("dir", pad / 4)) + new string('x', pad % 4);
            Assert.DoesNotContain("sk-l", Line("Read", JsonSerializer.Serialize(new { path = path + "/sk-live-SECRETSECRET" })));
        }
        var args = """{"cmd":["mysql","-phunter2canary","--password","hunter2canary"],"path":"sk-live-SECRETSECRET"}""";
        for (var cut = 0; cut <= args.Length; cut++)
        {
            var line = Line("Bash", args[..cut]);
            Assert.DoesNotContain("hunt", line);
            Assert.DoesNotContain("sk-l", line);
        }
    }

    [Fact]
    public void SavedResultWithoutItsCallShowsNoOutput()
    {
        var row = WorkspaceViewModel.ChildTurnRow(new()
        { Role = "user", Kind = "tool_result", ToolUseRef = "gone", Body = Canary, Preview = "→ " + Canary }, 0)!;
        Assert.Equal("Tool result", TranscriptPresentation.Describe(row));
        var unnamed = WorkspaceViewModel.ChildTurnRow(new()
        { Role = "assistant", Kind = "tool_use", Body = Canary, Preview = Canary }, 0)!;
        Assert.Equal("Tool", TranscriptPresentation.Describe(unnamed));
    }
}
