using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public sealed class PreviewZoomTests
{
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ZoomInPaintsALargerImage(bool fromActualSize) => WithSurface(40, 20, async (window, surface, image, _) =>
    {
        surface.Zoom(fromActualSize);
        Layout(window);
        var before = image.Bounds.Width;
        surface.Scale(fromActualSize ? 2 : .5);
        Layout(window);
        Assert.Equal(before * (fromActualSize ? 2 : .5), image.Bounds.Width, 1);
        // The pixels must fill the bounds, not sit at their old size inside a bigger box.
        var corner = image.TranslatePoint(new Point(3, 3), window)!.Value;
        using var frame = window.CaptureRenderedFrame()!;
        using var stream = new MemoryStream();
        frame.Save(stream, PngBitmapEncoderOptions.Default);
        using var pixels = SKBitmap.Decode(stream.ToArray());
        Assert.Equal(SKColors.Red, pixels.GetPixel((int)corner.X, (int)corner.Y));
        await Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task DraggingAZoomedImagePansIt() => WithSurface(1200, 900, async (window, surface, _, scroll) =>
    {
        surface.Zoom(true);
        Layout(window);
        scroll.Offset = new Vector(200, 150);
        Layout(window);
        window.MouseDown(new Point(200, 150), MouseButton.Left);
        window.MouseMove(new Point(150, 120), RawInputModifiers.LeftMouseButton);
        window.MouseUp(new Point(150, 120), MouseButton.Left);
        Layout(window);
        Assert.Equal(new Vector(250, 180), scroll.Offset);
        await Task.CompletedTask;
    });

    private static async Task WithSurface(int width, int height, Func<Window, ImageSurface, Image, ScrollViewer, Task> check)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.Red);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        var surface = new ImageSurface { Block = new("", "image/png", png.ToArray()) };
        var window = new Window { Width = 400, Height = 300, Content = surface, Background = Brushes.White };
        window.Show();
        try
        {
            var image = surface.GetVisualDescendants().OfType<Image>().Single();
            for (var i = 0; image.Source == null && i < 300; i++) await Task.Delay(10);
            Assert.NotNull(image.Source);
            Layout(window);
            await check(window, surface, image, surface.GetVisualDescendants().OfType<ScrollViewer>().Single());
        }
        finally { window.Close(); }
    }

    private static void Layout(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }
}
