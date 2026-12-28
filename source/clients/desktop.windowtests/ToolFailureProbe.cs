using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public sealed class ToolFailureProbe
{
    [AvaloniaFact]
    public void FoldedMainAndTaskGroupsKeepFailuresVisibleWithoutRawOutput()
    {
        var rows = new TranscriptRows();
        var turn = new TurnOutput(rows);
        turn.Apply(new() { ToolUseStart = new() { ToolUseId = "a", ToolName = "read" } });
        turn.Apply(new() { ToolUseStart = new() { ToolUseId = "b", ToolName = "read" } });
        turn.Apply(new() { ToolExecComplete = new() { ToolUseId = "b", Detail = "1 line" } });
        var task = new TranscriptRows { Previewable = false };
        task.Append(new("a", TranscriptKind.Tool, "read") { DetailIsError = true });
        task.Append(new("b", TranscriptKind.Tool, "read"));
        var liveView = new TranscriptControl(rows);
        var taskView = new TranscriptControl(task);
        var grid = new Grid { RowDefinitions = new("*,*") };
        grid.Children.Add(new ScrollViewer { Content = liveView });
        var taskScroll = new ScrollViewer { Content = taskView };
        Grid.SetRow(taskScroll, 1);
        grid.Children.Add(taskScroll);
        var window = new Window { Width = 800, Height = 600, Content = grid };
        window.Show();
        try
        {
            var vm = new WorkspaceViewModel();
            var group = rows.Display[0];
            vm.ToggleToolGroup(group);
            vm.ToggleToolGroup(group); // explicitly hide the still-running member
            window.UpdateLayout();
            Assert.Single(liveView.GetVisualDescendants().OfType<ToggleButton>());

            turn.Apply(new() { ToolExecComplete = new() { ToolUseId = "a", IsError = true, Summary = "probe raw failure" } });
            window.UpdateLayout();
            Assert.False(group.Expanded);
            Assert.Same(rows[0], rows.Display[1]);
            Assert.Equal(2, rows.Display.Count);
            Assert.Same(task[0], task.Display[1]);
            Assert.Equal(2, task.Display.Count);
            foreach (var view in new[] { liveView, taskView })
            {
                var texts = view.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? "").ToArray();
                Assert.Contains(texts, t => t.StartsWith("1 failed"));
                Assert.Contains(texts, t => t.StartsWith("failed"));
                Assert.DoesNotContain(texts, t => t.Contains("probe raw failure"));
            }
            Assert.Equal(2, liveView.GetVisualDescendants().OfType<ToggleButton>().Count()); // group + call detail
            Assert.Single(taskView.GetVisualDescendants().OfType<ToggleButton>()); // group only, no child payload lookup
            Assert.Contains(liveView.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Examine in preview"));
            Assert.DoesNotContain(taskView.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Examine in preview"));
        }
        finally { window.Close(); }
    }
}
