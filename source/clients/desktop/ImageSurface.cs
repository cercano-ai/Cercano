using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Cercano.Desktop;

/// Owns a decode only while visible. A late result must not replace a newer selection.
public sealed class ImageSurface : Grid
{
    public static readonly StyledProperty<SavedBlock?> BlockProperty =
        AvaloniaProperty.Register<ImageSurface, SavedBlock?>(nameof(Block));
    public SavedBlock? Block { get => GetValue(BlockProperty); set => SetValue(BlockProperty, value); }
    public bool Thumbnail { get; init; }
    /// Reports the decoded pixel size ("640 × 320") for the preview toolbar.
    public Action<string>? Decoded { get; set; }
    private readonly Image image = new();
    private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ScrollViewer scroll = new();
    private CancellationTokenSource? pending;
    private Bitmap? bitmap;
    private bool attached;
    private double scale = 1;
    private (double Width, double Height) pixels;

    public ImageSurface()
    {
        scroll.Content = image;
        Children.Add(scroll);
        Children.Add(message);
        AttachedToVisualTree += (_, _) => { attached = true; Refresh(); };
        DetachedFromVisualTree += (_, _) => { attached = false; Refresh(); };
    }

    public void Zoom(bool actual)
    {
        image.Stretch = actual ? Stretch.None : Stretch.Uniform;
        scroll.HorizontalScrollBarVisibility = scroll.VerticalScrollBarVisibility =
            actual ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        scroll.Offset = default;
        image.Width = image.Height = double.NaN;
        scale = 1;
        ApplyScale();
    }

    /// Multiplies the zoom by factor (the study's −/+ stepper); Fit resets it.
    /// Sizing the Image explicitly keeps the scroll viewport in sync.
    public void Scale(double factor)
    {
        if (image.Stretch != Stretch.None) return;
        scale = Math.Clamp(scale * factor, .2, 8);
        ApplyScale();
    }

    private void ApplyScale() =>
        (image.Width, image.Height) = scale == 1
            ? (double.NaN, double.NaN)
            : (pixels.Width * scale, pixels.Height * scale);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BlockProperty || change.Property == IsVisibleProperty) Refresh();
    }

    private async void Refresh()
    {
        pending?.Cancel();
        pending = null;
        image.Source = null;
        bitmap?.Dispose();
        bitmap = null;
        if (!attached || !IsVisible) return;
        Zoom(false);
        if (Block is not { Data: { } bytes } block)
        {
            Decoded?.Invoke("");
            message.Text = "Select an image to preview it.";
            return;
        }
        message.Text = "Loading image…";
        using var request = pending = new CancellationTokenSource();
        try
        {
            var result = await ImageDecoder.DecodeAsync(bytes, block.MediaType, Thumbnail, request.Token);
            if (pending != request) { result.Dispose(); return; }
            image.Source = bitmap = result;
            pixels = (result.PixelSize.Width, result.PixelSize.Height);
            message.Text = null;
            Decoded?.Invoke($"{result.PixelSize.Width} × {result.PixelSize.Height}");
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (InvalidDataException)
        {
            if (pending == request) message.Text = "Image damaged or too large.";
        }
        finally { if (pending == request) pending = null; }
    }
}
