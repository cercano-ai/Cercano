using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Documents;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public sealed class DefaultFontWindowTests(ITestOutputHelper output)
{
    [AvaloniaTheory]
    [InlineData("cr4k3r_j4x")]
    [InlineData("daylight")]
    public void AppSurfacesInheritThePlatformDefault(string theme)
    {
        const string prose = "Plain assistant prose";
        const string code = "inline code";
        const string emoji = "🙂";
        const string recap = "Previous chat recap";
        var model = new WorkspaceViewModel { Selected = new("fixture", "Font check", "", recap), Draft = "Draft prompt" };
        model.Transcript.Append(new TranscriptRow("a", TranscriptKind.Assistant, $"{prose} with `{code}` {emoji}"));
        var window = new MainWindow { DataContext = model };
        Palette.Apply(window, theme);
        window.Show();
        try
        {
            Settle(window);
            var editor = Assert.IsAssignableFrom<TextBox>(window.FindControl<ChatEditor>("Composer")!.Child);
            var presenter = Assert.Single(editor.GetVisualDescendants().OfType<TextPresenter>());
            var chat = Assert.Single(Visible<SelectableTextBlock>(window), t => t.Inlines?.Any() == true &&
                t.Inlines.OfType<Run>().Any(r => r.Text?.StartsWith(prose) == true));
            var recapText = Assert.Single(Visible<SelectableTextBlock>(window), t => t.Text == recap);
            var chrome = Assert.Single(Visible<TextBlock>(window), t => t.Text == "+ Image");
            Check("main chrome (explicit)", chrome.TextLayout, 13, inherited: false);
            Assert.Contains("Menlo", chrome.FontFamily.ToString());
            Check("chat prose", chat.TextLayout, 16, text: prose);
            Check("inline code", chat.TextLayout, 16, inherited: false, text: code);
            Assert.Contains("Menlo", Assert.Single(chat.Inlines!.OfType<Run>(), r => r.Text == code).FontFamily!.ToString());
            if (OperatingSystem.IsMacOS())
            {
                var fallback = Assert.Single(Glyphs(chat.TextLayout), r => r.Characters.ToString().Contains(emoji));
                Assert.Equal("Apple Color Emoji", fallback.GlyphTypeface.FamilyName);
            }
            Check("composer", presenter.TextLayout, 16);
            Check("recap", recapText.TextLayout, 15);
            Assert.Equal(FontStyle.Italic, recapText.FontStyle);
            Assert.Equal(21, recapText.LineHeight);

            model.OpenSettingsPage!("General");
            Settle(window);
            var settings = Assert.Single(Visible<TextBlock>(window), t => t.Text == "General" &&
                t.FindAncestorOfType<GeneralSettings>() != null);
            Check("settings", settings.TextLayout, 29, weight: FontWeight.Bold);

            var dialog = new TakeoverDialog("fixture");
            _ = dialog.ShowDialog<bool>(window);
            try
            {
                Settle(dialog);
                var paragraph = Assert.Single(Visible<TextBlock>(dialog), t => t.Text == "Conversation: fixture");
                Check("dialog", paragraph.TextLayout, 14);
                var button = Assert.Single(Visible<TextBlock>(dialog), t => t.Text == "Take over here");
                Check("dialog button", button.TextLayout, 14);
            }
            finally { dialog.Close(); }
        }
        finally { window.Close(); }
    }

    private void Check(string surface, TextLayout layout, double size, bool inherited = true,
        FontWeight weight = FontWeight.Normal, string? text = null)
    {
        var runs = Glyphs(layout).Where(run => text == null || run.Characters.ToString().Contains(text)).ToArray();
        output.WriteLine($"{surface}: {string.Join(", ", runs.Select(run => $"{run.GlyphTypeface.FamilyName}/{run.GlyphTypeface.Weight}/{run.FontRenderingEmSize}").Distinct())}");
        Assert.NotEmpty(runs);
        Assert.All(runs, run =>
        {
            Assert.Equal(size, run.FontRenderingEmSize);
            if (OperatingSystem.IsMacOS())
            {
                Assert.Equal("Menlo", run.GlyphTypeface.FamilyName);
                Assert.Equal(weight, run.GlyphTypeface.Weight);
            }
            else if (inherited)
            {
                Assert.NotEqual("Menlo", run.GlyphTypeface.FamilyName);
            }
        });
    }

    private static IEnumerable<GlyphRun> Glyphs(TextLayout layout) => layout.TextLines
        .SelectMany(line => line.TextRuns).OfType<ShapedTextRun>().Select(run => run.GlyphRun);

    private static IEnumerable<T> Visible<T>(Window window) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Where(t => t.IsEffectivelyVisible);

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }
}
