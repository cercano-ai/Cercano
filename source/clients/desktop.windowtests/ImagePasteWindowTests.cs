using Avalonia.Platform.Storage;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input.Platform;
using Avalonia.VisualTree;
using SkiaSharp;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public class ImagePasteWindowTests
{
    [AvaloniaFact]
    public async Task FileSelectionIsBoundToTheOriginalEditorAndCaret()
    {
        var path = Path.Combine(AppContext.BaseDirectory, $"chosen image {Guid.NewGuid()}.png");
        var vm = new WorkspaceViewModel { Draft = "ab" };
        var window = new MainWindow { DataContext = vm };
        window.Show();
        try
        {
            using var pixels = new SKBitmap(20, 12);
            pixels.Erase(SKColors.Blue);
            using var png = pixels.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(path, png.ToArray());
            using var file = await window.StorageProvider.TryGetFileFromPathAsync(new Uri(path));
            Assert.NotNull(file);
            var editor = window.FindControl<ChatEditor>("Composer")!;
            var pending = new TaskCompletionSource<IReadOnlyList<IStorageItem>>();
            var first = editor.AttachFilesAsync(() => pending.Task);
            vm.Selected = new("other", "Other", "", "");
            pending.SetResult([file]);
            await first;
            Assert.Empty(vm.Thumbnails);
            vm.NewChat();
            ((TextBox)editor.Child!).CaretIndex = 1;
            await editor.AttachFilesAsync(() => Task.FromResult<IReadOnlyList<IStorageItem>>([file]));
            Assert.Equal("a[image 1]b", vm.Draft);
            Assert.Equal(png.ToArray(), Assert.Single(vm.Thumbnails).Block.Data);
        }
        finally { window.Close(); File.Delete(path); }
    }

    [AvaloniaFact]
    public async Task ClipboardBitmapBecomesPngInCurrentDraft()
    {
        var vm = new WorkspaceViewModel();
        var window = new MainWindow { DataContext = vm };
        window.Show();
        try
        {
            using var bitmap = new SKBitmap(24, 10);
            bitmap.Erase(SKColors.Blue);
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            using var source = new Avalonia.Media.Imaging.Bitmap(png.AsStream());
            await window.Clipboard!.SetBitmapAsync(source);
            var box = (TextBox)window.FindControl<ChatEditor>("Composer")!.Child!;
            box.Focus();
            box.Paste();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!vm.HasThumbnails) await Task.Delay(10, timeout.Token);
            var image = Assert.Single(vm.Thumbnails);
            Assert.Equal("image/png", image.Block.MediaType);
            using var decoded = SKBitmap.Decode(image.Block.Data!);
            Assert.Equal(SKColors.Blue, decoded.GetPixel(23, 9));
            vm.Selected = new("other", "Other", "", "");
            Assert.Empty(vm.Thumbnails);
            vm.NewChat();
            Assert.Same(image, Assert.Single(vm.Thumbnails));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task PathPastePreviewsAndSendsOnlyReferencedImages()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var file = Path.Combine(AppContext.BaseDirectory, $"{Guid.NewGuid()}.png");
        using var bitmap = new SKBitmap(10, 8);
        bitmap.Erase(SKColors.Blue);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        var bytes = png.ToArray();
        File.WriteAllBytes(file, bytes);
        var vm = new WorkspaceViewModel();
        using var agent = new Receiver();
        await vm.LoadAsync(agent, "test", timeout.Token);
        var window = new MainWindow { DataContext = vm };
        window.Show();
        try
        {
            var box = (TextBox)window.FindControl<ChatEditor>("Composer")!.Child!;
            box.Focus();
            await window.Clipboard!.SetTextAsync(file + " not-an-image");
            box.Paste();
            while (vm.Draft == "") await Task.Delay(10, timeout.Token);
            Assert.Equal(file + " not-an-image", vm.Draft);
            box.Text = "beforeafter";
            box.CaretIndex = 6;
            await window.Clipboard!.SetTextAsync($"\"{file}\" \"{file}\"");
            box.Paste();
            while (!vm.HasThumbnails) await Task.Delay(10, timeout.Token);
            File.Delete(file);
            Assert.Equal("before[image 1][image 2]after", vm.Draft);
            Assert.Null(agent.Image);
            vm.Draft = "before[image 2]after";
            window.UpdateLayout();
            var thumb = Assert.Single(window.GetVisualDescendants().OfType<ImageSurface>(), s => s.Thumbnail);
            while (!thumb.GetVisualDescendants().OfType<Image>().Any(i => i.Source != null)) await Task.Delay(10, timeout.Token);
            var button = thumb.FindAncestorOfType<Button>()!;
            button.Command!.Execute(button.CommandParameter);
            Assert.Equal(bytes, vm.PreviewImage!.Data);
            await vm.Send();
            Assert.Equal(2, agent.Image!.Index);
            Assert.Equal(bytes, agent.Image.Data.ToByteArray());
            Assert.False(vm.HasThumbnails);
            Assert.Collection(vm.Transcript[0].Blocks!, b => Assert.Equal("before", b.Text),
                b => Assert.Equal(bytes, b.Data), b => Assert.Equal("after", b.Text));
        }
        finally { window.Close(); File.Delete(file); }
    }

    [AvaloniaFact]
    public async Task RelativeImagePathPasteStaysLiteralText()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var file = Path.Combine(AppContext.BaseDirectory, $"{Guid.NewGuid()}.png");
        using var bitmap = new SKBitmap(10, 8);
        bitmap.Erase(SKColors.Blue);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(file, png.ToArray());
        var relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), file);
        Assert.False(Path.IsPathRooted(relative));
        Assert.True(File.Exists(relative));
        var vm = new WorkspaceViewModel();
        var window = new MainWindow { DataContext = vm };
        window.Show();
        try
        {
            var box = (TextBox)window.FindControl<ChatEditor>("Composer")!.Child!;
            box.Focus();
            await window.Clipboard!.SetTextAsync(relative);
            box.Paste();
            while (vm.Draft == "") await Task.Delay(10, timeout.Token);
            await Task.Delay(200, timeout.Token);
            Assert.Equal(relative, vm.Draft);
            Assert.False(vm.HasThumbnails);
            Assert.Empty(vm.Thumbnails);
        }
        finally { window.Close(); File.Delete(file); }
    }

    sealed class Receiver : IAgentSession, IImageTurnSession
    {
        public Agent.InlineImage? Image;
        public string? PinnedConversation => null;
        public void Dispose() { }
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>([]);
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => throw new NotSupportedException();
        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) => throw new NotSupportedException();
        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, IReadOnlyList<Agent.InlineImage> images,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            Assert.Equal("before[image 2]after", text);
            Image = Assert.Single(images);
            await Task.Yield();
            yield return new() { FinalResponse = new() };
        }
    }
}
