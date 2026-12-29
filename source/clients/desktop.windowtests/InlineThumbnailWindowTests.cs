using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;
using Cercano.Desktop.TestFixtures;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Review issue (docs/features/desktop/transcript/README.md): clicking an image in a
// reply must show it in the right preview pane without moving the conversation.
// Fake workspace: an isolated temp directory, named as the chat's explicit
// development workspace, holding two synthetic PNGs at the exact relative paths
// the reply references. No real repository files, agent, or network are used.
public sealed class InlineThumbnailWindowTests
{
    private const string Reply =
        "Here are the two layouts.\n\n" +
        "![Compact activity](docs/features/desktop/transcript/B.png) then " +
        "![Activity panel](docs/features/desktop/transcript/C.png)\n\n" +
        "Pick one.";

    private static readonly SKColor BColor = new(0xD0, 0x20, 0x20);
    private static readonly SKColor CColor = new(0x20, 0x40, 0xD0);
    private const int BWidth = 640, BHeight = 400, CWidth = 480, CHeight = 720;
    private const double ThumbnailBoundWidth = 480, ThumbnailBoundHeight = 300;

    [AvaloniaFact]
    public async Task ReplyScreenshotsShowBoundedThumbnailsThatOpenInPreviewPane()
    {
        using var app = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var workspace = WorkspaceTestFolder.Create("cercano-inline-thumbnails-");
        var b = WritePng(workspace.FullName, "B.png", BWidth, BHeight, BColor);
        var c = WritePng(workspace.FullName, "C.png", CWidth, CHeight, CColor);
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(new Session(workspace.FullName), "fixture", app.Token);
        var window = new MainWindow { Width = 1400, Height = 1000, DataContext = vm };
        try
        {
            window.Show();
            vm.Selected = vm.Chats.Single();
            await vm.HistoryLoaded.WaitAsync(app.Token);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var chat = vm.Selected;
            var transcript = vm.Transcript;
            var rows = transcript.Count;
            Assert.Equal(workspace.FullName, transcript.DevWorkDir);

            // Before any click: two real decoded thumbnails, bounded, in reply order.
            var history = Assert.IsType<TranscriptControl>(window.FindControl<HistoryView>("MainHistory")!.Content);
            var thumbs = await WaitForThumbnailsAsync(window, history, app.Token);
            var texts = history.GetVisualDescendants().OfType<SelectableTextBlock>().Select(Rendered).ToList();
            Assert.True(thumbs.Count == 2,
                $"Expected 2 inline reply thumbnails with bitmaps, found {thumbs.Count}. Rendered text: [{string.Join(" | ", texts)}]");
            Assert.DoesNotContain(texts, t => t?.Contains("](docs/features/desktop/transcript/", StringComparison.Ordinal) == true);
            var ordered = thumbs.OrderBy(i => Origin(window, i).Y).ThenBy(i => Origin(window, i).X).ToList();
            AssertThumbnail(window, ordered[0], BWidth, BHeight, BColor, "B");
            AssertThumbnail(window, ordered[1], CWidth, CHeight, CColor, "C");
            Assert.Null(vm.PreviewImage);
            var offset = history.Offset;

            // Click each: the full image replaces the preview pane, the conversation stays put.
            var surface = window.FindControl<ImageSurface>("PreviewSurface")!;
            var preview = Assert.Single(surface.GetVisualDescendants().OfType<Image>());
            Click(window, ordered[0]);
            await AssertPreviewAsync(window, vm, surface, preview, b, BWidth, BHeight, BColor, app.Token);
            AssertStayed();
            Click(window, ordered[1]);
            await AssertPreviewAsync(window, vm, surface, preview, c, CWidth, CHeight, CColor, app.Token);
            AssertStayed();

            void AssertStayed()
            {
                Assert.Same(chat, vm.Selected);
                Assert.Same(transcript, vm.Transcript);
                Assert.Equal(rows, vm.Transcript.Count);
                Assert.Equal(offset, history.Offset);
                Assert.True(history.IsEffectivelyVisible);
                Assert.All(ordered, t => Assert.True(t.IsEffectivelyVisible));
            }
        }
        finally
        {
            window.Close();
            app.Cancel();
            workspace.Delete(recursive: true);
        }
    }

