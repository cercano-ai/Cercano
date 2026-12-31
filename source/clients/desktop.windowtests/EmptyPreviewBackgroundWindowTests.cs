using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using SkiaSharp;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// The empty preview pane paints the theme's charcoal workspace background (Deep), not a near-black well.
public sealed class EmptyPreviewBackgroundWindowTests
{
    [AvaloniaFact]
    public void EmptyPreviewPaneUsesTheWorkspaceBackgroundOnEveryTheme()
    {
        var model = new WorkspaceViewModel();
        var window = new MainWindow { DataContext = model, Width = 1440, Height = 860 };
        window.Show();
        try
        {
            foreach (var theme in new[] { Palette.Names[0], "daylight", "synthwave", Palette.Names[0] })
            {
                Palette.Apply(window, theme);
                Layout(window);
                var pane = window.FindControl<Grid>("PreviewPane")!;
                Assert.True(pane.IsEffectivelyVisible);
                Assert.Empty(model.PreviewTabs);
                var expected = ((ISolidColorBrush)window.Resources["Deep"]!).Color;
                var actual = PaneBodyPixel(window, pane);
                Assert.True(actual == new SKColor(expected.R, expected.G, expected.B),
                    $"{theme}: empty preview {actual} expected {expected}");
            }
        }
        finally { window.Close(); }
    }

    internal static void Layout(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    // A pixel in the middle of the pane body, below the tab strip.
    internal static SKColor PaneBodyPixel(Window window, Control pane)
    {
        using var frame = window.CaptureRenderedFrame()!;
        using var stream = new MemoryStream();
        frame.Save(stream, PngBitmapEncoderOptions.Default);
        using var bitmap = SKBitmap.Decode(stream.ToArray());
        var origin = pane.TranslatePoint(new Point(pane.Bounds.Width / 2, pane.Bounds.Height / 2), window)!.Value;
        return bitmap.GetPixel((int)origin.X, (int)origin.Y);
    }
}
