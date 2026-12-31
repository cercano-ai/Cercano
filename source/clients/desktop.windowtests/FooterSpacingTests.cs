using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Footer regression: the "ctx ▰▰▱… 1050k / 1050k" meter must never butt up
// against the agent status ("Connected to 127.0.0.1:51…") at any width.
public sealed class FooterSpacingTests
{
    private const double MinGap = 8;
    private const string LongStatus = "Connected to 127.0.0.1:51234 — agent ready for requests on this workspace";

    public static TheoryData<double> Widths => new() { 640, 900, 1100, 1440, 2200 };

    [AvaloniaTheory]
    [MemberData(nameof(Widths))]
    public void ContextMeterAndStatusKeepVisibleGap(double width)
    {
        var model = new WorkspaceViewModel();
        SetContext(model, "▰▰▰▰▰▰▰▰", "1050k", "/ 1050k");
        model.ReportStatus(LongStatus);
        var window = new MainWindow { DataContext = model, Width = width, Height = 700 };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var meter = window.GetVisualDescendants().OfType<StackPanel>()
                .Single(p => p.Children.OfType<TextBlock>().Any(t => t.Text == "ctx"));
            var status = window.GetVisualDescendants().OfType<TextBlock>()
                .Single(t => t.Text == LongStatus);
            var meterMax = meter.Children.OfType<TextBlock>().Last();

            Assert.True(meter.IsEffectivelyVisible);
            var meterRight = meterMax.TranslatePoint(new Point(meterMax.Bounds.Width, 0), window)!.Value.X;
            var statusLeft = status.TranslatePoint(new Point(0, 0), window)!.Value.X;
            var gap = statusLeft - meterRight;
            TestContext.Current.SendDiagnosticMessage(
                $"width={width} meterRight={meterRight:0.##} statusLeft={statusLeft:0.##} gap={gap:0.##} statusWidth={status.Bounds.Width:0.##}");
            Console.WriteLine($"FOOTER width={width} meterRight={meterRight:0.##} statusLeft={statusLeft:0.##} gap={gap:0.##} statusWidth={status.Bounds.Width:0.##} desired={status.DesiredSize.Width:0.##}");

            Assert.True(gap >= MinGap, $"gap {gap:0.##}px < {MinGap}px at width {width}");
            // Status trims rather than overlapping or wrapping, and exposes full text.
            Assert.Equal(TextTrimming.CharacterEllipsis, status.TextTrimming);
            Assert.Equal(TextWrapping.NoWrap, status.TextWrapping);
            Assert.Equal(LongStatus, ToolTip.GetTip(status) as string);
            // Status never paints past its neighbours on the right.
            var runtime = window.GetVisualDescendants().OfType<TextBlock>()
                .Single(t => ToolTip.GetTip(t) as string == "Agent runtime readiness, not model process activity");
            var statusRight = statusLeft + status.Bounds.Width;
            // An empty runtime label is collapsed (no stray gap), so its position is
            // meaningless; then the status must simply stay inside the footer grid.
            var grid = (Visual)status.Parent!;
            var limit = runtime.IsVisible
                ? runtime.TranslatePoint(new Point(0, 0), window)!.Value.X
                : grid.TranslatePoint(new Point(grid.Bounds.Width, 0), window)!.Value.X;
            Assert.True(statusRight <= limit + 0.5, $"status {statusRight:0.##} overlaps right neighbour {limit:0.##}");
        }
        finally
        {
            window.Close();
        }
    }

    private static void SetContext(WorkspaceViewModel model, string meter, string used, string max)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(WorkspaceViewModel);
        type.GetField("contextMeter", flags)!.SetValue(model, meter);
        type.GetField("contextUsed", flags)!.SetValue(model, used);
        type.GetField("contextMax", flags)!.SetValue(model, max);
        type.GetMethod("FooterChanged", flags)!.Invoke(model, null);
    }
}
