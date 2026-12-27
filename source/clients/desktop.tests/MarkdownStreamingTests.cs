using Xunit;

namespace Cercano.Desktop.Tests;

public class MarkdownStreamingTests
{
    [Theory]
    [InlineData("x*")]
    [InlineData("x**")]
    public void PartialOpenerStaysLiteral(string text)
    {
        var paragraph = Assert.IsType<MarkdownParagraph>(Assert.Single(MarkdownText.Parse(text)));
        Assert.Equal(text, string.Concat(paragraph.Runs.Select(run => run.Text)));
    }

    [Fact]
    public void EveryPrefixOfFormattedReplyCanRender()
    {
        const string reply = "Here is **bold**, *italic* and ***both***.";
        for (var i = 1; i <= reply.Length; i++) MarkdownText.Parse(reply[..i]);
    }
}
