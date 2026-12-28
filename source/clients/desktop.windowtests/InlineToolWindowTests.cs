using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Controls.Documents;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using System.Runtime.InteropServices;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public class InlineToolWindowTests
{
    private static (Window Window, TranscriptControl Transcript) Show(TranscriptRows rows)
    {
        var transcript = new TranscriptControl(rows);
        var window = new Window { Width = 640, Height = 600, Content = new ScrollViewer { Content = transcript } };
        window.Show();
        return (window, transcript);
    }

    private static List<string> Texts(Control root) =>
        root.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible)
            .Select(t => t.Text ?? "").ToList();

    [AvaloniaFact]
    public void ExpandedDispatchFormatsAndColorsBothJsonBodies()
    {
        const string args = "{\n  \"task\": \"sample\"\n}";
        const string result = "{\"items\":[1,true,false,null]}";
        const string expected = args + "\n{\n  \"items\": [\n    1,\n    true,\n    false,\n    null\n  ]\n}";
        var rows = new TranscriptRows();
        var row = new TranscriptRow("dispatch", TranscriptKind.Tool, "dispatch: done")
        {
            ToolUseId = "synthetic-call", Expanded = true, HasDetail = true,
            DetailArgs = args, DetailResult = result
        };
        row.ShowDetail(args + "\n" + result);
        rows.Append(row);
        var (window, transcript) = Show(rows);
        try
        {
            window.UpdateLayout();
            var detail = Assert.Single(transcript.GetVisualDescendants().OfType<SelectableTextBlock>());
            var runs = detail.Inlines!.OfType<Run>().ToArray();
            Assert.Equal(expected, string.Concat(runs.Select(r => r.Text)));
            Assert.Equal(TextWrapping.Wrap, detail.TextWrapping);

            foreach (var theme in new[] { "synthwave", "daylight" })
            {
                Palette.Apply(window, theme);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var colors = new List<Color>();
                foreach (var (token, role) in new[]
                {
                    ("\"items\"", "Link"), ("\"sample\"", "InlineCode"), ("1", "Gold"),
                    ("true", "Success"), ("false", "Success"), ("null", "Success"), ("{", "Muted")
                })
                {
                    var color = Assert.IsAssignableFrom<ISolidColorBrush>(window.Resources[role]).Color;
                    Assert.All(runs.Where(r => r.Text == token).DefaultIfEmpty(), run =>
                        Assert.Equal(color, Assert.IsAssignableFrom<ISolidColorBrush>(run?.Foreground).Color));
                    colors.Add(color);
                }
                Assert.Equal(5, colors.Distinct().Count());
                AssertRenderedInk(window, detail, colors.Distinct());
            }

            detail.SelectionStart = 0;
            detail.SelectionEnd = expected.Length;
            Assert.Equal(expected, detail.SelectedText);
            detail.Copy();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(expected, window.Clipboard!.TryGetTextAsync().GetAwaiter().GetResult());
            Assert.Equal(args + "\n" + result, row.Text);
            Assert.Equal(result, row.DetailResult);
        }
        finally { window.Close(); }
    }

    private static void AssertRenderedInk(Window window, Control detail, IEnumerable<Color> colors)
    {
        using var frame = window.CaptureRenderedFrame()!;
        using var buffer = frame.Lock();
        var bytes = new byte[buffer.RowBytes * buffer.Size.Height];
        Marshal.Copy(buffer.Address, bytes, 0, bytes.Length);
        var origin = detail.TranslatePoint(default, window)!.Value;
        double scale = buffer.Size.Width / frame.Size.Width;
        var ink = new HashSet<Color>();
        bool rgba = buffer.Format == PixelFormat.Rgba8888;
        for (int y = (int)(origin.Y * scale); y < (origin.Y + detail.Bounds.Height) * scale && y < buffer.Size.Height; y++)
            for (int x = (int)(origin.X * scale); x < (origin.X + detail.Bounds.Width) * scale && x < buffer.Size.Width; x++)
            {
                int i = y * buffer.RowBytes + x * 4;
                ink.Add(Color.FromRgb(bytes[i + (rgba ? 0 : 2)], bytes[i + 1], bytes[i + (rgba ? 2 : 0)]));
            }
        foreach (var color in colors)
            {
            int Distance(Color actual) => Math.Abs(actual.R - color.R) + Math.Abs(actual.G - color.G) +
                Math.Abs(actual.B - color.B);
            Assert.True(ink.Min(Distance) <= 15, $"Missing ink {color}; closest {ink.MinBy(Distance)}, format {buffer.Format}");
        }
    }

    [AvaloniaFact]
    public void ToolLinesHaveNoToolLabelAndContinuationsHaveNoRepeatedHeader()
    {
        var rows = new TranscriptRows();
        rows.Append(new("u", TranscriptKind.User, "go"));
        rows.Append(new("x", TranscriptKind.Assistant, "Looking."));
        rows.Append(new("a", TranscriptKind.Tool, "read: 3 lines") { ToolUseId = "ua" });
        rows.Append(new("y", TranscriptKind.Assistant, "Done."));
        var (window, transcript) = Show(rows);

        var texts = Texts(transcript);
        Assert.DoesNotContain("TOOL", texts);
        Assert.Single(texts, t => t.Trim() == "CERCANO"); // second reply in the turn has no header
        Assert.Single(texts, t => t == "▒▒");
        Assert.Contains("Read · 3 lines", texts);
        window.Close();
    }

    [AvaloniaFact]
    public void CaretIsBareTransparentFocusableAndTopAligned()
    {
        var rows = new TranscriptRows();
        rows.Append(new("a", TranscriptKind.Tool, "read: 3 lines") { ToolUseId = "ua" });
        var (window, transcript) = Show(rows);
        var caret = Assert.Single(transcript.GetVisualDescendants().OfType<ToggleButton>());
        Assert.True(caret.Focusable);
        Assert.Equal(Avalonia.Layout.VerticalAlignment.Top, caret.VerticalAlignment);

        static IEnumerable<IBrush?> Fills(ToggleButton toggle) =>
            toggle.GetVisualDescendants().OfType<Border>().Select(b => b.Background)
                .Concat(toggle.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>().Select(p => p.Background));
        static bool Clear(IBrush? brush) => brush is null || brush is ISolidColorBrush { Color.A: 0 };

        Assert.All(Fills(caret), b => Assert.True(Clear(b)));
        // Hover and checked states paint nothing either.
        ((Avalonia.Controls.IPseudoClasses)caret.Classes).Add(":pointerover");
        caret.IsChecked = true;
        window.UpdateLayout();
        Assert.All(Fills(caret), b => Assert.True(Clear(b)));
        window.Close();
    }

    [AvaloniaFact]
    public void GroupSummaryOffersExamineInPreviewAndMembersIndentTwelve()
    {
        var rows = new TranscriptRows();
        rows.Append(new("p", TranscriptKind.Assistant, "Looking."));
        rows.Append(new("a", TranscriptKind.Tool, "read: 3 lines") { ToolUseId = "ua" });
        rows.Append(new("b", TranscriptKind.Tool, "edit", streaming: true) { ToolUseId = "ub" });
        var (window, transcript) = Show(rows);

        // Running: the summary covers both calls; only the running call shows below it.
        var examine = Assert.Single(transcript.GetVisualDescendants().OfType<Button>(),
            b => b is not ToggleButton && Avalonia.Automation.AutomationProperties.GetName(b) == "Examine in preview");
        Assert.Equal(2, transcript.GetVisualDescendants().OfType<ToggleButton>().Count()); // summary + running call
        var carets = transcript.GetVisualDescendants().OfType<ToggleButton>()
            .Select(t => t.TranslatePoint(new Point(0, 0), transcript)!.Value).OrderBy(p => p.Y).ToArray();
        Assert.Equal(carets[0].X + TranscriptTemplate.GroupIndent, carets[1].X, 3);
        Assert.Contains(Texts(transcript), t => t == "1 running…");

        // Completion folds in place; the summary (and its examine action) stays.
        rows.AppendDelta("b", ": Completed", complete: true);
        window.UpdateLayout();
        Assert.Single(transcript.GetVisualDescendants().OfType<ToggleButton>());
        Assert.Contains(examine, transcript.GetVisualDescendants().OfType<Button>());
        Assert.Equal(2, rows.ToolGroupMembers(rows.Display[1]).Count);
        window.Close();
    }
}
