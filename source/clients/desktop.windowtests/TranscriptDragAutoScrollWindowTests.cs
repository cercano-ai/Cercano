using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Cercano.Desktop;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Dragging a text selection past the top or bottom of the main chat viewport keeps scrolling the
// transcript (even with the pointer held still outside), extends the selection as rows scroll in,
// keeps the original anchor, and stops on re-entry or release.
public sealed class TranscriptDragAutoScrollWindowTests
{
    private const int RowCount = 60;
    private const double Band = 80; // window space above and below the chat viewport

    private static (Window Window, MainChatHistoryView View, TranscriptControl Transcript) Show()
    {
        var rows = new TranscriptRows();
        for (int i = 0; i < RowCount; i++)
            rows.Append(new TranscriptRow($"r{i}", TranscriptKind.User, $"row {i:D2} text"));
        var view = new MainChatHistoryView { DataContext = rows };
        Grid.SetRow(view, 1);
        var grid = new Grid { RowDefinitions = new RowDefinitions($"{Band},*,{Band}") };
        grid.Children.Add(new Border { Background = Avalonia.Media.Brushes.Transparent });
        grid.Children.Add(view);
        var bottom = new Border { Background = Avalonia.Media.Brushes.Transparent };
        Grid.SetRow(bottom, 2);
        grid.Children.Add(bottom);
        var window = new Window { Width = 640, Height = 560, Content = grid };
        Palette.Apply(window, "cr4k3r_j4x");
        window.Show();
        Settle(window);
        return (window, view, Assert.IsType<TranscriptControl>(view.Content));
    }

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    // Lets real time pass on the UI thread so dispatcher timers fire while the pointer is stationary.
    private static async Task Pump(Window window, int milliseconds)
    {
        var until = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < until)
        {
            await Task.Delay(10);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
        Settle(window);
    }

    private static string Text(SelectableTextBlock block) => block.Text ?? block.Inlines?.Text ?? string.Empty;

    private static SelectableTextBlock Block(Window window, int row) =>
        Assert.Single(window.GetVisualDescendants().OfType<SelectableTextBlock>(), b => Text(b) == $"row {row:D2} text");

    private static SelectableTextBlock[] Selected(Window window) =>
        window.GetVisualDescendants().OfType<SelectableTextBlock>().Where(b => b.SelectionStart != b.SelectionEnd).ToArray();

    private static int RowOf(SelectableTextBlock block) => int.Parse(Text(block)[4..6]);

    private static Point Center(Window window, SelectableTextBlock block) =>
        block.TranslatePoint(new(block.Bounds.Width / 2, block.Bounds.Height / 2), window)!.Value;

    // A point on the first (start) or last (end) character, so the anchor row contributes text.
    private static Point TextEdge(Window window, SelectableTextBlock block, bool end)
    {
        var width = block.TextLayout.WidthIncludingTrailingWhitespace;
        return block.TranslatePoint(new(end ? width - 0.5 : 0.5, block.Bounds.Height / 2), window)!.Value;
    }

    private static int[] VisibleRows(Window window, MainChatHistoryView view)
    {
        var top = view.TranslatePoint(default, window)!.Value.Y;
        var bottom = top + view.Bounds.Height;
        return window.GetVisualDescendants().OfType<SelectableTextBlock>()
            .Where(b => Text(b).StartsWith("row ") && b.TranslatePoint(default, window) is { } p &&
                        p.Y + b.Bounds.Height > top && p.Y < bottom)
            .Select(RowOf).OrderBy(r => r).ToArray();
    }

