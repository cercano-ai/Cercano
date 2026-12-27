using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Cercano.Desktop;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Markdown pipe tables render as an aligned grid (not literal pipes), wrap cell
// text, and scroll horizontally inside the row instead of widening the transcript.
public sealed class MarkdownTableWindowTests
{
    private const string Minimal = "| A | B |\n|---|---|\n| 1 | 2 |";

    private static (Window Window, TranscriptRows Rows) Show(params TranscriptRow[] rows)
    {
        var collection = new TranscriptRows();
        foreach (var row in rows) collection.Append(row);
        var control = new TranscriptControl(collection) { Width = 600, Height = 900 };
        var window = new Window { Width = 640, Height = 940, Content = new ScrollViewer { Content = control } };
        Palette.Apply(window, "cr4k3r_j4x");
        window.Show();
        window.UpdateLayout();
        return (window, collection);
    }

    private static string Rendered(SelectableTextBlock t) =>
        t.Inlines is { Count: > 0 } i ? string.Concat(i.OfType<Run>().Select(r => r.Text)) : t.Text ?? "";

    private static Grid TableGrid(Visual root) =>
        Assert.Single(root.GetVisualDescendants().OfType<Grid>(), g => g.Name == "MarkdownTable");

    private static SelectableTextBlock Cell(Grid grid, int row, int column) =>
        (SelectableTextBlock)grid.Children.OfType<Border>()
            .Single(b => Grid.GetRow(b) == row && Grid.GetColumn(b) == column).Child!;

