using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class InlineToolTests
{
    private static TranscriptRow Tool(string id, string text, bool streaming = false) =>
        new(id, TranscriptKind.Tool, text, streaming) { ToolUseId = "use-" + id };

    private static TranscriptRow Prose(string id, TranscriptKind kind = TranscriptKind.Assistant) => new(id, kind, "words");

    private static TranscriptRows Rows(params TranscriptRow[] rows)
    {
        var transcript = new TranscriptRows();
        foreach (var row in rows) transcript.Append(row);
        return transcript;
    }

    [Fact]
    public void RunningGroupIsOpenThenFoldsInPlaceWhenTheLastCallFinishes()
    {
        TranscriptRow a = Tool("a", "read: 3 lines"), b = Tool("b", "edit", streaming: true);
        var rows = Rows(Prose("p"), a, b);
        var group = rows.Display[1];
        Assert.True(group.Expanded); // running calls are visible by default
        Assert.Equal(4, rows.Display.Count);
        var regrouped = 0;
        rows.Regrouped += () => regrouped++;

        rows.AppendDelta("b", ": Completed", complete: true);
        Assert.Same(group, rows.Display[1]); // same summary row: folded in place
        Assert.False(group.Expanded);
        Assert.Equal(2, rows.Display.Count);
        Assert.Equal(1, regrouped);
    }

    [Fact]
    public void CompletionWithoutTextAlsoFolds()
    {
        var rows = Rows(Tool("a", "read"), Tool("b", "grep", streaming: true));
        Assert.True(rows.Display[0].Expanded);
        rows.Complete("b");
        Assert.False(rows.Display[0].Expanded);
        Assert.NotNull(rows.Find("b")!.Duration);
    }

    [Fact]
    public void ManuallyExpandedGroupStaysOpenAfterCompletion()
    {
        var rows = Rows(Tool("a", "read"), Tool("b", "grep", streaming: true));
        var group = rows.Display[0];
        var vm = new WorkspaceViewModel();
        vm.ToggleToolGroup(group); // fold while running
        Assert.False(group.Expanded);
        vm.ToggleToolGroup(group); // explicitly reopen
        Assert.True(group.Expanded);
        rows.Complete("b");
        Assert.True(group.Expanded);
    }

    [Fact]
    public void UserCanFoldARunningGroup()
    {
        var rows = Rows(Tool("a", "read", streaming: true), Tool("b", "grep", streaming: true));
        var group = rows.Display[0];
        new WorkspaceViewModel().ToggleToolGroup(group);
        Assert.False(group.Expanded);
        rows.Complete("a");
        Assert.False(group.Expanded);
        rows.Complete("b");
        Assert.False(group.Expanded);
    }

    [Fact]
    public void RunsNeverCrossProseAndStayChronological()
    {
        TranscriptRow a = Tool("a", "read"), b = Tool("b", "grep"), c = Tool("c", "edit"), d = Tool("d", "bash");
        var rows = Rows(a, b, Prose("p"), c, d);
        var first = rows.Display[0];
        var second = rows.Display[2];
        Assert.Equal([a, b], rows.ToolGroupMembers(first));
        Assert.Equal([c, d], rows.ToolGroupMembers(second));
    }

    [Fact]
    public void ToolGroupMembersReturnsOriginalsEvenWhenCollapsed()
    {
        TranscriptRow a = Tool("a", "read"), b = Tool("b", "edit");
        var rows = Rows(Prose("p"), a, b);
        var group = rows.Display[1];
        Assert.False(group.Expanded);
        var members = rows.ToolGroupMembers(group);
        Assert.Same(a, members[0]);
        Assert.Same(b, members[1]);
        Assert.Empty(rows.ToolGroupMembers(a)); // not a summary
        Assert.Empty(new TranscriptRows().ToolGroupMembers(group)); // foreign summary
    }

    [Fact]
    public void AssistantRowsAfterToolsInTheSameTurnAreContinuations()
    {
        TranscriptRow user = Prose("u", TranscriptKind.User), first = Prose("x"), resumed = Prose("y"),
            nextUser = Prose("u2", TranscriptKind.User), nextReply = Prose("z");
        var rows = Rows(user, first, Tool("a", "read"), Tool("b", "read"), resumed, nextUser, nextReply);
        Assert.False(rows.Display.IsContinuation(first));
        Assert.True(rows.Display.IsContinuation(resumed));
        Assert.False(rows.Display.IsContinuation(nextReply));
    }

    [Theory]
    [InlineData("read: 3 lines", "Read · 3 lines")]
    [InlineData("Read design.md", "Read design.md")]
    [InlineData("task_wait", "Task wait")]
    [InlineData("mcp__fs__read: ok", "Read · ok")]
    [InlineData("bash: {\"command\":\"ls -la\"}", "Bash · ls -la")]
    [InlineData("{\"path\":\"a.txt\",\"content\":\"x\"}", "Tool · a.txt")]
    [InlineData("{\"x\":1}", "Tool result")]
    [InlineData("grep: first\nsecond", "Grep · first …")]
    [InlineData("", "Tool")]
    public void DescriptionsAreCompactAndNeverRawJson(string text, string expected) =>
        Assert.Equal(expected, TranscriptPresentation.Describe(new TranscriptRow("t", TranscriptKind.Tool, text)));

    [Fact]
    public void ExpandedDetailDoesNotChangeTheCompactDescription()
    {
        var row = Tool("a", "read: 3 lines");
        row.HasDetail = row.Expanded = true;
        row.ShowDetail("{\n  \"path\": \"a\"\n}");
        Assert.Equal("Read · 3 lines", TranscriptPresentation.Describe(row));
    }

    [Fact]
    public void StatusShowsRunningFailureAndDuration()
    {
        var running = Tool("r", "read", streaming: true);
        Assert.Equal("running…", TranscriptPresentation.Status(running));
        var plain = Tool("p", "read: ok");
        Assert.Equal("", TranscriptPresentation.Status(plain)); // no data, no duration
        plain.Duration = TimeSpan.FromMilliseconds(1500);
        Assert.Equal("1.5s", TranscriptPresentation.Status(plain));
        plain.DetailIsError = true;
        Assert.Equal("failed · 1.5s", TranscriptPresentation.Status(plain));

        TranscriptRow a = Tool("a", "read"), b = Tool("b", "edit", streaming: true);
        var rows = Rows(a, b);
        var group = rows.Display[0];
        Assert.Equal("1 running…", TranscriptPresentation.Status(group));
        a.DetailIsError = true;
        Assert.Equal("1 running… · 1 failed", TranscriptPresentation.Status(group));
        rows.Complete("b");
        a.Duration = TimeSpan.FromMilliseconds(200);
        Assert.Contains("1 failed", TranscriptPresentation.Status(group));
    }

    [Theory]
    [InlineData(250, "250ms")]
    [InlineData(2500, "2.5s")]
    [InlineData(42000, "42s")]
    [InlineData(125000, "2m 05s")]
    public void DurationsAreShort(int ms, string expected) =>
        Assert.Equal(expected, TranscriptPresentation.FormatDuration(TimeSpan.FromMilliseconds(ms)));
}
