using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;
using Cercano.Desktop.TestFixtures;

namespace Cercano.Desktop.WindowTests;

public sealed class MarkdownLinkWindowTests
{
    private const string Guide = "Desktop internal beta guide";
    private const string GuidePath = "docs/features/desktop/README.md";
    private const string Launch = "Desktop installation and launch";
    private const string LaunchPath = "docs/features/desktop/launch.md";
    private static readonly string Table = $"| Topic | Document |\n| --- | --- |\n| Beta | [{Guide}]({GuidePath}) |";
    private static readonly string Prose = $"Read [{Launch}]({LaunchPath}) for next steps.";

    // Same SVG features as the reported artifact: CSS, text spans and local reuse.
    private const string Svg = """
        <svg xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink"
             width="136" height="124" viewBox="0 0 136 124">
          <defs><style>.title{font:14px Menlo,monospace}.title{fill:#ffb329}</style>
            <g id="panel"><rect width="120" height="80" rx="5" fill="#1a1a1a"/>
              <text class="title" x="5" y="25">Plan <tspan>approval</tspan></text></g></defs>
          <g transform="translate(5 7)"><use xlink:href="#panel"/></g>
        </svg>
        """;
    private const string Alt = "Approval prompt design comparison";

    [AvaloniaFact]
    public Task FileUriLinkOpensSvgOnlyOnClick() => WithFileFixture(async (window, model, uri, token) =>
    {
        var block = Text(window, "Open");
        var point = Glyph(window, block, 1);
        window.MouseMove(point);
        Assert.Empty(model.PreviewTabs);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Assert.Equal("image/png", model.PreviewImage?.MediaType ?? await WaitForPreview(model, token));
    }, uri => $"[Open]({uri})");

    [AvaloniaFact]
    public Task FileUriMarkdownImageLoadsInlineAndOpensPreviewOnFirstClick() => WithFileFixture(async (window, model, _, token) =>
    {
        var button = Assert.Single(window.GetVisualDescendants().OfType<Button>(),
            b => AutomationProperties.GetName(b) == $"Load local image {Alt}");
        var point = button.TranslatePoint(new Rect(button.Bounds.Size).Center, window)!.Value;
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        await WaitForInlineImage(window, button, token);
        Assert.Equal("image/png", await WaitForPreview(model, token));
        Assert.Single(model.PreviewTabs);
    }, uri => $"![{Alt}]({uri})");

    [AvaloniaFact]
    public Task WorkspaceFileUriMarkdownImageLoadsInlineWithoutClick() => WithTranscript(async (window, model, token) =>
    {
        var path = Path.Combine(model.Transcript.DevWorkDir, "cercano-plan-disclosures.svg");
        File.WriteAllText(path, Svg);
        model.Transcript.Append(new TranscriptRow("workspace-image", TranscriptKind.Assistant,
            $"![{Alt}]({new Uri(path).AbsoluteUri})"));
        Settle(window);
        var button = Assert.Single(window.GetVisualDescendants().OfType<Button>(),
            b => AutomationProperties.GetName(b) == $"Preview reply image {Alt}");
        await WaitForInlineImage(window, button, token);
        Assert.Empty(model.PreviewTabs);
    });

    private static async Task WaitForInlineImage(MainWindow window, Button button, CancellationToken token)
    {
        while (!button.GetVisualDescendants().OfType<Image>().Any(i => i.Source != null))
        {
            await Task.Delay(10, token);
            Settle(window);
        }
        var image = Assert.Single(button.GetVisualDescendants().OfType<Image>(), i => i.Source != null);
        Assert.Equal(Alt, AutomationProperties.GetName(image));
    }

