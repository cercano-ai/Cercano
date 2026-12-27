using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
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
