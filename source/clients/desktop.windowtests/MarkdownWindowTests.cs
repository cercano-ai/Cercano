using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using Cercano.Desktop;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public sealed class MarkdownWindowTests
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

    private static StackPanel MarkdownPanel(Window window)
    {
        var control = Assert.Single(window.GetVisualDescendants().OfType<TranscriptControl>());
        var template = Assert.Single(control.Children.OfType<Border>());
        // Assistant rows stack the wordmark label over the Markdown panel.
        var host = Assert.IsType<StackPanel>(template.Child);
        return Assert.IsType<StackPanel>(Assert.Single(host.Children.OfType<StackPanel>()));
    }

    [AvaloniaFact]
    public void AssistantMarkdownRendersStyledBlocksInDocumentOrder()
    {
        const string text =
            "# Title\n\n**bold** plus `code` and a [link](https://example.com)\n\n- item one\n\n" +
            "```csharp\nvar x = 1;\n```\n\n> quoted\n\n---\n\nplain tail";
        var window = Show(new TranscriptRow("a", TranscriptKind.Assistant, text));
        var panel = MarkdownPanel(window);

        Assert.Collection(panel.Children,
            heading => Assert.Equal("Title", Text(Assert.IsType<SelectableTextBlock>(heading))),
            paragraph => Assert.IsType<SelectableTextBlock>(paragraph),
            item => Assert.StartsWith("•  ", Text(Assert.IsType<SelectableTextBlock>(item))),
            code => Assert.IsType<Border>(code),
            quote => Assert.IsType<Border>(quote),
            rule => Assert.IsType<Border>(rule),
            tail => Assert.Equal("plain tail", Text(Assert.IsType<SelectableTextBlock>(tail))));

        // Headings render Bright/bold per the terminal's Glamour style.
        var headingRun = panel.Children.OfType<SelectableTextBlock>().First()
            .Inlines!.OfType<Run>().Single();
        Assert.Equal(FontWeight.Bold, headingRun.FontWeight);
        window.Close();
    }

    [AvaloniaFact]
    public void InlineRunsCarryTerminalStyling()
    {
        var window = Show(new TranscriptRow("a", TranscriptKind.Assistant,
            "**bold** and `mono` and [link](https://example.com)"));
        var prose = MarkdownPanel(window).Children.OfType<SelectableTextBlock>().Single();
        var runs = prose.Inlines!.OfType<Run>().ToList();
        Assert.Equal(5, runs.Count);

        Assert.Equal("bold", runs[0].Text);
        Assert.Equal(FontWeight.Bold, runs[0].FontWeight);

        Assert.Equal("mono", runs[2].Text);
        Assert.Contains("Menlo", runs[2].FontFamily?.ToString());

        Assert.Equal("link", runs[4].Text);
        Assert.NotNull(runs[4].TextDecorations);

        Assert.Equal(" and ", runs[1].Text); // literal text between markers survives
        Assert.Equal(" and ", runs[3].Text);
        window.Close();
    }

    [AvaloniaFact]
    public void CodeBlocksShowLanguageLabelAndCanvas()
    {
        var window = Show(new TranscriptRow("a", TranscriptKind.Assistant,
            "```csharp\nvar x = 1;\n```"));
        var border = MarkdownPanel(window).Children.OfType<Border>().Single();
        var label = border.GetVisualDescendants().OfType<TextBlock>()
            .Single(t => t.Text == "csharp");
        var code = border.GetVisualDescendants().OfType<SelectableTextBlock>().Single();
        Assert.Equal("var x = 1;", code.Text);
        Assert.Contains("Menlo", code.FontFamily?.ToString());
        window.Close();
    }

    [AvaloniaFact]
    public void MarkdownPanelRebuildsOnStreamingUpdates()
    {
        var row = new TranscriptRow("a", TranscriptKind.Assistant, "start", streaming: true);
        var collection = new TranscriptRows();
        collection.Append(row);
        var control = new TranscriptControl(collection) { Width = 600, Height = 900 };
        var window = new Window { Width = 640, Height = 940, Content = new ScrollViewer { Content = control } };
        Palette.Apply(window, "cr4k3r_j4x");
        window.Show();
        window.UpdateLayout();

        collection.AppendDelta("a", " with **bold** tail");
        window.UpdateLayout();
        var panel = MarkdownPanel(window);
        var runs = panel.Children.OfType<SelectableTextBlock>().Single().Inlines!.OfType<Run>().ToList();
        Assert.Contains(runs, r => r.Text == "bold" && r.FontWeight == FontWeight.Bold);

        collection.AppendDelta("a", "", complete: true);
        window.UpdateLayout();
        Assert.False(row.IsStreaming);
        window.Close();
    }

    [AvaloniaFact]
    public void PlainAssistantTextKeepsOneParagraph()
    {
        var window = Show(new TranscriptRow("a", TranscriptKind.Assistant, "just words"));
        var panel = MarkdownPanel(window);
        var prose = Assert.IsType<SelectableTextBlock>(Assert.Single(panel.Children));
        Assert.Equal("just words", Text(prose));
        window.Close();
    }

    [AvaloniaFact]
    public void OtherKindsKeepTheirPlainRendering()
    {
        var window = Show(
            new TranscriptRow("u", TranscriptKind.User, "**not markdown**"),
            new TranscriptRow("t", TranscriptKind.Tool, "*not markdown*"));
        var texts = window.GetVisualDescendants().OfType<SelectableTextBlock>()
            .Select(t => t.Text).ToList();
        Assert.Contains("**not markdown**", texts);
        Assert.Contains("*not markdown*", texts);
        window.Close();
    }

    private const string Completion =
        "<host:task-completions>\n[{\"task_id\":\"task_123\",\"child_id\":\"id\",\"status\":\"completed\"}]\n</host:task-completions>\n" +
        "Delegated tasks have finished. Inspect their retained results with task_inspect, then decide what to report.";

    private static StackPanel RowPanel(Window window)
    {
        var control = Assert.Single(window.GetVisualDescendants().OfType<TranscriptControl>());
        var template = Assert.Single(control.Children.OfType<Border>());
        var host = Assert.IsAssignableFrom<Panel>(template.Child);
        return Assert.IsType<StackPanel>(Assert.Single(host.Children.OfType<StackPanel>()));
    }

    [AvaloniaFact]
    public void InfoHostEnvelopeRendersPrettyJsonAndProse()
    {
        var row = new TranscriptRow("i", TranscriptKind.Info, Completion);
        var window = Show(row);
        var panel = RowPanel(window);
        var all = string.Concat(window.GetVisualDescendants().OfType<SelectableTextBlock>().Select(Text));
        Assert.DoesNotContain("<host:task-completions>", all);

        var code = Assert.IsType<Border>(panel.Children[0]);
        var json = code.GetVisualDescendants().OfType<SelectableTextBlock>().Single();
        Assert.Equal("[\n  {\n    \"task_id\": \"task_123\",\n    \"child_id\": \"id\",\n    \"status\": \"completed\"\n  }\n]",
            json.Text!.Replace("\r\n", "\n"));
        Assert.Contains(code.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "json");

        var prose = Assert.IsType<SelectableTextBlock>(panel.Children[1]);
        var runs = prose.Inlines!.OfType<Run>().ToList();
        var inspect = Assert.Single(runs, r => r.Text == "task_inspect");
        Assert.Contains("Menlo", inspect.FontFamily?.ToString());
        Assert.StartsWith("Delegated tasks have finished.", Text(prose));
        Assert.Equal(Completion, row.Text); // underlying data stays intact
        window.Close();
    }

    [AvaloniaFact]
    public void InfoMarkdownRendersFencedCode()
    {
        var window = Show(new TranscriptRow("i", TranscriptKind.Info, "_note_\n\n```\nls *.go\n```"));
        var panel = RowPanel(window);
        var code = Assert.IsType<Border>(panel.Children[1]);
        Assert.Equal("ls *.go", code.GetVisualDescendants().OfType<SelectableTextBlock>().Single().Text);
        window.Close();
    }

    [AvaloniaFact]
    public void MalformedHostEnvelopeStaysLiteralCode()
    {
        const string text = "<host:task-completions>\n[not json\n</host:task-completions>\nafter";
        var window = Show(new TranscriptRow("i", TranscriptKind.Info, text));
        var panel = RowPanel(window);
        var code = Assert.IsType<Border>(panel.Children[0]);
        Assert.Equal("[not json", code.GetVisualDescendants().OfType<SelectableTextBlock>().Single().Text);
        Assert.Equal("after", Text(Assert.IsType<SelectableTextBlock>(panel.Children[1])));
        window.Close();
    }

    [AvaloniaFact]
    public void ToolOutputStaysLiteralAndSelectable()
    {
        const string text = "bash: **not bold** `x` <b>y</b> *.go";
        var row = new TranscriptRow("t", TranscriptKind.Tool, text) { ToolUseId = "tu" };
        var window = Show(row);
        var texts = window.GetVisualDescendants().OfType<SelectableTextBlock>().ToList();
        // The compact action line humanizes the tool name; the rest stays literal (no Markdown).
        var body = Assert.Single(texts, t => t.Text == "Bash · **not bold** `x` <b>y</b> *.go");
        Assert.Contains("Menlo", body.FontFamily?.ToString());
        Assert.Equal(text, row.Text);
        window.Close();
    }

    [AvaloniaFact]
    public void ExpandedToolDetailKeepsPlainResultLiteralInOneCodeBlock()
    {
        var row = new TranscriptRow("t", TranscriptKind.Tool, "bash: Completed") { ToolUseId = "tu" };
        row.DetailArgs = "{\n  \"cmd\": \"ls\"\n}";
        row.DetailResult = "a_b *c*\nline2";
        row.HasDetail = true;
        row.Expanded = true;
        row.ShowDetail($"{row.DetailArgs}\n{row.DetailResult}");
        var window = Show(row);
        var panel = RowPanel(window);
        var code = Assert.IsType<Border>(Assert.Single(panel.Children));
        var text = code.GetVisualDescendants().OfType<SelectableTextBlock>().Single();
        Assert.Equal($"{row.DetailArgs}\n{row.DetailResult}", Text(text)); // literal: no emphasis parsing
        Assert.Contains("Menlo", text.FontFamily?.ToString());
        Assert.Equal($"{row.DetailArgs}\n{row.DetailResult}", row.Text);
        window.Close();
    }

    private static string Text(SelectableTextBlock block) =>
        block.Inlines is { Count: > 0 } inlines
            ? string.Concat(inlines.OfType<Run>().Select(r => r.Text))
            : block.Text ?? "";
}