    private static async Task<string?> WaitForPreview(WorkspaceViewModel model, CancellationToken token)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(TimeSpan.FromSeconds(2));
        try { while (model.PreviewImage == null) await Task.Delay(10, wait.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        return model.PreviewImage?.MediaType;
    }

    private static Task WithFileFixture(Func<MainWindow, WorkspaceViewModel, string, CancellationToken, Task> test,
        Func<string, string> markdown) => WithTranscript(async (window, model, token) =>
    {
        var artifacts = WorkspaceTestFolder.Create("cercano-file-uri-").FullName;
        try
        {
            var path = Path.Combine(artifacts, "cercano-plan-disclosures.svg");
            File.WriteAllText(path, Svg);
            var uri = new Uri(path).AbsoluteUri;
            model.Transcript.Append(new TranscriptRow("file-uri", TranscriptKind.Assistant, markdown(uri)));
            Settle(window);
            await test(window, model, uri, token);
        }
        finally { Directory.Delete(artifacts, recursive: true); }
    });

    [AvaloniaFact]
    public Task TableLinkOpensDocumentOnRelease() => WithTranscript(async (window, model, token) =>
    {
        var parsed = Assert.IsType<MarkdownTable>(Assert.Single(MarkdownText.Parse(Table)));
        var run = Assert.Single(parsed.Rows[0][1]);
        Assert.Equal(GuidePath, run.Url);
        Assert.True(run.Link);
        var block = Text(window, Guide);
        Assert.Equal(Guide, Assert.IsType<Run>(Assert.Single(block.Inlines!)).Text);
        var point = Glyph(window, block, 4);
        object? pressed = null, released = null;
        window.AddHandler(InputElement.PointerPressedEvent, (_, e) => pressed = e.Source, RoutingStrategies.Tunnel, true);
        window.AddHandler(InputElement.PointerReleasedEvent, (_, e) => released = e.Source, RoutingStrategies.Tunnel, true);

        window.MouseMove(point);
        Assert.Equal(GuidePath, ToolTip.GetTip(block));
        Assert.Equal("Hand", block.Cursor?.ToString());
        window.MouseDown(point, MouseButton.Left);
        Assert.Same(block, pressed);
        Assert.True(block.IsFocused);
        Assert.Empty(model.PreviewTabs);
        window.MouseUp(point, MouseButton.Left);
        Assert.Same(block, released);
        await ExpectPreview(model, "README.md", token);
    });

    [AvaloniaFact]
    public Task OnlyProseLinkGlyphsAreInteractive() => WithTranscript(async (window, model, token) =>
    {
        var block = Text(window, $"Read {Launch} for next steps.");
        var plain = Glyph(window, block, 1);
        var link = Glyph(window, block, "Read ".Length + 5);
        window.MouseMove(link);
        Assert.Equal(LaunchPath, ToolTip.GetTip(block));
        window.MouseMove(plain);
        Assert.Null(ToolTip.GetTip(block));
        Assert.NotEqual("Hand", block.Cursor?.ToString());
        window.MouseDown(plain, MouseButton.Left);
        window.MouseUp(plain, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(model.PreviewTabs);

        window.MouseMove(link);
        window.MouseDown(link, MouseButton.Left);
        window.MouseUp(link, MouseButton.Left);
        await ExpectPreview(model, "launch.md", token);
    });

    [AvaloniaFact]
    public Task DragFromTableLinkSelectsAndCopiesAcrossBlocksWithoutOpening() => WithTranscript(async (window, model, _) =>
    {
        var table = Text(window, Guide);
        var prose = Text(window, $"Read {Launch} for next steps.");
        var start = Glyph(window, table, 1);
        var end = Glyph(window, prose, "Read ".Length + Launch.Length + 4);
        window.MouseMove(start);
        window.MouseDown(start, MouseButton.Left);
        window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        window.MouseUp(end, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(model.PreviewTabs);
        Assert.True(table.IsFocused);
        Assert.EndsWith("internal beta guide", table.SelectedText);
        Assert.StartsWith($"Read {Launch}", prose.SelectedText);
        table.Copy();
        var copied = await window.Clipboard!.TryGetTextAsync();
        Assert.Equal($"{table.SelectedText}\n{prose.SelectedText}", copied);
    });

    [AvaloniaFact]
    public Task DragAwayAndBackToSameLinkNeverOpens() => WithTranscript((window, model, _) =>
    {
        var table = Text(window, Guide);
        var start = Glyph(window, table, 1);
        var end = Glyph(window, table, 13);
        window.MouseMove(start);
        window.MouseDown(start, MouseButton.Left);
        window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        Assert.NotEmpty(table.SelectedText);
        window.MouseMove(start, RawInputModifiers.LeftMouseButton);
        window.MouseUp(start, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(model.PreviewTabs);
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task WrappedProseLinkOpensFromItsSecondLine() => WithTranscript(async (window, model, token) =>
    {
        var block = Text(window, $"Read {Launch} for next steps.");
        block.MaxWidth = 130;
        Settle(window);
        var first = Glyph(window, block, "Read ".Length);
        var wrapped = Glyph(window, block, "Read ".Length + Launch.Length - 2);
        Assert.True(wrapped.Y > first.Y);
        window.MouseMove(wrapped);
        Assert.Equal(LaunchPath, ToolTip.GetTip(block));
        window.MouseDown(wrapped, MouseButton.Left);
        window.MouseUp(wrapped, MouseButton.Left);
        await ExpectPreview(model, "launch.md", token);
    });

    [AvaloniaFact]
    public Task RightClickOffersCopyLinkWithoutOpeningPreview() => WithTranscript(async (window, model, _) =>
    {
        var block = Text(window, Guide);
        var link = Glyph(window, block, 4);
        window.MouseMove(link);
        window.MouseDown(link, MouseButton.Right);
        window.MouseUp(link, MouseButton.Right);
        Settle(window);
        var item = Assert.Single(window.GetVisualDescendants().OfType<MenuItem>(), m => Equals(m.Header, "Copy link"));
        var popup = TopLevel.GetTopLevel(item)!;
        var point = item.TranslatePoint(new Rect(item.Bounds.Size).Center, popup)!.Value;
        popup.MouseMove(point);
        popup.MouseDown(point, MouseButton.Left);
        popup.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(GuidePath, await window.Clipboard!.TryGetTextAsync());
        Assert.Empty(model.PreviewTabs);
    });

    // Regression: a reply link to a missing relative image (no leading slash) must copy its exact
    // target as text and replace a bitmap already on the clipboard, never leaving image data behind.
    private const string Weights = "View the rendered weight and multilingual comparison";
    private const string WeightsPath = "tmp/lunie-review.BGKuZt/weights.png";
    private const string WeightsUriLabel = "Open weights file URI";
    private const string WeightsUri = "file:///private/tmp/lunie-review.BGKuZt/weights.png";

    [AvaloniaFact]
    public Task CopyLinkOnMissingRelativeImageReplacesClipboardBitmapWithExactText() => WithTranscript(async (window, model, token) =>
    {
        Assert.False(File.Exists(Path.Combine(model.Transcript.DevWorkDir, WeightsPath)));
        model.Transcript.Append(new TranscriptRow("weights-relative", TranscriptKind.Assistant, $"[{Weights}]({WeightsPath})"));
        model.Transcript.Append(new TranscriptRow("weights-uri", TranscriptKind.Assistant, $"[{WeightsUriLabel}]({WeightsUri})"));
        Settle(window);

        Assert.Equal(WeightsPath, await CopyLinkOverSeededBitmap(window, Weights));
        Assert.Equal(WeightsUri, await CopyLinkOverSeededBitmap(window, WeightsUriLabel));
        Assert.Empty(model.PreviewTabs);
    });

    private static async Task<string?> CopyLinkOverSeededBitmap(MainWindow window, string label)
    {
        var clipboard = window.Clipboard!;
        using var pixels = new SkiaSharp.SKBitmap(6, 4);
        pixels.Erase(SkiaSharp.SKColors.Red);
        using var png = pixels.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        // The headless clipboard hands back this in-process instance, so it stays alive until the end.
        using var seeded = new Avalonia.Media.Imaging.Bitmap(png.AsStream());
        await clipboard.SetBitmapAsync(seeded);
        var before = await clipboard.TryGetBitmapAsync();
        Assert.NotNull(before);
        Assert.Equal(new PixelSize(6, 4), before.PixelSize);
        Assert.Contains(DataFormat.Bitmap, await clipboard.GetDataFormatsAsync());

        var block = Text(window, label);
        var link = Glyph(window, block, 4);
        window.MouseMove(link);
        window.MouseDown(link, MouseButton.Right);
        window.MouseUp(link, MouseButton.Right);
        Settle(window);
        var item = Assert.Single(window.GetVisualDescendants().OfType<MenuItem>(), m => Equals(m.Header, "Copy link"));
        var popup = TopLevel.GetTopLevel(item)!;
        var point = item.TranslatePoint(new Rect(item.Bounds.Size).Center, popup)!.Value;
        popup.MouseMove(point);
        popup.MouseDown(point, MouseButton.Left);
        popup.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        var formats = await clipboard.GetDataFormatsAsync();
        Assert.DoesNotContain(DataFormat.Bitmap, formats);
        Assert.Equal([DataFormat.Text], formats);
        Assert.Null(await clipboard.TryGetBitmapAsync());
        return await clipboard.TryGetTextAsync();
    }

    [AvaloniaFact]
    public void DocumentRendererDisplaysMarkdownWithoutInteractiveLinksOrImages()
    {
        var document = TranscriptTemplate.RenderDocument($"# Preview\n\n{Table}\n\n{Prose}\n\n![Local image](local.png)\n\n![Remote image](https://example.invalid/image.png)");
        var window = new Window { Width = 700, Height = 400, Content = document };
        Palette.Apply(window, "cr4k3r_j4x");
        window.Show();
        try
        {
            Settle(window);
            Assert.Equal("Preview", Text(window, "Preview").Inlines!.Text);
            Assert.Equal("Local image", Text(window, "Local image").Inlines!.Text);
            Assert.DoesNotContain(document.GetVisualDescendants(), v => v is Image or Button);
            var link = Text(window, Guide);
            window.MouseMove(Glyph(window, link, 4));
            Assert.Null(ToolTip.GetTip(link));
            Assert.NotEqual("Hand", link.Cursor?.ToString());
        }
        finally { window.Close(); }
    }

    private static async Task WithTranscript(Func<MainWindow, WorkspaceViewModel, CancellationToken, Task> test)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var folder = PhysicalPath(Directory.CreateTempSubdirectory("cercano-link-window-").FullName);
        Directory.CreateDirectory(Path.Combine(folder, "docs/features/desktop"));
        File.WriteAllText(Path.Combine(folder, GuidePath), "# Fixture beta guide\n\nBeta guide body.");
        File.WriteAllText(Path.Combine(folder, LaunchPath), "# Fixture installation and launch\n\nLaunch guide body.");
        using var session = new Session();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "fixture", timeout.Token);
        var window = new MainWindow { Width = 1100, Height = 740, DataContext = model };
        window.Show();
        try
        {
            model.Selected = Session.Chat;
            await model.HistoryLoaded.WaitAsync(timeout.Token);
            model.Transcript.DevWorkDir = folder;
            Settle(window);
            await test(window, model, timeout.Token);
        }
        finally
        {
            window.Close();
            Directory.Delete(folder, recursive: true);
        }
    }

    // The document loader rejects symlinked workspace ancestors (e.g. /var on macOS).
    private static string PhysicalPath(string path)
    {
        if (OperatingSystem.IsWindows()) return path;
        var root = Path.GetPathRoot(path)!;
        return path[root.Length..].Split(Path.DirectorySeparatorChar).Aggregate(root, (parent, name) =>
        {
            var directory = new DirectoryInfo(Path.Combine(parent, name));
            return directory.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? directory.FullName;
        });
    }

    private static SelectableTextBlock Text(Window window, string value) =>
        Assert.Single(window.GetVisualDescendants().OfType<SelectableTextBlock>(),
            b => b.Inlines?.Text == value && b.IsEffectivelyVisible);

    private static Point Glyph(Window window, SelectableTextBlock block, int offset)
    {
        var point = block.TranslatePoint(block.TextLayout.HitTestTextPosition(offset).Center, window)!.Value;
        Assert.Same(block, window.InputHitTest(point));
        return point;
    }

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        // Hit tests read the rendered scene. While an earlier batch is unrendered the render pass
        // skips committing, so the first tick renders that batch and the second renders this layout.
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
    }

    private static async Task ExpectPreview(WorkspaceViewModel model, string fileName, CancellationToken token)
    {
        while (model.PreviewTabs.Count == 0)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10, token);
        }
        var preview = Assert.Single(model.PreviewTabs);
        Assert.True(preview.Active);
        Assert.Contains(fileName, preview.Name, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class Session : IAgentSession
    {
        internal static readonly ChatSummary Chat = new("markdown", "Markdown fixture", "", "");

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([Chat]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield return new(false, [new() { Id = "reply", Role = "assistant", Content = $"{Table}\n\n{Prose}" }]);
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
