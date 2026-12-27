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
