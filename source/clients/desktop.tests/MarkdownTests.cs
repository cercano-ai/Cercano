using Cercano.Desktop;
using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class MarkdownTests
{
    private static IReadOnlyList<MarkdownBlock> Parse(string text) => MarkdownText.Parse(text);

    [Fact]
    public void PlainTextIsOneParagraphOfNormalRuns()
    {
        var blocks = Parse("just plain words");
        var paragraph = Assert.IsType<MarkdownParagraph>(Assert.Single(blocks));
        var run = Assert.Single(paragraph.Runs);
        Assert.Equal(new MarkdownRun("just plain words"), run);
    }

    [Fact]
    public void MultiLineParagraphKeepsLineBreaks()
    {
        var blocks = Parse("first line\nsecond line");
        var paragraph = Assert.IsType<MarkdownParagraph>(Assert.Single(blocks));
        var run = Assert.Single(paragraph.Runs);
        Assert.Equal("first line\nsecond line", run.Text);
    }

    [Fact]
    public void BlankLinesSplitParagraphs()
    {
        var blocks = Parse("one\n\ntwo");
        Assert.Equal(2, blocks.Count);
        Assert.Equal("one", Assert.IsType<MarkdownParagraph>(blocks[0]).Runs[0].Text);
        Assert.Equal("two", Assert.IsType<MarkdownParagraph>(blocks[1]).Runs[0].Text);
    }

    [Fact]
    public void HeadingsUseLevelsAndDropMarkers()
    {
        var h1 = Assert.IsType<MarkdownHeading>(Assert.Single(Parse("# Title")));
        Assert.Equal(1, h1.Level);
        Assert.Equal("Title", Assert.Single(h1.Runs).Text);
        var h3 = Assert.IsType<MarkdownHeading>(Assert.Single(Parse("###  Deep")));
        Assert.Equal(3, h3.Level);
        Assert.Equal("Deep", Assert.Single(h3.Runs).Text);
    }

    [Theory]
    [InlineData("#NoSpace")]
    [InlineData("#5 tag")]
    public void HashesWithoutSpaceStayLiteral(string text)
    {
        var paragraph = Assert.IsType<MarkdownParagraph>(Assert.Single(Parse(text)));
        Assert.Equal(new MarkdownRun(text), Assert.Single(paragraph.Runs));
    }

    [Fact]
    public void StrongEmphasisAndBoth()
    {
        var runs = Assert.IsType<MarkdownParagraph>(Assert.Single(Parse("a **bold** b"))).Runs;
        Assert.Equal(new MarkdownRun("bold", MarkdownStyle.Strong), runs[1]);

        runs = Assert.IsType<MarkdownParagraph>(Assert.Single(Parse("a *ital* b"))).Runs;
        Assert.Equal(new MarkdownRun("ital", MarkdownStyle.Emphasis), runs[1]);

        runs = Assert.IsType<MarkdownParagraph>(Assert.Single(Parse("***both***"))).Runs;
        var both = Assert.Single(runs);
        Assert.Equal(MarkdownStyle.Strong | MarkdownStyle.Emphasis, both.Style);
        Assert.Equal("both", both.Text);
    }

    [Fact]
    public void UnderscoresEmphasizeOnlyAtWordBoundaries()
    {
        var runs = Assert.IsType<MarkdownParagraph>(Assert.Single(Parse("a _em_ b"))).Runs;
        Assert.Equal(new MarkdownRun("em", MarkdownStyle.Emphasis), runs[1]);

        var literal = Assert.IsType<MarkdownParagraph>(Assert.Single(Parse("snake_case_var"))).Runs;
        Assert.Equal(new MarkdownRun("snake_case_var"), Assert.Single(literal));
    }

    [Fact]
    public void InlineCodeSpansDoNotParseTheirContents()
    {
        var runs = Assert.IsType<MarkdownParagraph>(Assert.Single(Parse("use `a **b** c` here"))).Runs;
        Assert.Equal(new MarkdownRun("a **b** c", Code: true), runs[1]);
    }

    [Fact]
    public void PromptCodeSpansKeepEverythingElseLiteral()
    {
        Assert.Equal(
            [new MarkdownRun("run "), new MarkdownRun("git add a_b.cs", Code: true), new MarkdownRun(" then **git** commit\n\\*x*")],
            MarkdownText.ParseCodeSpans("run `git add a_b.cs` then **git** commit\n\\*x*"));
        Assert.Equal([new MarkdownRun("a `b", Code: true)], MarkdownText.ParseCodeSpans("``a `b``"));
        Assert.Null(MarkdownText.ParseCodeSpans("git add . && git commit"));
        Assert.Null(MarkdownText.ParseCodeSpans("a `code"));
        Assert.Null(MarkdownText.ParseCodeSpans("a `multi\nline` b"));
        Assert.Null(MarkdownText.ParseCodeSpans("empty `` and ` ` spans"));
    }

    [Fact]
    public void UnclosedMarkersStayLiteral()
    {
        var runs = Assert.IsType<MarkdownParagraph>(Assert.Single(Parse("a **bold and b"))).Runs;
        Assert.Equal("a **bold and b", Assert.Single(runs).Text);

        runs = Assert.IsType<MarkdownParagraph>(Assert.Single(Parse("a `code"))).Runs;
        Assert.Equal("a `code", Assert.Single(runs).Text);

        runs = Assert.IsType<MarkdownParagraph>(Assert.Single(Parse("see [docs](https"))).Runs;
        Assert.Equal("see [docs](https", Assert.Single(runs).Text);
    }

    [Fact]
    public void BackslashEscapesMarkdownPunctuation()
    {
        var runs = Assert.IsType<MarkdownParagraph>(Assert.Single(Parse(@"\*not emphasis\*"))).Runs;
        Assert.Equal(new MarkdownRun("*not emphasis*"), Assert.Single(runs));
    }

    [Fact]
    public void FencedCodeBlocksCaptureLanguageAndBody()
    {
        var block = Assert.IsType<MarkdownCodeBlock>(Assert.Single(Parse("```csharp\nvar x = 1;\n```")));
        Assert.Equal("csharp", block.Language);
        Assert.Equal("var x = 1;", block.Text);
    }

    [Fact]
    public void UnclosedFenceConsumesTheRestLikeGlamour()
    {
        var block = Assert.IsType<MarkdownCodeBlock>(Assert.Single(Parse("```\nstill streaming")));
        Assert.Equal("", block.Language);
        Assert.Equal("still streaming", block.Text);
    }

    [Fact]
    public void TildeFencesUseTheirOwnCloser()
    {
        var block = Assert.IsType<MarkdownCodeBlock>(Assert.Single(Parse("~~~\nbody\n~~~")));
        Assert.Equal("body", block.Text);
    }

    [Fact]
    public void BulletAndNumberedItemsKeepMarkersAndIndents()
    {
        var blocks = Parse("- one\n- two\n  - nested\n3. third");
        Assert.Equal(4, blocks.Count);
        var one = Assert.IsType<MarkdownItem>(blocks[0]);
        Assert.False(one.Ordered);
        Assert.Equal("one", Assert.Single(one.Runs).Text);
        var nested = Assert.IsType<MarkdownItem>(blocks[2]);
        Assert.Equal(2, nested.Indent);
        var third = Assert.IsType<MarkdownItem>(blocks[3]);
        Assert.True(third.Ordered);
        Assert.Equal("3", third.Marker);
    }

    [Fact]
    public void LinksCarryTheirUrlAndStyleNestedRuns()
    {
        var runs = Assert.IsType<MarkdownParagraph>(Assert.Single(Parse("see [the *docs*](https://example.com) now"))).Runs;
        Assert.Equal(new MarkdownRun("see "), runs[0]);
        var link = Assert.IsType<MarkdownLink>(runs[1].InteractiveLink);
        Assert.Equal("https://example.com", link.Target);
        Assert.Same(link, runs[2].InteractiveLink);
        Assert.Equal(new MarkdownRun("the ", Link: true, Url: "https://example.com") { InteractiveLink = link }, runs[1]);
        Assert.Equal(new MarkdownRun("docs", MarkdownStyle.Emphasis, Link: true, Url: "https://example.com") { InteractiveLink = link }, runs[2]);
        Assert.Equal(new MarkdownRun(" now"), runs[^1]);
    }

    [Fact]
    public void RemoteImageMarkersStayLiteral()
    {
        var paragraph = Assert.IsType<MarkdownParagraph>(Assert.Single(Parse("![alt](https://x.png)")));
        Assert.Equal(new MarkdownRun("![alt](https://x.png)"), Assert.Single(paragraph.Runs));
    }

    [Fact]
    public void QuotesMergeConsecutiveLinesAndStripMarkers()
    {
        var quote = Assert.IsType<MarkdownQuote>(Assert.Single(Parse("> first\n> second")));
        var run = Assert.Single(quote.Runs);
        Assert.Equal("first\nsecond", run.Text);
    }

    [Fact]
    public void RulesMatchThreeMarkerLines()
    {
        Assert.IsType<MarkdownRule>(Assert.Single(Parse("---")));
        Assert.IsType<MarkdownRule>(Assert.Single(Parse("***")));
        Assert.IsType<MarkdownRule>(Assert.Single(Parse("___")));
    }

    [Fact]
    public void MixedDocumentOrdersBlocks()
    {
        var text = "# Head\n\npara with `code`.\n\n- item\n\n> quote\n\n---\n\n```go\nx\n```\n";
        var blocks = Parse(text);
        Assert.Equal(new[]
        {
            typeof(MarkdownHeading),
            typeof(MarkdownParagraph),
            typeof(MarkdownItem),
            typeof(MarkdownQuote),
            typeof(MarkdownRule),
            typeof(MarkdownCodeBlock),
        }, blocks.Select(b => b.GetType()).ToArray());
    }

    [Fact]
    public void CarriageReturnsAreNormalized()
    {
        var paragraph = Assert.IsType<MarkdownParagraph>(Assert.Single(Parse("a\r\nb")));
        Assert.Equal("a\nb", Assert.Single(paragraph.Runs).Text);
    }

    [Fact]
    public void EmphasisRunAndFollowingLiteralStaySeparateRuns()
    {
        var runs = Assert.IsType<MarkdownParagraph>(Assert.Single(Parse("**a**b"))).Runs;
        Assert.Equal(new MarkdownRun("a", MarkdownStyle.Strong), runs[0]);
        Assert.Equal(new MarkdownRun("b"), runs[1]);
    }

    [Fact]
    public void ParseNeverThrowsOnLargeAdversarialInput()
    {
        var hostile = new string('*', 10_000) + "[" + new string('`', 5_000);
        var blocks = Parse(hostile);
        Assert.NotEmpty(blocks);
    }
}
