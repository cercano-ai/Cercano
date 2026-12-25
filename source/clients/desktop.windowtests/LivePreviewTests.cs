using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Cercano.Desktop;
using SkiaSharp;
using Xunit;

namespace Cercano.Desktop.WindowTests;

/// <summary>
/// Live preview-pane verification: sends a real image through the running
/// agent, streams the reply, opens the image in the preview pane and asserts
/// the pane renders it. Opt-in: set CERCANO_TEST_LIVE_SELECTION to a pinned
/// selection on a host with a running model. The test acquires a FRESH
/// conversation, so no existing chat is modified.
/// </summary>
public class LivePreviewTests
{
    public static bool LiveEnabled =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CERCANO_TEST_LIVE_SELECTION"));

    [AvaloniaFact(Skip = "Set CERCANO_TEST_LIVE_SELECTION to a live pinned selection.", SkipUnless = nameof(LiveEnabled))]
    public async Task SentImageRendersInThePreviewPane()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var token = timeout.Token;
        var session = await AgentSession.AttachPinnedAsync(
            Environment.GetEnvironmentVariable("CERCANO_TEST_LIVE_SELECTION")!, token);
        AgentSession? fresh = null;
        try
        {
            fresh = await session.AcquireFreshAsync(token);
            var vm = new WorkspaceViewModel();
            await vm.LoadAsync(fresh, fresh.Address, token);
            await vm.HistoryLoaded;
            Assert.Equal(fresh.PinnedConversation, vm.Selected?.Id);

            // A real cyan PNG through the wire: send, persist, stream the reply.
            using var bitmap = new SKBitmap(640, 320);
            bitmap.Erase(new SKColor(0x2E, 0xA8, 0xBC));
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            var image = new Agent.InlineImage { Index = 1, MediaType = "image/png" };
            using (var memory = new MemoryStream())
            {
                await png.AsStream().CopyToAsync(memory, token);
                image.Data = Google.Protobuf.ByteString.CopyFrom(memory.ToArray());
            }
            var markers = vm.RegisterImages([new SavedBlock("", "image/png", image.Data.ToByteArray())]);
            Assert.Equal("[image 1]", markers);
            vm.Draft = "Describe this image in one word. Reply with only that word.\n\n[image 1]";
            Assert.True(vm.CanSend, vm.Status);
            await vm.Send();

            // The user row carries the sent image blocks; open it in the preview.
            var rows = vm.Transcript;
            var imageRow = Enumerable.Range(0, rows.Count).Select(i => rows[i])
                .Single(r => r.Kind == TranscriptKind.User && r.Blocks is { Count: > 1 });
            imageRow.OpenImage(1);

            var window = new MainWindow { Width = 1440, Height = 860, DataContext = vm };
            try
            {
                window.Show();
                window.UpdateLayout();

                var tab = Assert.Single(vm.PreviewTabs);
                Assert.True(tab.Active);
                Assert.NotNull(vm.PreviewImage);
                var surface = window.GetVisualDescendants().OfType<ImageSurface>()
                    .Single(s => !s.Thumbnail);
                Assert.IsType<Avalonia.Media.Imaging.Bitmap>(await Decoded(surface, token));
                Assert.Equal("640 × 320", vm.DimensionsText);

                window.UpdateLayout();
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                var output = Path.Combine(AppContext.BaseDirectory, "bin", "live-preview.png");
                Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                frame.Save(output, PngBitmapEncoderOptions.Default);
            }
            finally { window.Close(); }
        }
        finally
        {
            if (fresh != null)
            {
                using var close = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await fresh.ReleaseAsync(close.Token); } finally { fresh.Dispose(); }
            }
            session.Dispose();
        }
    }

    private static async Task<Avalonia.Media.IImage?> Decoded(ImageSurface surface, CancellationToken token)
    {
        for (var i = 0; i < 300; i++)
        {
            var image = surface.GetVisualDescendants().OfType<Avalonia.Controls.Image>().Single().Source;
            if (image != null) return image;
            await Task.Delay(20, token);
        }
        return null;
    }
}