    private static byte[] WritePng(string root, string name, int width, int height, SKColor color)
    {
        using var pixels = new SKBitmap(width, height);
        pixels.Erase(color);
        using var png = pixels.Encode(SKEncodedImageFormat.Png, 100);
        var bytes = png.ToArray();
        var path = Path.Combine(root, "docs", "features", "desktop", "transcript", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return bytes;
    }

    private static async Task<List<Image>> WaitForThumbnailsAsync(MainWindow window, TranscriptControl history, CancellationToken token)
    {
        List<Image> Find() => history.GetVisualDescendants().OfType<Image>()
            .Where(i => i.Source is Bitmap && i.IsEffectivelyVisible).ToList();
        var elapsed = Stopwatch.StartNew();
        while (Find().Count < 2 && elapsed.Elapsed < TimeSpan.FromSeconds(5))
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(15, token);
        }
        window.UpdateLayout();
        return Find();
    }

    private static void AssertThumbnail(MainWindow window, Image image, int width, int height, SKColor color, string name)
    {
        var bitmap = Assert.IsAssignableFrom<Bitmap>(image.Source);
        var pixels = bitmap.PixelSize;
        // A thumbnail decode: smaller than the source, same aspect ratio.
        Assert.True(pixels.Width < width && pixels.Height < height, $"{name} thumbnail decoded at full size {pixels}.");
        Assert.InRange(pixels.Width * (double)height / (pixels.Height * (double)width), 0.95, 1.05);
        Assert.True(image.Bounds.Width > 8 && image.Bounds.Height > 8, $"{name} thumbnail not arranged: {image.Bounds}.");
        Assert.True(image.Bounds.Width <= ThumbnailBoundWidth && image.Bounds.Height <= ThumbnailBoundHeight,
            $"{name} thumbnail is not bounded: {image.Bounds}.");
        Assert.Equal(color, RenderedPixel(window, image));
    }

    private static async Task AssertPreviewAsync(MainWindow window, WorkspaceViewModel vm, ImageSurface surface, Image preview,
        byte[] data, int width, int height, SKColor color, CancellationToken token)
    {
        Assert.Equal(data, vm.PreviewImage?.Data);
        Assert.Same(vm.PreviewImage, surface.Block);
        var elapsed = Stopwatch.StartNew();
        while ((preview.Source as Bitmap)?.PixelSize.Width != width && elapsed.Elapsed < TimeSpan.FromSeconds(5))
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(15, token);
        }
        window.UpdateLayout();
        var bitmap = Assert.IsAssignableFrom<Bitmap>(preview.Source);
        Assert.Equal(new PixelSize(width, height), bitmap.PixelSize); // full image, not the thumbnail
        Assert.True(window.FindControl<Grid>("PreviewPane")!.IsEffectivelyVisible, "Preview pane hidden.");
        Assert.True(preview.IsEffectivelyVisible && preview.Bounds.Width > 0);
        Assert.Equal($"{width} × {height}", vm.DimensionsText);
        Assert.Equal(color, RenderedPixel(window, preview));
    }

    private static SKColor RenderedPixel(MainWindow window, Control control)
    {
        var point = Center(window, control);
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        using var encoded = new MemoryStream();
        frame.Save(encoded, PngBitmapEncoderOptions.Default);
        encoded.Position = 0;
        using var pixels = SKBitmap.Decode(encoded);
        var scale = window.RenderScaling;
        return pixels.GetPixel((int)(point.X * scale), (int)(point.Y * scale));
    }

    private static void Click(MainWindow window, Control control)
    {
        var point = Center(window, control);
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static Point Origin(MainWindow window, Control control) =>
        control.TranslatePoint(default, window) ?? throw new InvalidOperationException("Detached control.");

    private static Point Center(MainWindow window, Control control)
    {
        Assert.True(control.Bounds.Width > 0 && control.Bounds.Height > 0, $"{control} must be arranged.");
        return control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)
               ?? throw new InvalidOperationException("Detached control.");
    }

    private static string? Rendered(SelectableTextBlock text) =>
        text.Inlines is { Count: > 0 } inlines ? string.Concat(inlines.OfType<Run>().Select(r => r.Text)) : text.Text;

    private sealed class Session(string workspace) : IAgentSession
    {
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("shots", "Screenshots", "", "")]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield return new HistoryPage(false,
            [
                new() { Id = "u1", Role = "user", Content = "Show me the transcript concepts." },
                new() { Id = "a1", Role = "assistant", Content = Reply }
            ], workspace);
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