    [AvaloniaFact]
    public void AskUserQuestionRendersTableAndProseWithoutDuplicatingOnRefresh()
    {
        const string question = "Before I edit the setup wizard:\n\n" +
            "| Setting | Proposed |\n| --- | --- |\n| Build | Run tests in parallel |\n\n" +
            "Should I keep the default?";
        var (window, rows) = Show();
        try
        {
            var request = new global::Agent.InputRequest { Id = "setup", Kind = "prose", Question = question };
            WorkspaceViewModel.ShowInputQuestions(rows, [request], hasSnapshot: true);
            WorkspaceViewModel.ShowInputQuestions(rows, [request], hasSnapshot: true);
            window.UpdateLayout();

            var grid = TableGrid(window);
            Assert.Equal("Run tests in parallel", Rendered(Cell(grid, 1, 1)));
            var text = window.GetVisualDescendants().OfType<SelectableTextBlock>().Select(Rendered).ToArray();
            Assert.Contains("Before I edit the setup wizard:", text);
            Assert.Contains("Should I keep the default?", text);
            Assert.DoesNotContain(text, t => t.Contains("| ---") || t.Contains("\"question\""));
            Assert.Equal(1, rows.Count);

            WorkspaceViewModel.ShowInputQuestions(rows, [], hasSnapshot: true);
            window.UpdateLayout();
            Assert.Single(window.GetVisualDescendants().OfType<Grid>(), g => g.Name == "MarkdownTable");
            Assert.Contains(window.GetVisualDescendants().OfType<SelectableTextBlock>().Select(Rendered),
                t => t.Contains("Question no longer pending."));
            Assert.Equal(1, rows.Count);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void TableRendersAsAlignedGridWithoutLiteralPipes()
    {
        var (window, _) = Show(new TranscriptRow("a", TranscriptKind.Assistant,
            "| Name | Qty |\n|:-----|----:|\n| apple | 3 |\n| kiwi | 12 |"));
        var grid = TableGrid(window);
        Assert.Equal(2, grid.ColumnDefinitions.Count);
        Assert.Equal(3, grid.RowDefinitions.Count);

        var all = window.GetVisualDescendants().OfType<SelectableTextBlock>().Select(Rendered).ToList();
        Assert.DoesNotContain(all, t => t.Contains('|') || t.Contains("---"));

        // Header is bold; alignment follows the delimiter colons.
        Assert.Equal(FontWeight.Bold, Cell(grid, 0, 0).Inlines!.OfType<Run>().Single().FontWeight);
        Assert.Equal(TextAlignment.Right, Cell(grid, 1, 1).TextAlignment);
        Assert.Equal(TextAlignment.Left, Cell(grid, 1, 0).TextAlignment);

        // Columns are aligned: every cell in a column shares its left edge and width.
        for (int c = 0; c < 2; c++)
        {
            var cells = Enumerable.Range(0, 3).Select(r => (Border)Cell(grid, r, c).Parent!).ToList();
            Assert.All(cells, b => Assert.Equal(cells[0].Bounds.X, b.Bounds.X, 1));
            Assert.All(cells, b => Assert.Equal(cells[0].Bounds.Width, b.Bounds.Width, 1));
        }
        Assert.True(((Border)Cell(grid, 0, 1).Parent!).Bounds.X > ((Border)Cell(grid, 0, 0).Parent!).Bounds.X);
        window.Close();
    }

    [AvaloniaFact]
    public void CellsKeepInlineFormatting()
    {
        var (window, _) = Show(new TranscriptRow("a", TranscriptKind.Assistant,
            "| K | V |\n|---|---|\n| **bold** | `mono` [link](https://e.com) |"));
        var grid = TableGrid(window);
        Assert.Equal(FontWeight.Bold, Cell(grid, 1, 0).Inlines!.OfType<Run>().Single(r => r.Text == "bold").FontWeight);
        var runs = Cell(grid, 1, 1).Inlines!.OfType<Run>().ToList();
        Assert.Contains("Menlo", runs.Single(r => r.Text == "mono").FontFamily?.ToString());
        Assert.NotNull(runs.Single(r => r.Text == "link").TextDecorations);
        window.Close();
    }

    [AvaloniaFact]
    public void LongCellTextWrapsAndWideTablesScrollInsideTheRow()
    {
        var longText = string.Join(' ', Enumerable.Repeat("wrapping words", 40));
        var header = "| " + string.Join(" | ", Enumerable.Range(1, 6).Select(i => $"Column {i}")) + " |";
        var delimiter = "|" + string.Concat(Enumerable.Repeat("---|", 6));
        var body = "| " + longText + " | " + string.Join(" | ", Enumerable.Range(2, 5).Select(i => longText)) + " |";
        var (window, _) = Show(new TranscriptRow("a", TranscriptKind.Assistant,
            $"before\n\n{header}\n{delimiter}\n{body}\n\nafter"));

        var grid = TableGrid(window);
        var cell = Cell(grid, 1, 0);
        Assert.Equal(TextWrapping.Wrap, cell.TextWrapping);
        Assert.True(cell.Bounds.Width <= TranscriptTemplate.TableCellMaxWidth + 0.5, $"cell width {cell.Bounds.Width}");
        Assert.True(cell.Bounds.Height > 2 * cell.LineHeight, $"cell height {cell.Bounds.Height} did not wrap");

        // The table is wider than the row, but the scroller clamps it to the row width.
        var scroller = grid.FindAncestorOfType<ScrollViewer>()!;
        Assert.Equal(Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, scroller.HorizontalScrollBarVisibility);
        Assert.True(scroller.Extent.Width > scroller.Viewport.Width, $"extent {scroller.Extent.Width} viewport {scroller.Viewport.Width}");
        var control = Assert.Single(window.GetVisualDescendants().OfType<TranscriptControl>());
        Assert.True(scroller.Bounds.Width <= control.Bounds.Width, $"table {scroller.Bounds.Width} widened row {control.Bounds.Width}");
        var prose = window.GetVisualDescendants().OfType<SelectableTextBlock>().Select(Rendered).ToList();
        Assert.Contains("before", prose);
        Assert.Contains("after", prose);
        window.Close();
    }

    [AvaloniaFact]
    public void StreamingReplyBecomesATableAsRowsArrive()
    {
        var row = new TranscriptRow("a", TranscriptKind.Assistant, "Results:\n", streaming: true);
        var (window, rows) = Show(row);
        rows.AppendDelta("a", "| A | B |\n|--");
        window.UpdateLayout();
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<Grid>(), g => g.Name == "MarkdownTable");

        rows.AppendDelta("a", "-|---|\n| 1 | 2 |");
        window.UpdateLayout();
        var grid = TableGrid(window);
        Assert.Equal("2", Rendered(Cell(grid, 1, 1)));
        rows.AppendDelta("a", "\n| 3 | 4 |", complete: true);
        window.UpdateLayout();
        Assert.Equal("4", Rendered(Cell(TableGrid(window), 2, 1)));
        window.Close();
    }

    [AvaloniaFact]
    public void CodeBlocksAndOtherRowKindsStayLiteral()
    {
        var (window, _) = Show(
            new TranscriptRow("a", TranscriptKind.Assistant, "```\n" + Minimal + "\n```"),
            new TranscriptRow("u", TranscriptKind.User, Minimal));
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<Grid>(), g => g.Name == "MarkdownTable");
        var texts = window.GetVisualDescendants().OfType<SelectableTextBlock>().Select(Rendered).ToList();
        Assert.Equal(2, texts.Count(t => t == Minimal));
        window.Close();
    }

    [AvaloniaFact]
    public async Task SavedReplyFromHistoryRendersTable()
    {
        using var app = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(new SavedSession(), "fixture", app.Token);
        var window = new MainWindow { Width = 1400, Height = 1000, DataContext = vm };
        try
        {
            window.Show();
            vm.Selected = vm.Chats.Single();
            await vm.HistoryLoaded;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var grid = TableGrid(window);
            Assert.Equal("A", Rendered(Cell(grid, 0, 0)));
            Assert.Equal("2", Rendered(Cell(grid, 1, 1)));
            Assert.True(grid.IsEffectivelyVisible && grid.Bounds.Height > 0);
        }
        finally { window.Close(); app.Cancel(); }
    }

    private sealed class SavedSession : IAgentSession
    {
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("saved", "Saved chat", "", "")]);
        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield return new HistoryPage(true, [
                new() { Id = "u1", Role = "user", Content = "table please" },
                new() { Id = "a1", Role = "assistant", Content = Minimal }]);
        }
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
