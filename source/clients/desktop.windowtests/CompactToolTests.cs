using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;
using Avalonia.Headless.XUnit;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public class CompactToolTests
{
    [AvaloniaFact]
    public void ToolSummaryFitsOneLine()
    {
        var row = new TranscriptRow("call", TranscriptKind.Tool, "Read design.md") { ToolUseId = "id" };
        var view = new TranscriptTemplate(row);
        view.Measure(new Size(640, double.PositiveInfinity));
        Assert.InRange(view.DesiredSize.Height, 25, 31);
        var height = view.DesiredSize.Height;
        row.Expanded = row.HasDetail = true;
        row.ShowDetail("Read design.md\nfirst line\nsecond line");
        view.Update(row);
        view.Measure(new Size(640, double.PositiveInfinity));
        Assert.True(view.DesiredSize.Height > height);
        row.Expanded = false;
        row.ShowSummary();
        view.Update(row);
        view.Measure(new Size(120, double.PositiveInfinity));
        Assert.Equal(height, view.DesiredSize.Height);
    }

    [AvaloniaFact]
    public void ExpandedToolCaretStaysTopAligned()
    {
        var row = new TranscriptRow("call", TranscriptKind.Tool, "Read design.md") { ToolUseId = "id" };
        var view = new TranscriptTemplate(row) { VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top };
        var window = new Avalonia.Controls.Window { Width = 640, Height = 600, Content = view };
        window.Show();
        var caret = view.GetVisualDescendants().OfType<ToggleButton>().Single();
        var line = (Control)caret.GetVisualParent()!;
        window.UpdateLayout();
        var collapsedY = caret.TranslatePoint(new Point(0, caret.Bounds.Height / 2), line)!.Value.Y;
        row.Expanded = row.HasDetail = true;
        row.ShowDetail("Read design.md\nfirst line\nsecond line\nthird line\nfourth line");
        view.Update(row);
        window.UpdateLayout();
        Assert.True(line.Bounds.Height > 60, $"detail should span lines, got {line.Bounds.Height}");
        // The caret's centre stays on the first line instead of the multiline block's middle.
        var expandedY = caret.TranslatePoint(new Point(0, caret.Bounds.Height / 2), line)!.Value.Y;
        Assert.True(expandedY <= 25,
            $"caret centre Y={expandedY} (top={caret.Bounds.Y}, height={caret.Bounds.Height}) in line of height {line.Bounds.Height}; collapsed Y={collapsedY}");
        window.Close();
    }
}
