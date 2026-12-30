using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Settings body copy is the system sans, like desktop.study; titles, headings, labels, buttons and fields stay Menlo.
public sealed class SettingsTypographyWindowTests(ITestOutputHelper output)
{
    [AvaloniaTheory]
    [InlineData("cr4k3r_j4x")]
    [InlineData("daylight")]
    public void SettingsBodyIsSansAndEverythingElseKeepsItsFont(string theme)
    {
        var model = new WorkspaceViewModel { Selected = new("fixture", "Font check", "", "") };
        model.Transcript.Append(new TranscriptRow("a", TranscriptKind.Assistant, "Chat prose `chat code`"));
        var window = new MainWindow { Width = 1440, Height = 1000, DataContext = model };
        Palette.Apply(window, theme);
        window.Show();
        try
        {
            Settle(window);
            Mono("main chrome", Assert.Single(Visible<TextBlock>(window), t => t.Text == "+ Image"));
            foreach (var name in new[] { "General", "Cloud accounts", "Routing", "Runtime", "Local models", "MCP",
                         "Appearance", "Token metrics", "Context" })
            {
                model.OpenSettingsPage!(name);
                Settle(window);
                var page = Assert.IsAssignableFrom<Control>(window.FindControl<Grid>("PageHost")!.Children
                    .OfType<ScrollViewer>().Single(s => s.IsVisible).Content);
                var texts = page.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).ToArray();
                var title = Assert.Single(texts, t => t.Text == name && AutomationProperties.GetHeadingLevel(t) == 1);
                Mono(name + " title", title);
                var description = ((StackPanel)title.GetVisualParent()!).Children.OfType<TextBlock>().Last();
                Sans(name + " description", description);
                foreach (var heading in texts.Where(t => AutomationProperties.GetHeadingLevel(t) == 2)) Mono(name + " heading", heading);
                Mono(name + " shell title", window.FindControl<TextBlock>("SettingsTitle")!);
                var nav = window.FindControl<Control>("SettingsSidebar")!.GetVisualDescendants().OfType<TextBlock>()
                    .Where(t => t.IsEffectivelyVisible && !string.IsNullOrWhiteSpace(t.Text)).ToArray();
                Assert.NotEmpty(nav);
                foreach (var item in nav) Mono(name + " nav", item);
            }

            // Appearance has rows, technical values, buttons and the preview without an agent.
            model.OpenSettingsPage!("Appearance");
            Settle(window);
            var texts2 = Visible<TextBlock>(window).ToArray();
            foreach (var body in new[] { "Color scheme", "Applies immediately across the desktop.", "Font size", "Assistant reply" })
                Sans(body, Assert.Single(texts2, t => t.Text == body));
            foreach (var mono in new[] { "Theme", "Live preview", "Import theme…", "16 px", "▶  Your message", "✓  Tool activity" })
                Mono(mono, texts2.First(t => t.Text == mono));
            Mono("composer sample", Assert.Single(texts2, t => t.Name == "ComposerSample"));
            var hex = window.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "ThemeColor");
            Assert.Contains("Menlo", hex.FontFamily.ToString());
            Assert.Contains("Menlo", window.GetVisualDescendants().OfType<ComboBox>().Single(c => c.Name == "ThemeRole").FontFamily.ToString());
            // Chat surfaces outside Settings are unaffected by the scoped page font.
            Assert.Contains("Menlo", Assert.Single(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "+ Image").FontFamily.ToString());
        }
        finally { window.Close(); }
    }

    private void Mono(string what, TextBlock text) => Check(what, text, mono: true);
    private void Sans(string what, TextBlock text) => Check(what, text, mono: false);

    private void Check(string what, TextBlock text, bool mono)
    {
        var runs = text.TextLayout.TextLines.SelectMany(l => l.TextRuns).OfType<ShapedTextRun>()
            .Select(r => r.GlyphRun.GlyphTypeface.FamilyName).Distinct().ToArray();
        output.WriteLine($"{what} [{text.Text}]: {string.Join(", ", runs)}");
        Assert.NotEmpty(runs);
        // Glyph fallback (arrows, bullets) can use another face; the primary face is the first run.
        if (mono) Assert.Contains("Menlo", text.FontFamily.ToString());
        if (!OperatingSystem.IsMacOS()) return;
        if (mono) Assert.Equal("Menlo", runs[0]);
        else Assert.DoesNotContain("Menlo", runs);
    }

    private static IEnumerable<T> Visible<T>(Window window) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Where(t => t.IsEffectivelyVisible);

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }
}
