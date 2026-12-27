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

    private static List<TranscriptRow> Shown(TranscriptRows rows) =>
        Enumerable.Range(0, rows.Display.Count).Select(i => rows.Display[i]).ToList();

    // Dispatch and Task_wait finished, two Task_wait still running.
    private static (TranscriptRows Rows, TranscriptRow[] Calls) Mixed()
    {
        TranscriptRow a = Tool("a", "dispatch: started"), b = Tool("b", "task_wait: done"),
            c = Tool("c", "task_wait", streaming: true), d = Tool("d", "task_wait", streaming: true);
        return (Rows(Prose("p"), a, b, c, d), [a, b, c, d]);
    }

    [Fact]
    public void MixedRunShowsSummaryOfAllCallsAndOnlyRunningRowsInOrder()
    {
        var (rows, calls) = Mixed();
        var shown = Shown(rows);
        Assert.Equal(4, shown.Count);
        var group = shown[1];
        Assert.True(group.IsToolGroup);
        Assert.False(group.Expanded); // default state: not manually expanded
        Assert.Equal("4 tool calls (Dispatch, 3 Task_wait)", group.Text);
        Assert.Equal(calls, rows.ToolGroupMembers(group)); // summary covers all four
        Assert.Same(calls[2], shown[2]);
        Assert.Same(calls[3], shown[3]);
        Assert.Equal("2 running…", TranscriptPresentation.Status(group));
        Assert.False(rows.Display.IsExpandedMember(calls[0]));
        Assert.True(rows.Display.IsExpandedMember(calls[2]));
        Assert.Equal(1, rows.Display.IndexFor(calls[0])); // hidden finished call maps to the summary
        Assert.Equal(3, rows.Display.IndexFor(calls[3]));
    }

    [Fact]
    public void EachCompletionFoldsImmediatelyAndTheLastLeavesOnlyTheSummary()
    {
        var (rows, calls) = Mixed();
        var group = rows.Display[1];
        var regrouped = 0;
        rows.Regrouped += () => regrouped++;

        rows.AppendDelta("c", ": done", complete: true);
        Assert.Equal(1, regrouped);
        Assert.Equal([rows.Display[0], group, calls[3]], Shown(rows));
        Assert.Equal("1 running…", TranscriptPresentation.Status(group));

        rows.Complete("d"); // completion without text also folds
        Assert.Equal(2, regrouped);
        Assert.Same(group, rows.Display[1]); // same summary row, folded in place
        Assert.False(group.Expanded);
        Assert.Equal(2, rows.Display.Count);
        Assert.NotNull(calls[3].Duration);
        Assert.Equal(calls, rows.ToolGroupMembers(group));
    }

    [Fact]
    public void FirstCompletionFoldsWhenTheRunningCallIsFirst()
    {
        TranscriptRow a = Tool("a", "read", streaming: true), b = Tool("b", "grep");
        var rows = Rows(a, b);
        Assert.Equal([rows.Display[0], a], Shown(rows));
        rows.Complete("a");
        Assert.Equal(1, rows.Display.Count);
    }

    [Fact]
    public void ManualExpandShowsAllCallsAndStaysOpenThroughCompletions()
    {
        var (rows, calls) = Mixed();
        var group = rows.Display[1];
        var vm = new WorkspaceViewModel();
        vm.ToggleToolGroup(group);
        Assert.True(group.Expanded);
        Assert.Equal([rows.Display[0], group, .. calls], Shown(rows));
        Assert.True(rows.Display.IsExpandedMember(calls[0]));
        rows.Complete("c");
        rows.Complete("d");
        Assert.True(group.Expanded);
        Assert.Equal(6, rows.Display.Count);

        vm.ToggleToolGroup(group); // collapse a finished, expanded run
        Assert.False(group.Expanded);
        Assert.Equal(2, rows.Display.Count);
    }

    [Fact]
    public void ExplicitFoldWhileRunningHidesRunningRowsUntilReopened()
    {
        var (rows, calls) = Mixed();
        var group = rows.Display[1];
        var vm = new WorkspaceViewModel();
        vm.ToggleToolGroup(group); // expand
        vm.ToggleToolGroup(group); // explicitly fold while calls run
        Assert.False(group.Expanded);
        Assert.Equal(2, rows.Display.Count);
        Assert.False(rows.Display.IsExpandedMember(calls[2]));
        rows.Complete("c");
        Assert.Equal(2, rows.Display.Count);

        vm.ToggleToolGroup(group); // explicit reopen
        Assert.True(group.Expanded);
        Assert.Equal(6, rows.Display.Count);
        rows.Complete("d");
        Assert.True(group.Expanded);
    }

    [Fact]
    public void ANewRunningCallJoiningTheRunAppearsBelowTheSummary()
    {
        var rows = Rows(Prose("p"), Tool("a", "read"), Tool("b", "grep"));
        var group = rows.Display[1];
        Assert.Equal(2, rows.Display.Count);
        var live = Tool("live", "edit", streaming: true);
        rows.Append(live);
        Assert.Equal([rows.Display[0], group, live], Shown(rows));
        rows.Complete("live");
        Assert.Equal(2, rows.Display.Count);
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
