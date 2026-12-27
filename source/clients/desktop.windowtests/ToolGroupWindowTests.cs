using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public class ToolGroupWindowTests
{
    [AvaloniaFact]
    public void FoldedRunRendersOneSummaryLineAndExpandsInPlace()
    {
        var rows = new TranscriptRows();
        rows.Append(new("p", TranscriptKind.Assistant, "Looking."));
        rows.Append(new("a", TranscriptKind.Tool, "read: 3 lines") { ToolUseId = "ua" });
        rows.Append(new("b", TranscriptKind.Tool, "read: 9 lines") { ToolUseId = "ub" });
        rows.Append(new("c", TranscriptKind.Tool, "edit: Completed") { ToolUseId = "uc" });
        var transcript = new TranscriptControl(rows);
        var window = new Window { Width = 640, Height = 480, Content = new ScrollViewer { Content = transcript } };
        window.Show();

        Assert.Equal(2, transcript.RealizedCount);
        var toggle = Assert.Single(transcript.GetVisualDescendants().OfType<ToggleButton>());
        Assert.Equal("▸", toggle.Content);
        Assert.Contains(transcript.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "3 tool calls (2 Read, Edit)");

        var group = rows.Display[1];
        new WorkspaceViewModel().ToggleToolGroup(group);
        window.UpdateLayout();
        Assert.Equal(5, transcript.RealizedCount);
        Assert.Equal("▾", toggle.Content);
        Assert.Equal(4, transcript.GetVisualDescendants().OfType<ToggleButton>().Count()); // group + 3 calls
        window.Close();
    }

    [AvaloniaFact]
    public void MixedRunShowsOnlyRunningRowsAndFoldsEachCompletion()
    {
        var rows = new TranscriptRows();
        rows.Append(new("p", TranscriptKind.Assistant, "Waiting."));
        rows.Append(new("a", TranscriptKind.Tool, "dispatch: started") { ToolUseId = "ua" });
        rows.Append(new("b", TranscriptKind.Tool, "task_wait: done") { ToolUseId = "ub" });
        rows.Append(new TranscriptRow("c", TranscriptKind.Tool, "task_wait: one", streaming: true) { ToolUseId = "uc" });
        rows.Append(new TranscriptRow("d", TranscriptKind.Tool, "task_wait: two", streaming: true) { ToolUseId = "ud" });
        var transcript = new TranscriptControl(rows);
        var window = new Window { Width = 640, Height = 600, Content = new ScrollViewer { Content = transcript } };
        window.Show();
        static List<string> Texts(Control root) =>
            root.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text ?? "").ToList();

        var carets = Carets(transcript);
        Assert.Equal(3, carets.Length); // summary + two running calls
        Assert.Equal("Toggle tool group", carets[0].Name);
        Assert.Equal(carets[0].X + TranscriptTemplate.GroupIndent, carets[1].X, 3);
        var texts = Texts(transcript);
        Assert.Contains("4 tool calls (Dispatch, 3 Task_wait)", texts);
        Assert.Contains("2 running…", texts);
        Assert.DoesNotContain("Dispatch · started", texts);
        Assert.Equal(["p", "toolgroup:a", "c", "d"], Enumerable.Range(0, rows.Display.Count).Select(i => rows.Display[i].Id));
        double Y(string text) => transcript.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == text)
            .TranslatePoint(new Point(0, 0), transcript)!.Value.Y;
        Assert.True(Y("4 tool calls (Dispatch, 3 Task_wait)") < Y("Task wait · one"));
        Assert.True(Y("Task wait · one") < Y("Task wait · two"));

        rows.Complete("c");
        window.UpdateLayout();
        Assert.Equal(2, Carets(transcript).Length);
        texts = Texts(transcript);
        Assert.DoesNotContain("Task wait · one", texts);
        Assert.Contains("Task wait · two", texts);

        rows.Complete("d");
        window.UpdateLayout();
        Assert.Single(Carets(transcript));
        Assert.Equal(2, transcript.RealizedCount);

        // Manual expansion shows every call.
        new WorkspaceViewModel().ToggleToolGroup(rows.Display[1]);
        window.UpdateLayout();
        Assert.Equal(5, Carets(transcript).Length);
        Assert.Contains("Dispatch · started", Texts(transcript));
        window.Close();
    }

    [AvaloniaFact]
    public void ManualExpandWhileRunningShowsAllCalls()
    {
        var rows = new TranscriptRows();
        rows.Append(new("a", TranscriptKind.Tool, "dispatch: started") { ToolUseId = "ua" });
        rows.Append(new TranscriptRow("b", TranscriptKind.Tool, "task_wait", streaming: true) { ToolUseId = "ub" });
        var transcript = new TranscriptControl(rows);
        var window = new Window { Width = 640, Height = 600, Content = new ScrollViewer { Content = transcript } };
        window.Show();
        Assert.Equal(2, Carets(transcript).Length);
        var vm = new WorkspaceViewModel();
        vm.ToggleToolGroup(rows.Display[0]);
        window.UpdateLayout();
        Assert.Equal(3, Carets(transcript).Length);
        rows.Complete("b");
        window.UpdateLayout();
        Assert.Equal(3, Carets(transcript).Length); // explicit expansion survives completion
        window.Close();
    }

    // Carets in display order with their measured X relative to the transcript.
    private static (string Name, double X)[] Carets(TranscriptControl transcript) =>
        transcript.GetVisualDescendants().OfType<ToggleButton>()
            .Select(t => (t, p: t.TranslatePoint(new Point(0, 0), transcript)!.Value))
            .OrderBy(e => e.p.Y)
            .Select(e => (Avalonia.Automation.AutomationProperties.GetName(e.t) ?? "", e.p.X))
            .ToArray();

    [AvaloniaFact]
    public void ExpandedGroupIndentsOnlyInnerCarets()
    {
        var rows = new TranscriptRows();
        rows.Append(new("p", TranscriptKind.Assistant, "Looking."));
        rows.Append(new("a", TranscriptKind.Tool, "read: 3 lines") { ToolUseId = "ua" });
        rows.Append(new("b", TranscriptKind.Tool, "edit: Completed") { ToolUseId = "ub" });
        rows.Append(new("q", TranscriptKind.Assistant, "Then."));
        rows.Append(new("d", TranscriptKind.Tool, "read: 1 line") { ToolUseId = "ud" });
        var transcript = new TranscriptControl(rows);
        var window = new Window { Width = 640, Height = 600, Content = new ScrollViewer { Content = transcript } };
        window.Show();
        var vm = new WorkspaceViewModel();

        var collapsed = Carets(transcript);
        Assert.Equal(2, collapsed.Length); // summary + standalone
        var summaryX = collapsed[0].X;
        Assert.Equal(summaryX, collapsed[1].X, 3);

        vm.ToggleToolGroup(rows.Display[1]);
        window.UpdateLayout();
        var expanded = Carets(transcript);
        Assert.Equal(4, expanded.Length);
        Assert.Equal("Toggle tool group", expanded[0].Name);
        Assert.Equal(summaryX, expanded[0].X, 3);       // summary unchanged
        Assert.Equal(summaryX + 12, expanded[1].X, 3);  // inner a
        Assert.Equal(summaryX + 12, expanded[2].X, 3);  // inner b
        Assert.Equal(summaryX, expanded[3].X, 3);       // standalone d unchanged

        // Live regroup: appending a call folds the standalone row (whose view is reused) into a group.
        rows.Append(new("e", TranscriptKind.Tool, "read: 2 lines") { ToolUseId = "ue" });
        window.UpdateLayout();
        var second = Enumerable.Range(0, rows.Display.Count).Select(i => rows.Display[i]).Last(r => r.IsToolGroup);
        vm.ToggleToolGroup(second);
        window.UpdateLayout();
        var regrouped = Carets(transcript);
        Assert.Equal(6, regrouped.Length);
        Assert.Equal(summaryX, regrouped[3].X, 3);      // second summary
        Assert.Equal(summaryX + 12, regrouped[4].X, 3); // d, now inner
        Assert.Equal(summaryX + 12, regrouped[5].X, 3); // e

        // Collapsing the first group leaves its summary caret where it was.
        vm.ToggleToolGroup(rows.Display[1]);
        window.UpdateLayout();
        var refolded = Carets(transcript);
        Assert.Equal(4, refolded.Length);
        Assert.Equal(summaryX, refolded[0].X, 3);
        Assert.Equal(summaryX, refolded[1].X, 3);
        Assert.Equal(summaryX + 12, refolded[2].X, 3);
        window.Close();
    }
}
