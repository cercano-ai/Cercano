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
            new TranscriptRow("i", TranscriptKind.Info, "*not markdown*"));
        var texts = window.GetVisualDescendants().OfType<SelectableTextBlock>()
            .Select(t => t.Text).ToList();
        Assert.Contains("**not markdown**", texts);
        Assert.Contains("*not markdown*", texts);
        window.Close();
    }

    private static string Text(SelectableTextBlock block) =>
        block.Inlines is { Count: > 0 } inlines
            ? string.Concat(inlines.OfType<Run>().Select(r => r.Text))
            : block.Text ?? "";
}
