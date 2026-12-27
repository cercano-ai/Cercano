using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Path = Avalonia.Controls.Shapes.Path;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

/// <summary>
/// Jump to latest is a bare orange down arrow at the right end of the recap line:
/// it must not cover transcript or recap text, nor the transcript scrollbar.
/// </summary>
public sealed class JumpToLatestArrowTests
{
    [AvaloniaFact]
    public void ArrowSitsAtRecapLineEndWithoutCoveringTextOrScrollbar()
    {
        var vm = new WorkspaceViewModel { Selected = new("one", "One", "", "A recap long enough to wrap " + string.Join(' ', Enumerable.Repeat("words", 60))) };
        for (int i = 0; i < 100; i++)
            vm.Transcript.Append(new($"row-{i}", TranscriptKind.Assistant, $"Synthetic message {i} " + new string('x', 400)));
        var window = new MainWindow { DataContext = vm };
        window.Show();
        try
        {
            Settle(window);
            var history = window.FindControl<HistoryView>("MainHistory")!;
            var transcript = Assert.IsType<TranscriptControl>(history.Content);
            var jump = window.FindControl<Button>("MainJumpToLatest")!;
            Assert.True(transcript.Following);
            Assert.False(jump.IsEffectivelyVisible);

            transcript.ScrollToRow(50);
            Settle(window);
            Assert.False(transcript.Following);
            Assert.True(jump.IsEffectivelyVisible);

            var arrow = InWindow(jump, window);
            var transcriptTexts = transcript.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Where(t => t.IsEffectivelyVisible).Select(t => InWindow(t, window)).ToArray();
            Assert.NotEmpty(transcriptTexts);
            var textOverlap = transcriptTexts.Sum(t => Area(t.Intersect(arrow)));
            var scrollbar = history.GetVisualDescendants().OfType<ScrollBar>()
                .Single(s => s.Orientation == Orientation.Vertical);
            var barOverlap = Area(InWindow(scrollbar, window).Intersect(arrow));
            var recapText = window.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Single(t => t.Text == vm.Recap && t.IsEffectivelyVisible);
            var recap = InWindow(recapText, window);
            var recapOverlap = Area(recap.Intersect(arrow));
            Assert.True(textOverlap == 0 && barOverlap == 0 && recapOverlap == 0,
                $"arrow {arrow} overlaps transcript text {textOverlap:0} px², scrollbar {barOverlap:0} px², recap {recapOverlap:0} px²");

            // Right end of the recap line, vertically inside it.
            var line = InWindow(jump.FindAncestorOfType<Grid>()!, window);
            Assert.Same(jump.FindAncestorOfType<Grid>(), recapText.GetVisualAncestors().OfType<Grid>().ElementAt(1));
            Assert.True(arrow.Left >= recap.Right, $"arrow {arrow} starts before recap text ends at {recap.Right}");
            Assert.True(Math.Abs(arrow.Right - line.Right) < 1, $"arrow right {arrow.Right} vs recap line right {line.Right}");
            Assert.True(arrow.Top >= line.Top - 0.5 && arrow.Top < recap.Bottom, $"arrow {arrow} outside recap line {line}");

            // A bare orange glyph: no text label, transparent box at rest and on hover.
            Assert.Equal("Jump to latest", AutomationProperties.GetName(jump));
            Assert.Equal("Jump to latest", ToolTip.GetTip(jump));
            var glyph = Assert.IsType<Path>(jump.Content);
            Assert.True(window.TryFindResource("Orange", window.ActualThemeVariant, out var orange), "Orange resource");
            Assert.True(orange is ISolidColorBrush && glyph.Stroke is ISolidColorBrush
                    && ((ISolidColorBrush)orange).Color == ((ISolidColorBrush)glyph.Stroke).Color,
                $"stroke {glyph.Stroke} vs Orange {orange}");
            Assert.DoesNotContain(jump.GetVisualDescendants().OfType<TextBlock>(), t => !string.IsNullOrEmpty(t.Text));
            AssertBare(jump);
            var center = arrow.Center;
            window.MouseMove(center);
            Settle(window);
            Assert.True(jump.IsPointerOver);
            AssertBare(jump);

            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
            Settle(window);
            Assert.True(transcript.Following);
            Assert.Null(vm.Transcript.ScrollBookmark);
            Assert.False(jump.IsEffectivelyVisible);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void ArrowStillAppearsWithoutARecap()
    {
        var vm = new WorkspaceViewModel { Selected = new("one", "One", "", "") };
        for (int i = 0; i < 100; i++)
            vm.Transcript.Append(new($"row-{i}", TranscriptKind.Assistant, $"Synthetic message {i}"));
        var window = new MainWindow { DataContext = vm };
        window.Show();
        try
        {
            Settle(window);
            var transcript = Assert.IsType<TranscriptControl>(window.FindControl<HistoryView>("MainHistory")!.Content);
            var jump = window.FindControl<Button>("MainJumpToLatest")!;
            Assert.False(vm.HasRecap);
            transcript.ScrollToRow(10);
            Settle(window);
            Assert.True(jump.IsEffectivelyVisible);
            var history = InWindow(window.FindControl<HistoryView>("MainHistory")!, window);
            Assert.True(InWindow(jump, window).Top >= history.Bottom - 0.5, "arrow must sit below the transcript, not over it");
        }
        finally { window.Close(); }
    }

    private static void AssertBare(Button button)
    {
        foreach (var visual in button.GetVisualDescendants())
        {
            var brush = visual switch
            {
                Border b => b.Background,
                ContentPresenter p => p.Background,
                _ => null
            };
            if (brush is ISolidColorBrush solid) Assert.Equal(0, solid.Color.A);
            else Assert.True(brush is null, $"{visual.GetType().Name} paints {brush}");
            if (visual is Border { BorderBrush: ISolidColorBrush edge, BorderThickness: var t } && t != default)
                Assert.Equal(0, edge.Color.A);
        }
    }

    private static Rect InWindow(Control control, Window window)
    {
        var origin = control.TranslatePoint(default, window) ?? throw new InvalidOperationException();
        return new Rect(origin, control.Bounds.Size);
    }

    private static double Area(Rect rect) => rect.Width * rect.Height;

    private static void Settle(Window window)
    {
        for (int i = 0; i < 3; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
    }
}
