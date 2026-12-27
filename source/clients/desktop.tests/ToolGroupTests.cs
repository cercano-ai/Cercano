using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class ToolGroupTests
{
    private static TranscriptRow Tool(string id, string text) =>
        new(id, TranscriptKind.Tool, text) { ToolUseId = "use-" + id };

    private static TranscriptRow Prose(string id, TranscriptKind kind = TranscriptKind.Assistant) => new(id, kind, "words");

    private static TranscriptRows Rows(params TranscriptRow[] rows)
    {
        var transcript = new TranscriptRows();
        foreach (var row in rows) transcript.Append(row);
        return transcript;
    }

    private static List<TranscriptRow> Shown(TranscriptRows rows) =>
        Enumerable.Range(0, rows.Display.Count).Select(i => rows.Display[i]).ToList();

    [Fact]
    public void ContiguousToolRowsFoldIntoOneSummaryAndKeepTheOriginalRows()
    {
        TranscriptRow user = Prose("u", TranscriptKind.User), a = Tool("a", "read: 3 lines"), b = Tool("b", "Read design.md"),
            c = Tool("c", "edit: Completed"), answer = Prose("x"), lone = Tool("d", "bash: ok");
        var rows = Rows(user, a, b, c, answer, lone);

        var shown = Shown(rows);
        Assert.Equal(4, shown.Count);
        Assert.Same(user, shown[0]);
        var group = shown[1];
        Assert.True(group.IsToolGroup);
        Assert.False(group.Expanded);
        Assert.Equal(TranscriptKind.Tool, group.Kind);
        Assert.Equal("3 tool calls (2 Read, Edit)", group.Text);
        Assert.Same(answer, shown[2]);
        Assert.Same(lone, shown[3]); // a single call is not folded
        Assert.False(lone.IsToolGroup);

        // The source transcript is untouched, and members keep per-call detail wiring.
        Assert.Equal(6, rows.Count);
        Assert.Equal([user, a, b, c, answer, lone], Enumerable.Range(0, rows.Count).Select(i => rows[i]));
        Assert.Equal([a, b, c], rows.Display.Members(group));
        Assert.Equal("use-a", a.ToolUseId);
        Assert.Equal("read: 3 lines", a.Text);
    }

    [Fact]
    public void ProseSplitsRuns()
    {
        var rows = Rows(Tool("a", "read"), Tool("b", "read"), Prose("p"), Tool("c", "grep"), Tool("d", "edit"),
            Prose("w", TranscriptKind.Info), Tool("e", "read"), Tool("f", "read"));
        var shown = Shown(rows);
        Assert.Equal(["2 tool calls (2 Read)", "words", "2 tool calls (Grep, Edit)", "words", "2 tool calls (2 Read)"],
            shown.Select(r => r.Text));
        Assert.Equal([true, false, true, false, true], shown.Select(r => r.IsToolGroup));
        Assert.Equal(3, shown.Where(r => r.IsToolGroup).Distinct().Count());
    }

    [Fact]
    public void ToggleShowsSummaryThenIndividualRowsAndCollapsesBack()
    {
        TranscriptRow a = Tool("a", "read: 1"), b = Tool("b", "edit: 2");
        var rows = Rows(Prose("p"), a, b, Prose("q"));
        var group = rows.Display[1];
        var refreshed = new List<TranscriptRow>();
        rows.Updated += refreshed.Add;
        var regrouped = 0;
        rows.Regrouped += () => regrouped++;
        var vm = new WorkspaceViewModel();

        vm.ToggleToolGroup(group);
        Assert.True(group.Expanded);
        Assert.Equal(["words", "2 tool calls (Read, Edit)", "read: 1", "edit: 2", "words"], Shown(rows).Select(r => r.Text));
        Assert.Same(group, rows.Display[1]);
        Assert.Same(a, rows.Display[2]);
        Assert.Same(b, rows.Display[3]);
        Assert.Contains(group, refreshed);
        Assert.Equal(1, regrouped);

        vm.ToggleToolGroup(group);
        Assert.False(group.Expanded);
        Assert.Equal(3, rows.Display.Count);
        Assert.Equal(2, regrouped);

        // Non-group rows are ignored.
        vm.ToggleToolGroup(a);
        Assert.Equal(2, regrouped);
    }

    [Fact]
    public void MemberDetailStateSurvivesFoldingTheGroup()
    {
        TranscriptRow a = Tool("a", "read: 1"), b = Tool("b", "edit: 2");
        var rows = Rows(a, b);
        var group = rows.Display[0];
        var vm = new WorkspaceViewModel();
        vm.ToggleToolGroup(group);
        a.HasDetail = true;
        a.DetailArgs = "{\"path\": \"a.txt\"}";
        vm.RequestToolDetail(a, true); // not attached to vm.Transcript: still expands from cache
        Assert.True(a.Expanded);
        vm.ToggleToolGroup(group);
        vm.ToggleToolGroup(group);
        Assert.True(a.Expanded);
        Assert.Contains("a.txt", a.Text);
        Assert.Equal("2 tool calls (Read, Edit)", group.Text); // summary is not the expanded detail text
        Assert.False(b.Expanded);
    }

    [Fact]
    public void GroupStateSurvivesAppendsPrependsStreamingAndRefreshedRows()
    {
        TranscriptRow a = Tool("a", "read: 1"), b = Tool("b", "read: 2");
        var rows = Rows(Prose("p"), a, b);
        var group = rows.Display[1];
        new WorkspaceViewModel().ToggleToolGroup(group);

        // A live call joining the run keeps the same, still expanded, summary row.
        var live = new TranscriptRow("live", TranscriptKind.Tool, "edit", streaming: true) { ToolUseId = "use-live" };
        rows.Append(live);
        Assert.Same(group, rows.Display[1]);
        Assert.True(group.Expanded);
        Assert.Equal("3 tool calls (2 Read, Edit)", group.Text);
        Assert.Equal(5, rows.Display.Count);

        // Streaming text is reflected in the summary.
        rows.Complete("live");
        Assert.Equal("3 tool calls (2 Read, Edit)", group.Text);

        // Older history arriving above does not reset the fold.
        rows.Prepend([Prose("old", TranscriptKind.User)]);
        Assert.Same(group, rows.Display[2]);
        Assert.True(group.Expanded);

        // Prose closes the run; a later run starts folded.
        rows.Append(Prose("q"));
        rows.Append(Tool("c", "grep"));
        rows.Append(Tool("d", "grep"));
        var later = rows.Display[rows.Display.Count - 1];
        Assert.True(later.IsToolGroup);
        Assert.False(later.Expanded);
        Assert.True(group.Expanded);

        // A reloaded transcript (new row objects, same ids) restores the fold, like CheckHistory.
        var fresh = new TranscriptRows { ExpandedToolGroups = new(rows.ExpandedToolGroups, StringComparer.Ordinal) };
        fresh.Append(Prose("p"));
        fresh.Append(Tool("a", "read: 1"));
        fresh.Append(Tool("b", "read: 2"));
        Assert.True(fresh.Display[1].IsToolGroup);
        Assert.True(fresh.Display[1].Expanded);
    }

    [Fact]
    public void HiddenRowsMapToTheirSummaryForScrollingAndBookmarks()
    {
        TranscriptRow a = Tool("a", "read"), b = Tool("b", "read"), tail = Prose("t");
        var rows = Rows(Prose("p"), a, b, tail);
        var group = rows.Display[1];
        Assert.Equal(1, rows.Display.IndexFor(b));
        Assert.Equal(2, rows.Display.IndexFor(tail));
        Assert.Equal(1, rows.Display.IndexOfId(group.Id));
        Assert.Equal(1, rows.Display.IndexOfId("a"));
        new WorkspaceViewModel().ToggleToolGroup(group);
        Assert.Equal(3, rows.Display.IndexFor(b));
        Assert.Equal(4, rows.Display.IndexOfId("t"));
    }

    [Theory]
    [InlineData("read: 3 lines", "Read")]
    [InlineData("Edit main.go", "Edit")]
    [InlineData("mcp__fs__read: ok", "Mcp__fs__read")]
    [InlineData("", "Tool")]
    public void ToolNamesComeFromTheRowSummary(string text, string name) =>
        Assert.Equal(name, TranscriptPresentation.ToolName(text));
}
