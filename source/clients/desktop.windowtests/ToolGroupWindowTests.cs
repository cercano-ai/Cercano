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
}
