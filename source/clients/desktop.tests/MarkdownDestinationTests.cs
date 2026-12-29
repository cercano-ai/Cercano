using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class MarkdownDestinationTests
{
    [Theory]
    [InlineData("[x](())", "()")]
    [InlineData("[x](a(b)c)", "a(b)c")]
    [InlineData("[x](a(b(c)d)e)", "a(b(c)d)e")]
    [InlineData("[x](u \"\")", "u")]
    [InlineData("[x](u 't')", "u")]
    [InlineData("[x](a(b)\t\"a ) and ( title\" )", "a(b)")]
    [InlineData("[x](u \"a \\\"quote\\\"\")", "u")]
    public void CompleteLinkConsumesDestinationAndTitleButNotFollowingText(string link, string target)
    {
        var runs = MarkdownText.ParseInlines(link + " tail");

        Assert.Equal(2, runs.Count);
        Assert.Equal("x", runs[0].Text);
        Assert.True(runs[0].Link);
        Assert.Equal(target, runs[0].Url);
        Assert.Equal(target, Assert.IsType<MarkdownLink>(runs[0].InteractiveLink).Target);
        Assert.Equal(new MarkdownRun(" tail"), runs[1]);
    }

    [Theory]
    [InlineData("[x](()")]
    [InlineData("[x](a(b(c)")]
    [InlineData("[x](u \"")]
    [InlineData("[x](u \"t)")]
    [InlineData("[x](u 't\")")]
    [InlineData("[x](u \"t\"")]
    [InlineData("[x](u \"t\"z)")]
    [InlineData("[x](u title)")]
    public void IncompleteOrMalformedLinkRemainsLiteral(string text)
    {
        Assert.Equal(new MarkdownRun(text), Assert.Single(MarkdownText.ParseInlines(text)));
    }

    [Fact]
    public void StyledLabelRunsStillShareOneInteractiveLink()
    {
        var runs = MarkdownText.ParseInlines("[a *b*](u(v) 'title')[c](u(v))");

        Assert.Equal(3, runs.Count);
        var link = Assert.IsType<MarkdownLink>(runs[0].InteractiveLink);
        Assert.Equal("u(v)", link.Target);
        Assert.Equal(MarkdownStyle.Emphasis, runs[1].Style);
        Assert.Same(link, runs[1].InteractiveLink);
        Assert.NotSame(link, Assert.IsType<MarkdownLink>(runs[2].InteractiveLink));
    }

    [Fact]
    public void ImagesKeepTheirExistingSyntaxAndLocalReferenceRules()
    {
        var image = Assert.Single(MarkdownText.ParseInlines("![x](local.png)"));
        Assert.Equal(new MarkdownRun("x", Link: true, Url: "local.png", Image: true), image);

        foreach (var text in new[] { "![x](https://example.test/x.png)", "![x](local.png 'title')" })
            Assert.Equal(new MarkdownRun(text), Assert.Single(MarkdownText.ParseInlines(text)));
    }
}