    [AvaloniaFact]
    public async Task DragAboveViewportKeepsScrollingUpWhileStationaryAndStopsOnRelease()
    {
        var (window, view, transcript) = Show();
        try
        {
            Assert.True(transcript.Following);
            var startOffset = transcript.Offset.Y;
            var visible = VisibleRows(window, view);
            var anchorRow = visible[^2];
            var press = TextEdge(window, Block(window, anchorRow), end: true);
            window.MouseMove(press);
            window.MouseDown(press, MouseButton.Left);
            var outside = new Point(press.X, Band / 2); // above the viewport, inside the window
            window.MouseMove(outside, RawInputModifiers.LeftMouseButton);
            Settle(window);

            await Pump(window, 250);
            var early = transcript.Offset.Y;
            await Pump(window, 250);
            var later = transcript.Offset.Y;
            Assert.True(early < startOffset, $"expected upward scroll: start {startOffset}, after 250ms {early}");
            Assert.True(later < early, $"stationary pointer must keep scrolling: {early} -> {later}");
            Assert.False(transcript.Following);

            // Selection extends up to the rows that scrolled in and keeps the anchor row.
            var selected = Selected(window).Select(RowOf).OrderBy(r => r).ToArray();
            Assert.Equal(anchorRow, selected[^1]);
            Assert.True(selected[0] < visible[0], $"selection must reach rows scrolled in above: {string.Join(',', selected)}");
            Assert.Equal(Enumerable.Range(selected[0], selected.Length), selected); // contiguous
            var anchor = Block(window, anchorRow);
            Assert.Equal(0, anchor.SelectionStart);
            Assert.InRange(anchor.SelectionEnd, 1, Text(anchor).Length);

            window.MouseUp(outside, MouseButton.Left);
            Settle(window);
            var released = transcript.Offset.Y;
            await Pump(window, 200);
            Assert.Equal(released, transcript.Offset.Y);

            // Copy composes the whole cross-row range in reading order.
            anchor.Copy();
            Dispatcher.UIThread.RunJobs();
            var copied = await window.Clipboard!.TryGetTextAsync();
            var lines = copied!.Split('\n');
            Assert.Equal(selected.Length, lines.Length);
            Assert.StartsWith($"row {selected[1]:D2}", lines[1]);
            Assert.Equal($"row {selected[^2]:D2} text", lines[^2]);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task DragBelowViewportScrollsDownUntilTailAndReentryStops()
    {
        var (window, view, transcript) = Show();
        try
        {
            transcript.ScrollToRow(10);
            Settle(window);
            var startOffset = transcript.Offset.Y;
            var visible = VisibleRows(window, view);
            var anchorRow = visible[1];
            var press = TextEdge(window, Block(window, anchorRow), end: false);
            window.MouseMove(press);
            window.MouseDown(press, MouseButton.Left);
            var outside = new Point(press.X, window.Height - Band / 2); // below the viewport
            window.MouseMove(outside, RawInputModifiers.LeftMouseButton);
            await Pump(window, 300);
            var scrolled = transcript.Offset.Y;
            Assert.True(scrolled > startOffset, $"expected downward scroll: start {startOffset}, now {scrolled}");

            var selected = Selected(window).Select(RowOf).OrderBy(r => r).ToArray();
            Assert.Equal(anchorRow, selected[0]);
            Assert.True(selected[^1] > visible[^1], $"selection must reach rows scrolled in below: {string.Join(',', selected)}");
            Assert.Equal(Enumerable.Range(selected[0], selected.Length), selected);

            // Moving back inside the viewport stops the scroll; the selection follows the pointer.
            var inside = Center(window, Block(window, VisibleRows(window, view)[^2]));
            window.MouseMove(inside, RawInputModifiers.LeftMouseButton);
            Settle(window);
            var reentered = transcript.Offset.Y;
            await Pump(window, 200);
            Assert.Equal(reentered, transcript.Offset.Y);

            window.MouseUp(inside, MouseButton.Left);
            Settle(window);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task DragBelowViewportReachesTailAndResumesFollowing()
    {
        var (window, view, transcript) = Show();
        try
        {
            transcript.ScrollToRow(RowCount - 12);
            Settle(window);
            var press = TextEdge(window, Block(window, VisibleRows(window, view)[0]), end: false);
            window.MouseMove(press);
            window.MouseDown(press, MouseButton.Left);
            var outside = new Point(press.X, window.Height - 5);
            window.MouseMove(outside, RawInputModifiers.LeftMouseButton);
            await Pump(window, 1500);
            Assert.True(transcript.Following, "scrolling to the end resumes tail follow as a wheel/scrollbar would");
            var last = Block(window, RowCount - 1);
            Assert.Equal(Text(last).Length, last.SelectionEnd);
            window.MouseUp(outside, MouseButton.Left);
            Settle(window);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task CaptureLossStopsAutoScroll()
    {
        var (window, view, transcript) = Show();
        try
        {
            IPointer? pointer = null;
            transcript.AddHandler(InputElement.PointerPressedEvent, (_, e) => pointer = e.Pointer,
                Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
            var start = transcript.Offset.Y;
            var press = Center(window, Block(window, VisibleRows(window, view)[^2]));
            window.MouseMove(press);
            window.MouseDown(press, MouseButton.Left);
            window.MouseMove(new Point(press.X, Band / 2), RawInputModifiers.LeftMouseButton);
            await Pump(window, 150);
            Assert.True(transcript.Offset.Y < start, "auto-scroll started");

            Assert.NotNull(pointer?.Captured);
            pointer!.Capture(null);
            Settle(window);
            var lost = transcript.Offset.Y;
            await Pump(window, 200);
            Assert.Equal(lost, transcript.Offset.Y);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task DetachingTheTranscriptStopsAutoScroll()
    {
        var (window, view, transcript) = Show();
        try
        {
            var press = Center(window, Block(window, VisibleRows(window, view)[^2]));
            window.MouseMove(press);
            window.MouseDown(press, MouseButton.Left);
            window.MouseMove(new Point(press.X, Band / 2), RawInputModifiers.LeftMouseButton);
            await Pump(window, 150);
            // Switching chats replaces the view's content: the old transcript detaches.
            view.DataContext = new TranscriptRows();
            Settle(window);
            var detached = transcript.Offset.Y;
            await Pump(window, 200);
            Assert.Equal(detached, transcript.Offset.Y);
            Assert.Null(transcript.GetVisualParent());
        }
        finally { window.Close(); }
    }
}
