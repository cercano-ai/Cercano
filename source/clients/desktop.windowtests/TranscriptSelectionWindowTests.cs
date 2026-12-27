using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Cercano.Desktop;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Regression coverage for chat transcript drag selection: a row renders each Markdown block as
// its own SelectableTextBlock, so drags must be coordinated across blocks, paint the theme
// selection brush and compose ordered copy text, while clicks/double-clicks keep native behavior.
public sealed class TranscriptSelectionWindowTests
{
    private static Window Show(params TranscriptRow[] rows)
    {
        var collection = new TranscriptRows();
        foreach (var row in rows) collection.Append(row);
        var control = new TranscriptControl(collection) { Width = 600, Height = 900 };
        var window = new Window { Width = 640, Height = 940, Content = new ScrollViewer { Content = control } };
        Palette.Apply(window, "cr4k3r_j4x");
        window.Show();
        window.UpdateLayout();
        return window;
    }

    private static Window ShowMarkdown(string text) => Show(new TranscriptRow("a", TranscriptKind.Assistant, text));

    // Every selectable block of the row, in visual (top to bottom) order.
    private static System.Collections.Generic.List<SelectableTextBlock> Blocks(Window window) =>
        window.GetVisualDescendants().OfType<SelectableTextBlock>().ToList();

    private static Point At(Window window, SelectableTextBlock block, double xFraction, double yFraction)
    {
        var size = block.Bounds.Size;
        return block.TranslatePoint(new(size.Width * xFraction, size.Height * yFraction), window)!.Value;
    }

    private static void Drag(Window window, Point from, Point to)
    {
        window.MouseMove(from);
        window.MouseDown(from, MouseButton.Left);
        window.MouseMove(new((from.X + to.X) / 2, (from.Y + to.Y) / 2), RawInputModifiers.LeftMouseButton);
        window.MouseMove(to, RawInputModifiers.LeftMouseButton);
        window.MouseUp(to, MouseButton.Left);
        window.UpdateLayout();
    }

    private static string BlockText(SelectableTextBlock block) =>
        block.Text ?? block.Inlines?.Text ?? string.Empty;

    private static string Composed(System.Collections.Generic.List<SelectableTextBlock> blocks) =>
        string.Join('\n', blocks
            .Where(b => b.SelectionStart != b.SelectionEnd)
            .Select(b => BlockText(b)[Math.Min(b.SelectionStart, BlockText(b).Length)..
                Math.Min(b.SelectionEnd, BlockText(b).Length)]));

    [AvaloniaFact]
    public void DragAcrossParagraphBlocksSelectsOrderedTextInBothDirections()
    {
        var window = ShowMarkdown("first paragraph alpha\n\nsecond paragraph bravo");
        var blocks = Blocks(window);
        Assert.Equal(2, blocks.Count);

        // Downward: press on the first block, release on the second. The 0.002 fraction puts the
        // press inside the first glyph so the anchor offset is 0 regardless of font metrics.
        Drag(window, At(window, blocks[0], 0.002, 0.4), At(window, blocks[1], 0.9, 0.5));
        Assert.Equal((0, BlockText(blocks[0]).Length), (blocks[0].SelectionStart, blocks[0].SelectionEnd));
        Assert.Equal((0, BlockText(blocks[1]).Length), (blocks[1].SelectionStart, blocks[1].SelectionEnd));
        Assert.Equal("first paragraph alpha\nsecond paragraph bravo", Composed(blocks));

        // Upward: press on the second block, release on the first — same ordered result.
        Drag(window, At(window, blocks[1], 0.9, 0.5), At(window, blocks[0], 0.002, 0.4));
        Assert.Equal("first paragraph alpha\nsecond paragraph bravo", Composed(blocks));
        Assert.Equal((0, BlockText(blocks[0]).Length), (blocks[0].SelectionStart, blocks[0].SelectionEnd));
        window.Close();
    }

