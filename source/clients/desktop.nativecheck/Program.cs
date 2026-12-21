using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.VisualTree;
using Cercano.Desktop;
using SkiaSharp;
using Bitmap = Avalonia.Media.Imaging.Bitmap;

// No classic application lifetime: use production styles without starting discovery.
var keyboard = args is ["--keyboard"];
var layout = keyboard || args is ["--layout"];
if (!layout && args is not ["--replace-system-clipboard"])
{
    Console.Error.WriteLine("Use --layout, --keyboard or --replace-system-clipboard (discards your current clipboard item).");
    return 2;
}
AppBuilder.Configure<DesktopApp>().UsePlatformDetect().SetupWithoutStarting();
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
var vm = new WorkspaceViewModel();
var window = new MainWindow { DataContext = vm };
var passed = false;
window.Opened += async (_, _) =>
{
    try
    {
        if (layout)
        {
            var composer = window.FindControl<ChatEditor>("Composer")!;
            var draft = (TextBox)composer.Child!;
            vm.Draft = "first line\nsecond line";
            draft.SelectionStart = 2;
            draft.SelectionEnd = 7;
            foreach (var (width, projects, preview) in new[] { (1050, false, true), (820, false, false), (1200, true, true) })
            {
                window.Width = width;
                while (Math.Abs(window.ClientSize.Width - width) > 1)
                    await Task.Delay(25, timeout.Token);
                window.UpdateLayout();
                var left = window.FindControl<Grid>("ProjectsPane")!.IsVisible;
                var right = window.FindControl<Border>("PreviewPane")!.IsVisible;
                Console.WriteLine($"{width}: projects={left}, preview={right}, selection={draft.SelectionStart}:{draft.SelectionEnd}");
                if (left != projects || right != preview || composer.Child != draft || draft.Text != "first line\nsecond line" ||
                    draft.SelectionStart != 2 || draft.SelectionEnd != 7) throw new InvalidOperationException();
            }
            if (keyboard)
            {
                draft.Focus();
                var settings = window.FindControl<Grid>("SettingsRoot")!;
                Console.WriteLine("Ready for Command-comma");
                while (!settings.IsVisible) await Task.Delay(25, timeout.Token);
                Console.WriteLine("Ready for Escape");
                while (settings.IsVisible) await Task.Delay(25, timeout.Token);
                if (composer.Child != draft || draft.Text != "first line\nsecond line") throw new InvalidOperationException();
                Console.WriteLine("Back to chat with draft");
            }
            passed = true;
            return;
        }
        using var pixels = new SKBitmap(384, 160);
        pixels.Erase(SKColors.Blue);
        using var data = pixels.Encode(SKEncodedImageFormat.Png, 100);
        using var source = new Bitmap(data.AsStream());
        var editor = (TextBox)window.FindControl<ChatEditor>("Composer")!.Child!;
        editor.Focus();
        await window.Clipboard!.SetBitmapAsync(source);
        editor.Paste();
        await Check(true, 192, 80);
        var button = Surface(true)!.FindAncestorOfType<Button>()!;
        button.Command!.Execute(button.CommandParameter);
        await Check(false, 384, 160);
        passed = true;
    }
    catch (Exception e) { Console.Error.WriteLine(e.GetType().Name); }
    finally { window.Close(); timeout.Cancel(); }
};
window.Show();
Avalonia.Threading.Dispatcher.UIThread.MainLoop(timeout.Token);
return passed ? 0 : 1;

ImageSurface? Surface(bool thumbnail) => window.GetVisualDescendants().OfType<ImageSurface>()
    .SingleOrDefault(s => s.Thumbnail == thumbnail && s.IsEffectivelyVisible);

async Task Check(bool thumbnail, int width, int height)
{
    while (true)
    {
        await Task.Delay(25, timeout.Token);
        var image = Surface(thumbnail)?.GetVisualDescendants().OfType<Image>().SingleOrDefault();
        if (image?.Source is not Bitmap bitmap || image.Bounds.Width <= 0) continue;
        using var stream = new MemoryStream();
        bitmap.Save(stream, new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
        using var result = SKBitmap.Decode(stream.ToArray());
        var color = result.GetPixel(result.Width / 2, result.Height / 2);
        Console.WriteLine($"Thumbnail={thumbnail}: {result.Width}x{result.Height} blue={color == SKColors.Blue}");
        if (result.Width != width || result.Height != height || color != SKColors.Blue) throw new InvalidDataException();
        return;
    }
}
