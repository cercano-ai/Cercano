using Avalonia;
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
}
