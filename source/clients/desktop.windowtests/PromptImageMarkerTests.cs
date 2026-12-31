using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public class PromptImageMarkerTests
{
    [AvaloniaTheory]
    [InlineData(PhysicalKey.Backspace, RawInputModifiers.None)]
    [InlineData(PhysicalKey.Delete, RawInputModifiers.None)]
    [InlineData(PhysicalKey.Backspace, RawInputModifiers.Alt)]
    [InlineData(PhysicalKey.Backspace, RawInputModifiers.Control)]
    public async Task KeyRemovesOneDroppedImageAndUndoRestoresIt(PhysicalKey key, RawInputModifiers modifiers)
    {
        using var test = new Prompt("ab");
        test.Box.CaretIndex = 1;
        await test.Drop(SKColors.Red);
        await test.Drop(SKColors.Blue);
        Assert.Equal("a[image 1][image 2]b", test.Model.Draft);
        var (first, second) = (test.Model.Thumbnails[0], test.Model.Thumbnails[1]);

        // Between the markers, Backspace takes the first and Delete takes the second.
        test.Box.CaretIndex = 10;
        test.Press(key, modifiers);
        var kept = key == PhysicalKey.Backspace ? second : first;
        Assert.Equal($"a{kept.Marker}b", test.Model.Draft);
        Assert.Equal(test.Model.Draft, test.Box.Text);
        Assert.Same(kept, Assert.Single(test.Model.Thumbnails));
        Assert.Equal(key == PhysicalKey.Backspace ? 1 : 10, test.Box.CaretIndex);
        Assert.Equal("", test.Box.SelectedText);

        test.Box.Undo();
        Assert.Equal("a[image 1][image 2]b", test.Model.Draft);
        Assert.Equal([first, second], test.Model.Thumbnails);
        Assert.Equal(10, test.Box.CaretIndex);
        test.Box.Redo();
        Assert.Equal($"a{kept.Marker}b", test.Model.Draft);
        Assert.Same(kept, Assert.Single(test.Model.Thumbnails));
    }

    [AvaloniaFact]
    public async Task OnlyAttachedMarkersUseTheThemeAccent()
    {
        using var test = new Prompt("[image 9] ");
        test.Box.FontSize = 28;
        test.Box.CaretIndex = 10;
        await test.Drop(SKColors.Red);
        Assert.Equal("[image 9] [image 1]", test.Model.Draft);
        test.Box.CaretIndex = 0;
        foreach (var theme in new[] { "cr4k3r_j4x", "daylight", "synthwave", "meadow" })
        {
            Palette.Apply(test.Window, theme);
            Prompt.Settle(test.Window);
            var accent = ((ISolidColorBrush)test.Window.FindResource("Cyan")!).Color;
            Assert.True(test.Shows(accent, 10, 9), $"{theme}: attached marker is not {accent}");
            Assert.False(test.Shows(accent, 1, 8), $"{theme}: typed lookalike uses the accent");
        }
        // The accent goes away with the attachment, even if the same text is typed back.
        test.Box.CaretIndex = 19;
        test.Press(PhysicalKey.Backspace);
        test.Window.KeyTextInput("[image 1]");
        Prompt.Settle(test.Window);
        Assert.False(test.Shows(((ISolidColorBrush)test.Window.FindResource("Cyan")!).Color, 10, 8));
        // Undoing back to the attached marker restores it.
        while (!test.Model.HasThumbnails && test.Box.CanUndo) test.Box.Undo();
        Assert.Equal("[image 9] [image 1]", test.Model.Draft);
        Prompt.Settle(test.Window);
        Assert.True(test.Shows(((ISolidColorBrush)test.Window.FindResource("Cyan")!).Color, 10, 9));
    }

    [AvaloniaFact]
    public async Task RemovedImageIsNotSentWhenItsMarkerIsTypedBack()
    {
        using var test = new Prompt("");
        using var agent = new Receiver();
        await test.Model.LoadAsync(agent, "test", default);
        test.Box.Focus();
        await test.Drop(SKColors.Red);
        await test.Drop(SKColors.Blue);
        var second = test.Model.Thumbnails[1];
        test.Box.CaretIndex = 0;
        test.Press(PhysicalKey.Delete);
        foreach (var c in "[image 1]") test.Window.KeyTextInput(c.ToString());
        // An unrelated edit must not attach it either.
        test.Window.KeyTextInput("xy");
        test.Press(PhysicalKey.Backspace);
        Assert.Equal("[image 1]x[image 2]", test.Model.Draft);
        Assert.Same(second, Assert.Single(test.Model.Thumbnails));
        await test.Model.Send();
        Assert.Equal("[image 1]x[image 2]", agent.Text);
        var sent = Assert.Single(agent.Images!);
        Assert.Equal(2, sent.Index);
        Assert.Equal(second.Block.Data, sent.Data.ToByteArray());
    }

    [AvaloniaFact]
    public async Task OrdinaryEditingIsUnchanged()
    {
        using var test = new Prompt("[image 7]");
        test.Box.CaretIndex = 9;
        test.Press(PhysicalKey.Backspace);
        Assert.Equal("[image 7", test.Model.Draft);
        test.Box.CaretIndex = 0;
        test.Press(PhysicalKey.Delete);
        Assert.Equal("image 7", test.Model.Draft);

        test.Box.Text = "ab";
        test.Box.CaretIndex = 1;
        await test.Drop(SKColors.Red);
        Assert.Equal("a[image 1]b", test.Model.Draft);
        // Only the edge next to the marker removes it; the other side edits text.
        test.Box.CaretIndex = 1;
        test.Press(PhysicalKey.Backspace);
        Assert.Equal("[image 1]b", test.Model.Draft);
        test.Box.CaretIndex = 9;
        test.Press(PhysicalKey.Delete);
        Assert.Equal("[image 1]", test.Model.Draft);
        Assert.Single(test.Model.Thumbnails);
        // A selection next to a marker deletes just the selection.
        test.Box.Text = "[image 1]cd";
        test.Box.SelectionStart = 9;
        test.Box.SelectionEnd = 10;
        test.Press(PhysicalKey.Backspace);
        Assert.Equal("[image 1]d", test.Model.Draft);
        // One of two references goes; the image stays attached through the other.
        test.Box.Text = "[image 1][image 1]";
        test.Box.CaretIndex = 18;
        test.Press(PhysicalKey.Backspace);
        Assert.Equal("[image 1]", test.Model.Draft);
        Assert.Single(test.Model.Thumbnails);
    }

    [AvaloniaFact]
    public async Task ReadOnlyAndOtherChatDraftsKeepTheirImages()
    {
        using var test = new Prompt("");
        await test.Drop(SKColors.Red);
        var image = Assert.Single(test.Model.Thumbnails);
        test.Box.IsReadOnly = true;
        test.Press(PhysicalKey.Backspace);
        Assert.Equal("[image 1]", test.Model.Draft);
        test.Box.IsReadOnly = false;

        test.Model.Selected = new("other", "Other", "", "");
        test.Box.Focus();
        test.Window.KeyTextInput("[image 1]");
        Assert.Empty(test.Model.Thumbnails);
        test.Press(PhysicalKey.Backspace);
        Assert.Equal("[image 1", test.Model.Draft);
        test.Model.NewChat();
        Assert.Equal("[image 1]", test.Model.Draft);
        Assert.Same(image, Assert.Single(test.Model.Thumbnails));

        // Ctrl+C still clears everything and stays undoable.
        test.Box.Focus();
        test.Press(PhysicalKey.C, RawInputModifiers.Control);
        Assert.Equal("", test.Model.Draft);
        Assert.Empty(test.Model.Thumbnails);
        test.Box.Undo();
        Assert.Same(image, Assert.Single(test.Model.Thumbnails));
    }

    [AvaloniaFact]
    public async Task RemovingTheOnlyImageLeavesAnEmptyPrompt()
    {
        using var test = new Prompt("");
        await test.Drop(SKColors.Red);
        var image = Assert.Single(test.Model.Thumbnails);
        test.Press(PhysicalKey.Backspace);
        Assert.Equal("", test.Model.Draft);
        Assert.Empty(test.Model.Thumbnails);
        test.Box.Undo();
        Assert.Same(image, Assert.Single(test.Model.Thumbnails));
        test.Box.Redo();
        Assert.Equal("", test.Model.Draft);
        Assert.Empty(test.Model.Thumbnails);
        test.Box.Undo();
        test.Box.CaretIndex = 0;
        test.Press(PhysicalKey.Delete);
        test.Window.KeyTextInput("[image 1]");
        Assert.Equal("[image 1]", test.Model.Draft);
        Assert.Empty(test.Model.Thumbnails);
    }

    [AvaloniaTheory]
    [InlineData(PhysicalKey.Backspace)]
    [InlineData(PhysicalKey.Delete)]
    public async Task RedoingTheOnlyImagesRemovalKeepsItRemoved(PhysicalKey key)
    {
        using var test = new Prompt("");
        using var agent = new Receiver();
        await test.Model.LoadAsync(agent, "test", default);
        test.Box.Focus();
        test.Box.FontSize = 28;
        Palette.Apply(test.Window, "cr4k3r_j4x");
        var accent = ((ISolidColorBrush)test.Window.FindResource("Cyan")!).Color;
        await test.Drop(SKColors.Red);
        var image = Assert.Single(test.Model.Thumbnails);
        test.Box.CaretIndex = key == PhysicalKey.Backspace ? 9 : 0;
        test.Press(key);
        for (var i = 0; i < 2; i++)
        {
            test.PressUndo();
            Assert.Same(image, Assert.Single(test.Model.Thumbnails));
            Prompt.Settle(test.Window);
            Assert.True(test.Shows(accent, 0, 9));
            test.PressRedo();
            Assert.Equal("", test.Model.Draft);
            Assert.Empty(test.Model.Thumbnails);
        }
        foreach (var c in "[image 1]") test.Window.KeyTextInput(c.ToString());
        Assert.Equal("[image 1]", test.Model.Draft);
        Assert.Empty(test.Model.Thumbnails);
        Prompt.Settle(test.Window);
        Assert.False(test.Shows(accent, 0, 9));
        await test.Model.Send();
        Assert.Equal("[image 1]", agent.Text);
        Assert.Empty(agent.Images ?? []);
    }

    [AvaloniaFact]
    public async Task CuttingAndPastingAMarkerKeepsItsImage()
    {
        using var test = new Prompt("");
        await test.Drop(SKColors.Red);
        var image = Assert.Single(test.Model.Thumbnails);
        test.Box.SelectAll();
        test.Box.Cut();
        for (var i = 0; i < 300 && test.Model.Draft.Length != 0; i++) await Task.Delay(10);
        Assert.Empty(test.Model.Thumbnails);
        test.Box.Paste();
        for (var i = 0; i < 300 && test.Model.Draft.Length == 0; i++) await Task.Delay(10);
        Assert.Equal("[image 1]", test.Model.Draft);
        Assert.Same(image, Assert.Single(test.Model.Thumbnails));
    }

    [AvaloniaTheory]
    [InlineData("cut")]
    [InlineData("clear")]
    [InlineData("delete")]
    [InlineData("edit")]
    public async Task EmptyingAnotherWayAfterUndoIsNotARedo(string how)
    {
        using var test = new Prompt("");
        await test.Drop(SKColors.Red);
        var image = Assert.Single(test.Model.Thumbnails);
        test.Press(PhysicalKey.Backspace);
        test.PressUndo();
        if (how == "edit")
        {
            test.Window.KeyTextInput("x");
            test.PressUndo();
            Assert.Equal("[image 1]", test.Model.Draft);
        }
        test.Box.SelectAll();
        if (how == "cut") test.Box.Cut();
        else if (how == "clear") test.Press(PhysicalKey.C, RawInputModifiers.Control);
        else test.Press(PhysicalKey.Delete);
        for (var i = 0; i < 300 && test.Model.Draft.Length != 0; i++) await Task.Delay(10);
        Assert.Equal("", test.Model.Draft);
        test.Window.KeyTextInput("[image 1]");
        Assert.Same(image, Assert.Single(test.Model.Thumbnails));
    }

    [AvaloniaFact]
    public async Task ComposingAndSelectedTextKeepTheirOwnStyle()
    {
        using var test = new Prompt("ab");
        test.Box.FontSize = 28;
        Palette.Apply(test.Window, "cr4k3r_j4x");
        test.Box.CaretIndex = 1;
        await test.Drop(SKColors.Red);
        var accent = ((ISolidColorBrush)test.Window.FindResource("Cyan")!).Color;
        var presenter = test.Box.GetVisualDescendants().OfType<TextPresenter>().Single();
        test.Box.CaretIndex = 1;
        presenter.PreeditText = "xyz";
        Prompt.Settle(test.Window);
        Assert.False(test.Shows(accent, 1, 3));
        Assert.True(test.Shows(accent, 4, 9));
        // Keys belong to the input method while composing.
        test.Press(PhysicalKey.Delete);
        Assert.Equal("a[image 1]b", test.Model.Draft);
        presenter.PreeditText = null;

        test.Box.SelectionForegroundBrush = Brushes.Red;
        test.Box.SelectionStart = 0;
        test.Box.SelectionEnd = 6;
        Prompt.Settle(test.Window);
        Assert.False(test.Shows(accent, 1, 4));
        Assert.True(test.Shows(Colors.Red, 1, 4));
        Assert.True(test.Shows(accent, 7, 3));
    }

    [AvaloniaTheory]
    [InlineData("")]
    [InlineData("plain text")]
    [InlineData("1\n2\n3\n4\n5\n6\n7\n8\n9\n10\n11\n12")]
    public void PromptLooksTheSameAsTheStandardTextBox(string text)
    {
        using var test = new Prompt(text);
        foreach (var theme in new[] { "cr4k3r_j4x", "daylight" })
        {
            Palette.Apply(test.Window, theme);
            var ours = test.Box.Template;
            var actual = test.Pixels();
            test.Box.ClearValue(Avalonia.Controls.Primitives.TemplatedControl.TemplateProperty);
            Assert.NotSame(ours, test.Box.Template);
            var expected = test.Pixels();
            test.Box.Template = ours;
            Assert.True(expected.AsSpan().SequenceEqual(actual), $"{theme}: prompt rendering changed");
        }
    }

    private sealed class Prompt : IDisposable
    {
        private readonly List<string> files = [];
        public WorkspaceViewModel Model { get; }
        public MainWindow Window { get; }
        private ChatEditor Editor => Window.FindControl<ChatEditor>("Composer")!;
        public TextBox Box => (TextBox)Editor.Child!;

        public Prompt(string draft)
        {
            Model = new() { Draft = draft };
            Window = new() { DataContext = Model };
            Window.Show();
            Settle(Window);
            Assert.True(Box.Focus());
        }

        public void Press(PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None)
        {
            Window.KeyPressQwerty(key, modifiers);
            Window.KeyReleaseQwerty(key, modifiers);
        }

        public void PressUndo() => PressHotkey(Application.Current!.PlatformSettings!.HotkeyConfiguration.Undo[0]);
        public void PressRedo() => PressHotkey(Application.Current!.PlatformSettings!.HotkeyConfiguration.Redo[0]);
        private void PressHotkey(KeyGesture gesture) =>
            Press(Enum.Parse<PhysicalKey>(gesture.Key.ToString()), (RawInputModifiers)gesture.KeyModifiers);

        public async Task Drop(SKColor color)
        {
            var path = Path.Combine(AppContext.BaseDirectory, $"marker {Guid.NewGuid()}.png");
            files.Add(path);
            using (var pixels = new SKBitmap(8, 6))
            {
                pixels.Erase(color);
                using var png = pixels.Encode(SKEncodedImageFormat.Png, 100);
                File.WriteAllBytes(path, png.ToArray());
            }
            var data = new DataTransfer();
            data.Add(DataTransferItem.CreateFile((await Window.StorageProvider.TryGetFileFromPathAsync(new Uri(path)))!));
            Settle(Window);
            var count = Model.Thumbnails.Count;
            var point = Editor.TranslatePoint(new Point(Editor.Bounds.Width / 2, Editor.Bounds.Height / 2), Window)!.Value;
            foreach (var type in new[] { RawDragEventType.DragEnter, RawDragEventType.DragOver, RawDragEventType.Drop })
                Window.DragDrop(point, type, data, DragDropEffects.Copy, RawInputModifiers.None);
            for (var i = 0; i < 300 && Model.Thumbnails.Count == count; i++) await Task.Delay(10);
            Assert.Equal(count + 1, Model.Thumbnails.Count);
        }

        /// The rendered prompt, without the blinking caret.
        public byte[] Pixels()
        {
            Box.CaretBrush = Brushes.Transparent;
            Settle(Window);
            using var frame = Window.CaptureRenderedFrame()!;
            using var buffer = frame.Lock();
            var scale = buffer.Size.Width / frame.Size.Width;
            var origin = Box.TranslatePoint(default, Window)!.Value;
            var (left, top) = ((int)(origin.X * scale), (int)(origin.Y * scale));
            var (width, height) = ((int)(Box.Bounds.Width * scale), (int)(Box.Bounds.Height * scale));
            var pixels = new byte[width * height * 4];
            for (var y = 0; y < height; y++)
                Marshal.Copy(buffer.Address + (top + y) * buffer.RowBytes + left * 4, pixels, y * width * 4, width * 4);
            return pixels;
        }

        /// Whether the rendered glyphs of a text range contain the color.
        public bool Shows(Color color, int start, int length)
        {
            var presenter = Box.GetVisualDescendants().OfType<TextPresenter>().Single();
            using var frame = Window.CaptureRenderedFrame()!;
            using var buffer = frame.Lock();
            var bgra = buffer.Format == Avalonia.Platform.PixelFormat.Bgra8888;
            var scale = buffer.Size.Width / frame.Size.Width;
            var pixel = new byte[4];
            foreach (var rect in presenter.TextLayout.HitTestTextRange(start, length))
            {
                var origin = presenter.TranslatePoint(rect.Position, Window)!.Value;
                for (var y = (int)(origin.Y * scale); y < (origin.Y + rect.Height) * scale; y++)
                for (var x = (int)(origin.X * scale); x < (origin.X + rect.Width) * scale; x++)
                {
                    Marshal.Copy(buffer.Address + y * buffer.RowBytes + x * 4, pixel, 0, 4);
                    var (r, g, b) = bgra ? (pixel[2], pixel[1], pixel[0]) : (pixel[0], pixel[1], pixel[2]);
                    if (Math.Abs(r - color.R) + Math.Abs(g - color.G) + Math.Abs(b - color.B) < 24) return true;
                }
            }
            return false;
        }

        public static void Settle(Window window)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }

        public void Dispose()
        {
            Window.Close();
            foreach (var file in files) File.Delete(file);
        }
    }

    private sealed class Receiver : IAgentSession, IImageTurnSession
    {
        public string? Text;
        public IReadOnlyList<Agent.InlineImage>? Images;
        public string? PinnedConversation => null;
        public void Dispose() { }
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>([]);
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => throw new NotSupportedException();
        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) => SendAsync(id, text, [], token);
        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, IReadOnlyList<Agent.InlineImage> images,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            (Text, Images) = (text, images);
            await Task.Yield();
            yield return new() { FinalResponse = new() };
        }
    }
}
