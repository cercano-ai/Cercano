using System.Runtime.CompilerServices;
using Cercano.Desktop;
using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class MarkdownTableTests
{
    private const string Minimal = "| A | B |\n|---|---|\n| 1 | 2 |";

    private static string Text(IReadOnlyList<MarkdownRun> runs) => string.Concat(runs.Select(r => r.Text));

    [Fact]
    public void MinimalTableParsesAsTableBlock()
    {
        var table = Assert.IsType<MarkdownTable>(Assert.Single(MarkdownText.Parse(Minimal)));
        Assert.Equal(new[] { "A", "B" }, table.Header.Select(Text));
        var row = Assert.Single(table.Rows);
        Assert.Equal(new[] { "1", "2" }, row.Select(Text));
    }

    [Fact]
    public void DelimiterColonsSetColumnAlignment()
    {
        var table = Assert.IsType<MarkdownTable>(Assert.Single(MarkdownText.Parse(
            "a | b | c | d\n:-- | :-: | --: | ---\n1 | 2 | 3 | 4")));
        Assert.Equal(new[] { MarkdownAlign.Left, MarkdownAlign.Center, MarkdownAlign.Right, MarkdownAlign.None }, table.Aligns);
        Assert.Equal(new[] { "1", "2", "3", "4" }, table.Rows[0].Select(Text)); // pipes optional at the edges
    }

    [Fact]
    public void CellsKeepInlineFormatting()
    {
        var table = Assert.IsType<MarkdownTable>(Assert.Single(MarkdownText.Parse(
            "| Name | Note |\n|---|---|\n| **bold** | `a|b` and [x](https://e.com) |")));
        var name = Assert.Single(table.Rows[0][0]);
        Assert.Equal(new MarkdownRun("bold", MarkdownStyle.Strong), name);
        var note = table.Rows[0][1];
        Assert.Contains(note, r => r.Code && r.Text == "a|b"); // pipe inside a code span is not a separator
        Assert.Contains(note, r => r.Link && r.Text == "x" && r.Url == "https://e.com");
    }

    [Fact]
    public void EscapedPipeStaysInCell()
    {
        var table = Assert.IsType<MarkdownTable>(Assert.Single(MarkdownText.Parse("| a |\n|---|\n| x \\| y |")));
        Assert.Equal("x | y", Text(table.Rows[0][0]));
    }

    [Fact]
    public void RaggedRowsArePaddedOrTruncatedToHeader()
    {
        var table = Assert.IsType<MarkdownTable>(Assert.Single(MarkdownText.Parse(
            "| a | b |\n|---|---|\n| only |\n| 1 | 2 | 3 |")));
        Assert.Equal(new[] { "only", "" }, table.Rows[0].Select(Text));
        Assert.Equal(new[] { "1", "2" }, table.Rows[1].Select(Text));
    }

    [Fact]
    public void SurroundingContentIsPreserved()
    {
        var blocks = MarkdownText.Parse(
            "Intro line\n| A | B |\n|---|---|\n| 1 | 2 |\n\nafter\n\n```\n| not | table |\n|---|---|\n```\n- item");
        Assert.Equal(new[] { typeof(MarkdownParagraph), typeof(MarkdownTable), typeof(MarkdownParagraph), typeof(MarkdownCodeBlock), typeof(MarkdownItem) },
            blocks.Select(b => b.GetType()).ToArray());
        Assert.Equal("Intro line", Text(((MarkdownParagraph)blocks[0]).Runs));
        Assert.Equal("| not | table |\n|---|---|", ((MarkdownCodeBlock)blocks[3]).Text); // code stays verbatim
    }

    [Fact]
    public void TableEndsAtFirstLineWithoutPipe()
    {
        var blocks = MarkdownText.Parse("| A |\n|---|\n| 1 |\nplain text");
        Assert.Equal(new[] { typeof(MarkdownTable), typeof(MarkdownParagraph) }, blocks.Select(b => b.GetType()).ToArray());
    }

    [Theory]
    [InlineData("a | b")]                       // no delimiter row
    [InlineData("| a | b |\n| c | d |")]       // second row is not a delimiter
    [InlineData("| a | b |\n|---|")]           // column count mismatch
    [InlineData("x || y\n--")]                 // no pipe on the delimiter
    public void NonTablesStayParagraphs(string text)
    {
        Assert.All(MarkdownText.Parse(text), b => Assert.IsNotType<MarkdownTable>(b));
    }

    [Fact]
    public void StreamingPrefixesNeverThrowAndCompleteIntoATable()
    {
        const string full = "Here:\n| Col | Other |\n|:---|---:|\n| **x** | y |\n";
        for (int n = 0; n <= full.Length; n++) _ = MarkdownText.Parse(full[..n]);
        // A half-typed delimiter row stays literal text until its column count matches.
        Assert.DoesNotContain(MarkdownText.Parse("| Col | Other |\n|:---|"), b => b is MarkdownTable);
        Assert.Contains(MarkdownText.Parse(full), b => b is MarkdownTable);
    }

    [Fact]
    public void InfoProjectionAlsoParsesTables()
    {
        Assert.Contains(TranscriptDisplay.Info(Minimal), b => b is MarkdownTable);
    }

    [Fact]
    public async Task SavedAssistantReplyKeepsTableMarkdownForRendering()
    {
        using var agent = new SavedSession();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(agent, "local", CancellationToken.None);
        vm.Selected = vm.Chats.First();
        await vm.HistoryLoaded;
        var row = Enumerable.Range(0, vm.Transcript.Count).Select(i => vm.Transcript[i]).Single(r => r.Id == "answer");
        Assert.Equal(TranscriptKind.Assistant, row.Kind);
        Assert.Contains(MarkdownText.Parse(row.Text), b => b is MarkdownTable);
    }

    private sealed class SavedSession : IAgentSession
    {
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("a", "First", "", "")]);
        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield return new(true, [
                new() { Id = "prompt", Role = "user", Content = "table please" },
                new() { Id = "answer", Role = "assistant", Content = Minimal }]);
        }
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