    [AvaloniaFact]
    public void DragWithinWrappedBlockSelectsAcrossBothLines()
    {
        var words = string.Join(' ', Enumerable.Repeat("november", 20)); // wraps past one line
        var window = ShowMarkdown(words);
        var block = Blocks(window).Single();
        window.UpdateLayout();
        Assert.True(block.Bounds.Height > 25, "expected the paragraph to wrap onto multiple lines");

        Drag(window, At(window, block, 0.1, 0.2), At(window, block, 0.9, 0.8));
        Assert.True(block.SelectionEnd > block.SelectionStart, "selection must span more than one line");
        Assert.Contains("november", block.SelectedText);
        window.Close();
    }

    [AvaloniaFact]
    public void SelectionHighlightUsesThemeSelectionColor()
    {
        var window = ShowMarkdown("alpha\n\nbravo");
        var blocks = Blocks(window);
        Drag(window, At(window, blocks[0], 0.05, 0.4), At(window, blocks[1], 0.5, 0.5));

        var expected = Assert.IsType<SolidColorBrush>(window.Resources["TextControlSelectionHighlightColor"]).Color;
        foreach (var block in blocks)
        {
            var brush = Assert.IsType<SolidColorBrush>(block.SelectionBrush);
            Assert.Equal(expected, brush.Color);
        }

        // Not Avalonia's Fluent default.
        Assert.NotEqual(Color.Parse("#ff0078d7"), expected);
        window.Close();
    }

    [AvaloniaFact]
    public void CopyComposesParagraphsListsAndCodeInOrder()
    {
        var window = ShowMarkdown("para one\n\n- item alpha\n\n```csharp\nvar x = 1;\n```");
        var blocks = Blocks(window);
        Assert.Equal(3, blocks.Count); // paragraph, list item, code body

        Drag(window, At(window, blocks[0], 0.002, 0.4), At(window, blocks[2], 0.9, 0.8));
        blocks[0].Copy(); // anchor block raises CopyingToClipboard through the row coordinator
        Dispatcher.UIThread.RunJobs();

        var text = window.Clipboard!.TryGetTextAsync().GetAwaiter().GetResult();
        Assert.Equal("para one\n•  item alpha\nvar x = 1;", text);
        window.Close();
    }

    [AvaloniaFact]
    public void PlainClickCollapsesPriorSelection()
    {
        var window = ShowMarkdown("alpha\n\nbravo");
        var blocks = Blocks(window);
        Drag(window, At(window, blocks[0], 0.05, 0.4), At(window, blocks[1], 0.5, 0.5));
        Assert.Contains(blocks, b => b.SelectionStart != b.SelectionEnd);

        var click = At(window, blocks[0], 0.3, 0.4);
        window.MouseMove(click);
        window.MouseDown(click, MouseButton.Left);
        window.MouseUp(click, MouseButton.Left);
        window.UpdateLayout();
        Assert.All(blocks, b => Assert.Equal(b.SelectionStart, b.SelectionEnd));
        window.Close();
    }

    [AvaloniaFact]
    public void DoubleClickKeepsNativeWordSelection()
    {
        var window = ShowMarkdown("alpha bravo\n\ncharlie delta");
        var blocks = Blocks(window);
        var word = At(window, blocks[0], 0.05, 0.4); // inside the first word's glyphs
        window.MouseMove(word);
        window.MouseDown(word, MouseButton.Left);
        window.MouseUp(word, MouseButton.Left);
        window.MouseDown(word, MouseButton.Left);
        window.MouseUp(word, MouseButton.Left);
        window.UpdateLayout();

        // The pressed block keeps its own native word selection; coordinator copies stay empty.
        Assert.NotEqual(0, blocks[0].SelectedText!.Length);
        Assert.All(blocks.Where(b => !ReferenceEquals(b, blocks[0])),
            b => Assert.Equal(0, b.SelectionStart));
        window.Close();
    }
}
