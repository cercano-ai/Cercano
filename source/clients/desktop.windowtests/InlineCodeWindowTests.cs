using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using Cercano.Desktop;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Regression: single-backtick spans (`git add ...`) render as inline code — code
// font plus the InlineCode color, inside the surrounding prose (no standalone
// block) — in user prompts and assistant prose, live and saved. Unmarked
// commands stay literal body text.
public sealed class InlineCodeWindowTests
{
    private const string Prompt = "Please run `git add src/a.cs` then git commit -m wip\nsecond *line* stays";

    private static Window Show(TranscriptRow row) => Show(row, new TranscriptRows());

    private static Window Show(TranscriptRow row, TranscriptRows collection)
    {
        collection.Append(row);
        var control = new TranscriptControl(collection) { Width = 600, Height = 900 };
        var window = new Window { Width = 640, Height = 940, Content = new ScrollViewer { Content = control } };
        Palette.Apply(window, "cr4k3r_j4x");
        window.Show();
        window.UpdateLayout();
        return window;
    }

    private static SelectableTextBlock ProseWith(Window window, string fragment)
    {
        var blocks = window.GetVisualDescendants().OfType<SelectableTextBlock>()
            .Where(t => Text(t).Contains(fragment)).ToList();
        return Assert.Single(blocks);
    }

    private static string Text(SelectableTextBlock t) =>
        t.Inlines is { Count: > 0 } inlines ? string.Concat(inlines.OfType<Run>().Select(r => r.Text)) : t.Text ?? "";

    private static void AssertInlineCode(Window window, string surroundingText)
    {
        var prose = ProseWith(window, "git add src/a.cs");
        // Same prose block: surrounding text preserved, backticks consumed, no code-block canvas.
        Assert.Equal(surroundingText, Text(prose));
        Assert.NotEqual("Menlo, Consolas, monospace", prose.FontFamily.ToString()); // not a fenced code block
        Assert.False(prose.Parent is StackPanel { Parent: Border { Padding.Top: 8, Padding.Left: 12 } });
        var runs = prose.Inlines!.OfType<Run>().ToList();
        var code = Assert.Single(runs, r => r.Text == "git add src/a.cs");
        Assert.Contains("Menlo", code.FontFamily?.ToString());
        Assert.Equal(window.FindResource("InlineCode"), code.Foreground);

        // The unmarked command stays plain prose.
        var plain = Assert.Single(runs, r => r.Text!.Contains("git commit -m wip"));
        Assert.DoesNotContain("Menlo", plain.FontFamily?.ToString() ?? "");
        Assert.NotEqual(window.FindResource("InlineCode"), plain.Foreground);
    }

    [AvaloniaFact]
    public void UserPromptLiveRendersInlineCode()
    {
        var window = Show(new TranscriptRow("u", TranscriptKind.User, Prompt));
        // User prompts are literal: only code spans are styled; *line* and newlines survive.
        AssertInlineCode(window, "Please run git add src/a.cs then git commit -m wip\nsecond *line* stays");
        window.Close();
    }

    [AvaloniaFact]
    public void UserPromptSavedBlocksRenderInlineCode()
    {
        var row = new TranscriptRow("u", TranscriptKind.User, Prompt,
            [new SavedBlock(Prompt, "text/plain", null)], (_, _) => { });
        var window = Show(row);
        AssertInlineCode(window, "Please run git add src/a.cs then git commit -m wip\nsecond *line* stays");
        window.Close();
    }

    [AvaloniaFact]
    public void AssistantProseLiveAndSavedRendersInlineCode()
    {
        const string reply = "Please run `git add src/a.cs` then git commit -m wip";
        var live = new TranscriptRow("a", TranscriptKind.Assistant, "", streaming: true);
        var rows = new TranscriptRows();
        var window = Show(live, rows);
        rows.AppendDelta("a", reply);
        window.UpdateLayout();
        AssertInlineCode(window, "Please run git add src/a.cs then git commit -m wip");
        window.Close();

        // Saved text-only replies carry no blocks (history keeps only image blocks).
        window = Show(new TranscriptRow("a", TranscriptKind.Assistant, reply, null, (_, _) => { }));
        AssertInlineCode(window, "Please run git add src/a.cs then git commit -m wip");
        window.Close();
    }

    [AvaloniaFact]
    public void UserPromptWithoutBackticksStaysLiteral()
    {
        const string text = "git add . && git commit -m `unclosed";
        var window = Show(new TranscriptRow("u", TranscriptKind.User, text));
        var prose = ProseWith(window, "git add .");
        Assert.Equal(text, Text(prose));
        Assert.All(prose.Inlines?.OfType<Run>() ?? [], r => Assert.DoesNotContain("Menlo", r.FontFamily?.ToString() ?? ""));
        window.Close();
    }
}
