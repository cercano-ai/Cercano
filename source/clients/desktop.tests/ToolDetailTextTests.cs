using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class ToolDetailTextTests
{
    [Theory]
    [InlineData("plain **log**\r\n{\"ok\":true}\t")]
    [InlineData("{\"ok\":")]
    [InlineData("[1,]")]
    [InlineData("[1]… truncated")]
    [InlineData("[1] [2]")]
    [InlineData("null")]
    public void MixedResultStaysLiteral(string result)
    {
        var row = Row("[{},[]]", result);
        var segments = ToolDetailText.Format(row)!;
        Assert.Equal("[\n  {},\n  []\n]\n" + result, Text(segments));
        Assert.Equal(new ToolDetailText.Segment(result), segments[^1]);
        Assert.Equal(result, row.DetailResult);
    }

    [Fact]
    public void JsonErrorResultFormatsIndependentlyOfLiteralArguments()
    {
        const string args = "\t[redacted] ";
        var row = Row(args, " { \"x\" : -0.10e+020, \"x\":\"é\\u003C\\/\\\"\" } ");
        row.DetailIsError = true;
        var segments = ToolDetailText.Format(row)!;
        Assert.Equal(args + "\nError: {\n  \"x\": -0.10e+020,\n  \"x\": \"é\\u003C\\/\\\"\"\n}", Text(segments));
        Assert.Equal(new ToolDetailText.Segment(args), segments[0]);
        Assert.Equal(args, row.DetailArgs);
    }

    [Fact]
    public void TwoLiteralBodiesNeedNoDisplayProjection() =>
        Assert.Null(ToolDetailText.Format(Row("{broken", "plain result")));

    private static TranscriptRow Row(string args, string result) =>
        new("synthetic", TranscriptKind.Tool, "summary") { DetailArgs = args, DetailResult = result };

    private static string Text(IEnumerable<ToolDetailText.Segment> segments) =>
        string.Concat(segments.Select(segment => segment.Text));
}
