using System.Buffers.Binary;
using System.Security.Cryptography;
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
    public void MainChatProseDiffersFromUnchangedAppSurfaces(string theme)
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
            Check("chat prose", chat.TextLayout, 17, text: prose, chatProse: true);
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

    [AvaloniaFact]
    public void MainChatUsesAvenirNextForLiveAndSavedProseButNotCodeOrLabels()
    {
        const string markdown = """
            # Heading sample

            Plain sample

            **Bold sample**

            Weight comparison

            **Weight comparison**

            *Italic sample*

            ***Combined sample***

            > Quote sample

            - List sample

            | Header sample | Other |
            | --- | --- |
            | Cell sample | `Inline cell` |

            ```
            Fenced sample
            ```
            """;
        var model = new WorkspaceViewModel { Selected = new("fixture", "Font check", "", "") };
        model.Transcript.Append(new("u", TranscriptKind.User, "Live prompt `Live code`"));
        model.Transcript.Append(new("s", TranscriptKind.User, "Saved prompt `Saved code`",
            [new SavedBlock("Saved prompt `Saved code`", "text/plain", null)], (_, _) => { }));
        model.Transcript.Append(new("a", TranscriptKind.Assistant, markdown, null, (_, _) => { }));
        var window = new MainWindow { Width = 1200, Height = 1100, DataContext = model };
        window.Show();
        try
        {
            Settle(window);
            var layouts = Visible<SelectableTextBlock>(window).Select(t => t.TextLayout).ToArray();
            foreach (var text in new[] { "Live prompt", "Saved prompt", "Plain sample", "Quote sample", "List sample", "Cell sample" })
                Check(text, Find(text), 17, text: text, chatProse: true);
            foreach (var text in new[] { "Bold sample", "Header sample" })
                Check(text, Find(text), 17, text: text, chatProse: true, weight: FontWeight.Bold);
            Check("Heading", Find("Heading sample"), 20, text: "Heading sample", chatProse: true, weight: FontWeight.Bold);
            Check("Italic", Find("Italic sample"), 17, text: "Italic sample", chatProse: true, style: FontStyle.Italic);
            Check("Combined", Find("Combined sample"), 17, text: "Combined sample", chatProse: true,
                weight: FontWeight.Bold, style: FontStyle.Italic);
            foreach (var text in new[] { "Live code", "Saved code", "Inline cell", "Fenced sample" })
                Check(text, Find(text), text == "Fenced sample" ? 13 : 16, inherited: false, text: text);
            if (OperatingSystem.IsMacOS())
            {
                var widths = layouts.SelectMany(Glyphs).Where(r => r.Characters.ToString() == "Weight comparison")
                    .Select(r => r.Bounds.Width).ToArray();
                Assert.Equal(2, widths.Length);
                Assert.True(widths[1] > widths[0]);
            }
            var label = Visible<TextBlock>(window).First(t => t.Text == "▶ YOU");
            Check("User label", label.TextLayout, 12, inherited: false, text: "YOU");

            TextLayout Find(string text) => Assert.Single(layouts, l => Glyphs(l).Any(r => r.Characters.ToString().Contains(text)));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void MacSize15ProbeResolvesSfProAndAppliesVariableWeight()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var stack = new StackPanel();
        var samples = new[]
        {
            Sample("Menlo"), Sample("SF Pro"), Sample(".SF NS"), Sample(".SF NS", italic: true),
            Sample(".SF NS", bold: true), Sample(".SF NS", italic: true, bold: true)
        };
        foreach (var sample in samples) stack.Children.Add(sample);
        var window = new Window { Content = stack };
        window.Show();
        try
        {
            Settle(window);
            var glyphs = samples.Select(t => Assert.Single(Glyphs(t.TextLayout))).ToArray();
            for (var i = 0; i < glyphs.Length; i++)
            {
                var glyph = glyphs[i];
                output.WriteLine($"{samples[i].FontFamily} {samples[i].FontStyle}/{samples[i].FontWeight}: " + Describe(glyph));
                Assert.Equal(15, glyph.FontRenderingEmSize);
                if (i >= 2) AssertSfPro(glyph, samples[i].FontStyle);
            }
            Assert.Equal("Menlo", glyphs[0].GlyphTypeface.FamilyName);
            Assert.True(glyphs[2].Bounds.Width < glyphs[0].Bounds.Width);
            Assert.True(glyphs[4].Bounds.Width > glyphs[2].Bounds.Width);
            Assert.True(glyphs[5].Bounds.Width > glyphs[3].Bounds.Width);
        }
        finally { window.Close(); }

        static TextBlock Sample(string family, bool italic = false, bool bold = false)
        {
            var text = new TextBlock
            {
                Text = "Regular sample", FontFamily = new FontFamily(family), FontSize = 15,
                FontStyle = italic ? FontStyle.Italic : FontStyle.Normal,
                FontWeight = bold ? FontWeight.Bold : FontWeight.Normal
            };
            if (bold) text.FontVariations = FontVariationSettings.Parse("wght=700");
            return text;
        }
    }

    private static void AssertSfPro(GlyphRun run, FontStyle style)
    {
        Assert.Equal(style, run.GlyphTypeface.Style);
        Assert.True(run.GlyphTypeface.PlatformTypeface.TryGetStream(out var resolved));
        using (resolved)
        using (var installed = File.OpenRead(Path.Combine("/System/Library/Fonts",
            style == FontStyle.Italic ? "SFNSItalic.ttf" : "SFNS.ttf")))
        {
            // CoreText/Skia can reserialize the sfnt header. Compare the actual outlines,
            // variation data and names, rather than the file container or family alias.
            foreach (var tag in new[] { "glyf", "gvar", "name" })
                Assert.Equal(TableHash(installed, tag), TableHash(resolved!, tag));
        }
    }

    private static byte[] TableHash(Stream stream, string tag)
    {
        using var reader = new BinaryReader(stream, System.Text.Encoding.ASCII, leaveOpen: true);
        stream.Position = 4;
        var count = BinaryPrimitives.ReverseEndianness(reader.ReadUInt16());
        stream.Position = 12;
        for (int i = 0; i < count; i++)
        {
            var name = new string(reader.ReadChars(4));
            _ = reader.ReadUInt32(); // checksum
            var offset = BinaryPrimitives.ReverseEndianness(reader.ReadUInt32());
            var length = BinaryPrimitives.ReverseEndianness(reader.ReadInt32());
            if (name != tag) continue;
            stream.Position = offset;
            var data = reader.ReadBytes(length);
            Assert.Equal(length, data.Length);
            return SHA256.HashData(data);
        }
        throw new InvalidDataException($"Font table {tag} is missing.");
    }

    private static string Describe(GlyphRun run) =>
        $"{run.GlyphTypeface.FamilyName}/{run.GlyphTypeface.Style}/{run.GlyphTypeface.Weight}/{run.FontRenderingEmSize}, width {run.Bounds.Width:F3}";

    private void Check(string surface, TextLayout layout, double size, bool inherited = true,
        FontWeight weight = FontWeight.Normal, string? text = null, bool chatProse = false, FontStyle style = FontStyle.Normal)
    {
        var runs = Glyphs(layout).Where(run => text == null || run.Characters.ToString().Contains(text)).ToArray();
        output.WriteLine($"{surface}: {string.Join(", ", runs.Select(Describe).Distinct())}");
        Assert.NotEmpty(runs);
        Assert.All(runs, run =>
        {
            Assert.Equal(size, run.FontRenderingEmSize);
            if (OperatingSystem.IsMacOS())
            {
                if (chatProse)
                {
                    Assert.Equal("Avenir Next", run.GlyphTypeface.FamilyName);
                    Assert.Equal(weight, run.GlyphTypeface.Weight);
                    Assert.Equal(style, run.GlyphTypeface.Style);
                }
                else
                {
                    Assert.Equal("Menlo", run.GlyphTypeface.FamilyName);
                    Assert.Equal(weight, run.GlyphTypeface.Weight);
                }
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
