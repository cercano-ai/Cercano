using System.Text.Json;
using Xunit;

namespace Cercano.Desktop.Tests;

/// <summary>Collapsed sub-agent calls read as they do in the terminal (cli run_activity_test.go),
/// without the values the desktop withholds. Every credential here is synthetic.</summary>
public sealed class CollapsedChildCallTests
{
    private const string Canary = "hunter2canary";

    private static string Args(string command) => JsonSerializer.Serialize(new { cmd = command.Split(' ') });

    private static TranscriptRow Row(string id, string tool, string? args)
    {
        var row = new TranscriptRow(id, TranscriptKind.Tool, tool);
        ToolInvocation.Apply(row, tool, args, "/work/repo");
        return row;
    }

    private static string Group(params (string Tool, string Args)[] calls)
    {
        var rows = new TranscriptRows();
        foreach (var (tool, args) in calls) rows.Append(Row($"{rows.Count}", tool, args));
        rows.Display.Ensure();
        return rows.Display[0].Text;
    }

    [Theory]
    [InlineData("git status --porcelain", "git status --porcelain", "Checking worktree cleanliness")]
    [InlineData("git rev-parse HEAD main", "git rev-parse HEAD main", "Comparing branch pointers with main")]
    [InlineData("git rev-parse HEAD", "git rev-parse HEAD", "Checking current commit")]
    [InlineData("git rev-parse --show-toplevel", "git rev-parse --show-toplevel", null)]
    [InlineData("git rev-list --left-right HEAD...main", "git rev-list --left-right HEAD...main", "Listing divergent commits from main")]
    [InlineData("git merge-base main HEAD", "git merge-base main HEAD", "Finding common ancestor with main")]
    [InlineData("git log --oneline -5 HEAD~2", "git log --oneline -5 HEAD~2", "Reviewing recent commit history")]
    [InlineData("git diff --stat", "git diff --stat", "Reviewing uncommitted changes")]
    [InlineData("go test ./internal/ui/... -count=1", "go test ./internal/ui/... -count=1", "Running Go tests")]
    [InlineData("grep -rn thing ui", "grep -rn …", "Searching files")]
    [InlineData("cat /work/repo/x/banner.go", "cat x/banner.go", "Reading x/banner.go")]
    [InlineData("head -n 20 a.go", "head -n 20 a.go", "Reading a.go")]
    [InlineData("ls source/clients/cli", "ls source/clients/cli", "Listing source/clients/cli")]
    [InlineData("sleep 30", "sleep 30", "Waiting")]
    [InlineData("npm install", "npm install", null)]
    [InlineData("go build ./...", "go build ./...", null)]
    [InlineData("git bisect start", "git bisect …", null)]
    public void CommandStandsAloneAndReadsAsAnActivityInAGroup(string command, string alone, string? member)
    {
        var row = Row("r", "RunCommand", Args(command));
        Assert.Equal("RunCommand · " + alone, TranscriptPresentation.Describe(row, member: false));
        Assert.Equal("RunCommand · " + (member ?? alone), TranscriptPresentation.Describe(row, member: true));
        row.Expanded = true;
        Assert.Equal("RunCommand · " + alone, TranscriptPresentation.Describe(row, member: true));
    }

    [Fact]
    public void GroupNamesAnActivityOnlyWhenEveryCallSharesIt()
    {
        Assert.Equal("2 tool calls · Checking Git branch state and history",
            Group(("RunCommand", Args("git status")), ("RunCommand", Args("git log"))));
        Assert.Equal("2 tool calls · Reading files", Group(("Read", """{"path":"a"}"""), ("RunCommand", Args("cat b"))));
        Assert.Equal("2 tool calls (RunCommand, Read)", Group(("RunCommand", Args("git status")), ("Read", """{"path":"a"}""")));
        Assert.Equal("2 tool calls (2 RunCommand)", Group(("RunCommand", Args("./deploy.sh --prod")), ("RunCommand", Args("git status"))));
    }

    [Theory]
    [InlineData("suggest_plan")]
    [InlineData("request_plan_approval")]
    [InlineData("suggest_autonomous")]
    [InlineData("request_autonomous_exit")]
    public void SessionControlArgumentsStayHidden(string tool)
    {
        var row = Row("r", tool, """{"path":"hunter2canary","reason":"hunter2canary","cmd":["git","status"]}""");
        Assert.Null(row.Invocation);
        Assert.Null(row.Activity);
        Assert.DoesNotContain(Canary, TranscriptPresentation.Describe(row, member: true));
    }

    [Theory]
    [InlineData("""{"cmd":["grep","-rn","hunter2canary","src"]}""")]
    [InlineData("""{"cmd":["git","log","-S","hunter2canary"]}""")]
    [InlineData("""{"cmd":["git","log","--author=hunter2canary"]}""")]
    [InlineData("""{"cmd":["git","-c","http.extraHeader=hunter2canary","status"]}""")]
    [InlineData("""{"cmd":["git","commit","-m","hunter2canary"]}""")]
    [InlineData("""{"cmd":["git","diff","https://hunter2canary@x.io/r"]}""")]
    [InlineData("""{"cmd":["go","test","-run","hunter2canary","./..."]}""")]
    [InlineData("""{"cmd":["go","run","./x","hunter2canary"]}""")]
    [InlineData("""{"cmd":["mysql","-p","hunter2canary"]}""")]
    [InlineData("""{"cmd":["cat","KEY=hunter2canary"]}""")]
    [InlineData("""{"command":"cat <<< hunter2canary"}""")]
    [InlineData("""{"command":"cat a.txt # hunter2canary"}""")]
    [InlineData("""{"command":"cat a.txt | mysql -phunter2canary"}""")]
    [InlineData("""{"command":"ls \"$(echo hunter2canary)\""}""")]
    public void ValuesThatAreNotCheckedOperandsReachNeitherLine(string args)
    {
        for (var cut = 0; cut <= args.Length; cut++)
        {
            var row = Row("r", "Bash", args[..cut]);
            Assert.DoesNotContain("hunt", TranscriptPresentation.Describe(row, member: false));
            Assert.DoesNotContain("hunt", TranscriptPresentation.Describe(row, member: true));
        }
    }

    [Theory]
    [InlineData("cat a/sk-live-SECRETSECRET/b", "Bash · cat a/•••/b", "Bash · Reading a/•••/b")]
    [InlineData("cat sk-live-SECRETSECRET", "Bash · cat …", "Bash · Reading files")]
    [InlineData("git merge-base ghp_abcdefghij0123456789 HEAD", "Bash · git merge-base …", "Bash · Finding common ancestor")]
    [InlineData("git rev-parse ghp_abcdefghij0123456789~1", "Bash · git rev-parse …", "Bash · git rev-parse …")]
    public void KeyShapedOperandsAreMasked(string command, string alone, string member)
    {
        var row = Row("r", "Bash", Args(command));
        Assert.Equal(alone, TranscriptPresentation.Describe(row, member: false));
        Assert.Equal(member, TranscriptPresentation.Describe(row, member: true));
    }
}
