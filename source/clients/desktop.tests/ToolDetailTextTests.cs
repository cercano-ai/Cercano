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
    public void FencedCodeIsHighlightedWithoutChangingBody()
    {
        const string result = "before\n```python\nreturn 42\n```\nafter";
        var segments = Assert.IsType<List<ToolDetailText.Segment>>(ToolDetailText.Format(Row("plain", result)));
        Assert.Equal("plain\n" + result, Text(segments));
        Assert.Contains(new ToolDetailText.Segment("return", "Link"), segments);
    }

    [Fact]
    public void TwoLiteralBodiesNeedNoDisplayProjection() =>
        Assert.Null(ToolDetailText.Format(Row("{broken", "plain result")));

    [Theory]
    [InlineData("Read", "path", "demo.PY")]
    [InlineData("read_file", "file_path", "dir/demo.py")]
    public void ReadHighlightsBySuppliedPathWithoutAccessingIt(string tool, string key, string path)
    {
        var args = $$"""{"{{key}}":"{{path}}","offset":4}""";
        const string result = "def example():\r\n\treturn 42 # comment\r\n";
        var segments = ToolDetailText.Format(tool, args, result, false)!;
        Assert.EndsWith("\n" + result, Text(segments));
        Assert.Contains(new ToolDetailText.Segment("return", "Link"), segments);
        Assert.Contains(new ToolDetailText.Segment("# comment", "Muted"), segments);
        Assert.Contains(new ToolDetailText.Segment("42", "Gold"), segments);
    }

    [Fact]
    public void WriteDisplaysSourceAndRetainsMetadataAndOtherEscapes()
    {
        const string args = """{"path":"a.go","content":"\treturn \"ok\"\n","nested":{"content":"keep\nquoted"},"mode":42}""";
        var row = Row(args, "written");
        row.DetailToolName = "write_file";
        var segments = ToolDetailText.Format(row)!;
        Assert.Contains("\"content\":\n\treturn \"ok\"\n  \"nested\":", Text(segments));
        Assert.Contains("\"content\": \"keep\\nquoted\"", Text(segments));
        Assert.Contains(new ToolDetailText.Segment("return", "Link"), segments);
        Assert.Contains(new ToolDetailText.Segment("42", "Gold"), segments);
        Assert.Equal(args, row.DetailArgs);
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("edit_file")]
    public void EditDisplaysOldAndNewLinesWithMetadata(string tool)
    {
        const string args = """{"path":"a.txt","old_string":"before\n[redacted]","new_string":"after\nsecond\n","replace_all":true}""";
        var segments = ToolDetailText.Format(tool, args, "edited", false)!;
        Assert.Contains("\"old_string\":\n- before\n- [redacted]\n  \"new_string\":\n+ after\n+ second\n  \"replace_all\": true", Text(segments));
        Assert.Contains(new ToolDetailText.Segment("- [redacted]", "Error"), segments);
        Assert.Contains(new ToolDetailText.Segment("+ second\n", "Success"), segments);
    }

    [Fact]
    public void UnifiedDiffColorsPatchWithoutRewritingIt()
    {
        const string patch = "--- a/x\r\n+++ b/x\r\n@@ -1,2 +1,2 @@\r\n context\r\n-before\r\n+after\r\n";
        var segments = ToolDetailText.Format("other", "plain", patch, false)!;
        Assert.Equal("plain\n" + patch, Text(segments));
        Assert.Contains(new ToolDetailText.Segment("+++ b/x\r\n", "Muted"), segments);
        Assert.Contains(new ToolDetailText.Segment("@@ -1,2 +1,2 @@\r\n", "Link"), segments);
        Assert.Contains(new ToolDetailText.Segment("-before\r\n", "Error"), segments);
        Assert.Contains(new ToolDetailText.Segment("+after\r\n", "Success"), segments);
        Assert.Null(ToolDetailText.Format("other", "plain", "--- label\nplain\n+++ count", false));
    }

    [Fact]
    public void ShellDisplaysMultilineCommandsAndKeepsMetadata()
    {
        const string args = """{"command":"printf \"%s\" \"$NAME\" | cat\necho done","timeout":5}""";
        var segments = ToolDetailText.Format("bash", args, "done", false)!;
        Assert.Contains("printf \"%s\" \"$NAME\" | cat\necho done", Text(segments));
        foreach (var command in new[] { "printf", "cat", "echo" })
            Assert.Contains(new ToolDetailText.Segment(command, "Link"), segments);
        Assert.Contains("\"timeout\": 5", Text(segments));
    }

    [Fact]
    public void SingleLineShellCommandKeepsOriginalJsonEscapesAndSyntaxColors()
    {
        const string args = """{"command":"l\u0073 \"a\/b\" \u0026& echo 😀"}""";
        var segments = ToolDetailText.Format("bash", args, "", false)!;
        Assert.Equal("""
            {
              "command": "l\u0073 \"a\/b\" \u0026& echo 😀"
            }
            """, Text(segments));
        Assert.Contains(new ToolDetailText.Segment(@"l\u0073", "Link"), segments);
        Assert.Contains(new ToolDetailText.Segment("\\\"a\\/b\\\"", "InlineCode"), segments);
        Assert.Contains(new ToolDetailText.Segment(@"\u0026&", "Muted"), segments);
        Assert.Contains(new ToolDetailText.Segment("echo", "Link"), segments);
    }

    [Fact]
    public void RunCommandHighlightsBashScriptWithoutFlatteningArgv()
    {
        const string args = """{"cmd":["bash","-lc","printf \"%s\" \"two words\" | c\u0061t\necho done","label with spaces","","|"],"cwd":"/synthetic/work","timeout_seconds":5}""";
        var row = Row(args, "plain *result*");
        row.DetailToolName = "RunCommand";
        var segments = ToolDetailText.Format(row)!;
        Assert.Equal("""
            {
              "cmd": [
                "bash",
                "-lc",
                "printf \"%s\" \"two words\" | c\u0061t\necho done",
                "label with spaces",
                "",
                "|"
              ],
              "cwd": "/synthetic/work",
              "timeout_seconds": 5
            }
            plain *result*
            """, Text(segments));
        foreach (var command in new[] { "bash", "printf", @"c\u0061t", "echo" })
            Assert.Contains(new ToolDetailText.Segment(command, "Link"), segments);
        Assert.Contains(new ToolDetailText.Segment("|", "Muted"), segments);
        Assert.Contains(new ToolDetailText.Segment("\"|\"", "InlineCode"), segments);
        Assert.Equal(args, row.DetailArgs);
    }

    [Fact]
    public void RunCommandLeavesNonShellArgumentsAndNestedCmdLiteral()
    {
        const string args = """{"cmd":["/synthetic/program with spaces","-c","echo hi | cat"],"metadata":{"cmd":["bash","-lc","echo hi"]}}""";
        var segments = ToolDetailText.Format("RunCommand", args, "", false)!;
        Assert.Contains(new ToolDetailText.Segment("/synthetic/program with spaces", "Link"), segments);
        Assert.Contains(new ToolDetailText.Segment("\"echo hi | cat\"", "InlineCode"), segments);
        Assert.Contains(new ToolDetailText.Segment("\"echo hi\"", "InlineCode"), segments);
        Assert.DoesNotContain(new ToolDetailText.Segment("echo", "Link"), segments);
    }

    [Fact]
    public void HighlightLimitsFallBackToTheFullLiteralBody()
    {
        const string args = """{"path":"a.py"}""";
        foreach (var result in new[] { new string('x', ToolDetailText.TextLimit + 1),
                     string.Concat(Enumerable.Repeat("return 42\n", ToolDetailText.RunLimit)) })
        {
            var segments = ToolDetailText.Format("read", args, result, false)!;
            Assert.Equal(new ToolDetailText.Segment(result), segments[^1]);
        }
    }

    private static TranscriptRow Row(string args, string result) =>
        new("synthetic", TranscriptKind.Tool, "summary") { DetailArgs = args, DetailResult = result };

    private static string Text(IEnumerable<ToolDetailText.Segment> segments) =>
        string.Concat(segments.Select(segment => segment.Text));
}
