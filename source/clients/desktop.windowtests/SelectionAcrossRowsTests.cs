using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.VisualTree;
using Cercano.Desktop;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public sealed class SelectionAcrossRowsTests
{
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DragAcrossMessageRowsCopiesInReadingOrderAndReplacesSelection(bool reverse)
    {
        var window = Show(
            new("first", TranscriptKind.User, "first prompt"),
            new("middle", TranscriptKind.Assistant, "middle reply"),
            new("last", TranscriptKind.User, "last prompt"),
            new("fresh", TranscriptKind.Assistant, "fresh reply"));
        try
        {
            var first = Block(window, "first prompt");
            var middle = Block(window, "middle reply");
            var last = Block(window, "last prompt");
            var fresh = Block(window, "fresh reply");
            Assert.Equal(4, window.GetVisualDescendants().OfType<TranscriptTemplate>().Count());

            await CheckSelection(window, reverse, [first, middle, last], fresh,
                "first prompt\nmiddle reply\nlast prompt", "fresh reply");
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DragAcrossMarkdownTableCellsCopiesInReadingOrderAndReplacesSelection(bool reverse)
    {
        var window = Show(new TranscriptRow("table", TranscriptKind.Assistant,
            "| Left heading | Right heading |\n| --- | --- |\n| left value | right value |\n| fresh | unused |"));
        try
        {
            var table = Assert.Single(window.GetVisualDescendants().OfType<Grid>(), grid => grid.Name == "MarkdownTable");
            var leftValue = Block(table, "left value");
            var rightValue = Block(table, "right value");
            var fresh = Block(table, "fresh");

            await CheckSelection(window, reverse, [leftValue, rightValue], fresh,
                "left value\nright value", "fresh");
        }
        finally { window.Close(); }
    }

    private static Window Show(params TranscriptRow[] rows)
    {
        var collection = new TranscriptRows();
        foreach (var row in rows) collection.Append(row);
        var window = new Window
        {
            Width = 640, Height = 480,
            Content = new ScrollViewer { Content = new TranscriptControl(collection) }
        };
        Palette.Apply(window, "cr4k3r_j4x");
        window.Show();
        window.UpdateLayout();
        return window;
    }

    private static SelectableTextBlock Block(Visual parent, string text) =>
        Assert.Single(parent.GetVisualDescendants().OfType<SelectableTextBlock>(), b => Text(b) == text);

    private static string Text(SelectableTextBlock block) => block.Text ?? block.Inlines?.Text ?? string.Empty;

    private static Point Edge(Window window, SelectableTextBlock block, bool end) =>
        block.TranslatePoint(new(end ? block.Bounds.Width - 0.25 : 0.25, block.Bounds.Height / 2), window)!.Value;

    private static void Drag(Window window, Point from, Point to)
    {
        window.MouseMove(from);
        window.MouseDown(from, MouseButton.Left);
        window.MouseMove(new((from.X + to.X) / 2, (from.Y + to.Y) / 2), RawInputModifiers.LeftMouseButton);
        window.MouseMove(to, RawInputModifiers.LeftMouseButton);
        window.MouseUp(to, MouseButton.Left);
        window.UpdateLayout();
    }

    private static async Task CheckSelection(Window window, bool reverse, SelectableTextBlock[] range,
        SelectableTextBlock fresh, string expected, string freshText)
    {
        var start = Edge(window, range[0], end: false);
        var end = Edge(window, range[^1], end: true);
        Drag(window, reverse ? end : start, reverse ? start : end);
        Assert.All(range, block => Assert.Equal(Text(block), block.SelectedText));
        Assert.Equal(fresh.SelectionStart, fresh.SelectionEnd);
        (reverse ? range[^1] : range[0]).Copy();
        Assert.Equal(expected, await window.Clipboard!.TryGetTextAsync());

        Drag(window, Edge(window, fresh, end: false), Edge(window, fresh, end: true));
        Assert.All(range, block => Assert.Equal(block.SelectionStart, block.SelectionEnd));
        Assert.Equal(freshText, fresh.SelectedText);
        fresh.Copy();
        Assert.Equal(freshText, await window.Clipboard!.TryGetTextAsync());
    }
}
