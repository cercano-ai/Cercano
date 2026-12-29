using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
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
    /// False keeps Fit from enlarging an image past its pixel size, so the surface
    /// can be sized to the displayed image. Explicit zoom still scales either way.
    public bool UpscaleToFit { get; init; } = true;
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
    private bool fit = true;
    private (IPointer Pointer, Point Position, Vector Offset)? pan;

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
        fit = !actual;
        scroll.Offset = default;
        scale = 1;
        ApplyScale();
    }

    /// Multiplies the zoom by factor (the study's −/+ stepper), starting from the
    /// displayed size, and keeps the center of the view in place. Fit resets it.
    public void Scale(double factor)
    {
        if (image.Source == null || image.Bounds.Width <= 0) return;
        var current = fit ? image.Bounds.Width / pixels.Width : scale;
        var center = scroll.Offset + new Vector(scroll.Viewport.Width, scroll.Viewport.Height) / 2;
        var (x, y) = (center.X / scroll.Extent.Width, center.Y / scroll.Extent.Height);
        fit = false;
        // Fit can already be outside the stepper's range for very small or large images.
        scale = Math.Clamp(current * factor, Math.Min(.2, current), Math.Max(8, current));
        ApplyScale();
        scroll.UpdateLayout();
        scroll.Offset = new Vector(x * scroll.Extent.Width - scroll.Viewport.Width / 2,
            y * scroll.Extent.Height - scroll.Viewport.Height / 2);
    }

    /// Zoom and scroll position, so a layout change can be undone.
    internal (bool Fit, double Scale, Vector Offset) View => (fit, scale, scroll.Offset);

    internal void RestoreOffset(Vector offset)
    {
        scroll.UpdateLayout();
        scroll.Offset = offset;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.Handled || Thumbnail || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ||
            (scroll.Extent.Width <= scroll.Viewport.Width && scroll.Extent.Height <= scroll.Viewport.Height)) return;
        pan = (e.Pointer, e.GetPosition(this), scroll.Offset);
        e.Pointer.Capture(this);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (pan is { } start && start.Pointer == e.Pointer)
            scroll.Offset = start.Offset - (e.GetPosition(this) - start.Position);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (pan?.Pointer != e.Pointer) return;
        pan = null;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        pan = null;
    }

    private void ApplyScale()
    {
        // Stretch.None paints at the source size whatever the bounds are.
        image.Stretch = !fit && scale == 1 ? Stretch.None : Stretch.Uniform;
        // Arrange ignores StretchDirection, so cap the bounds too: they then match what is painted.
        var capped = fit && !UpscaleToFit && pixels.Width > 0;
        image.StretchDirection = capped ? StretchDirection.DownOnly : StretchDirection.Both;
        (image.MaxWidth, image.MaxHeight) = capped
            ? (pixels.Width, pixels.Height)
            : (double.PositiveInfinity, double.PositiveInfinity);
        scroll.HorizontalScrollBarVisibility = scroll.VerticalScrollBarVisibility =
            fit ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        (image.Width, image.Height) = scale == 1
            ? (double.NaN, double.NaN)
            : (pixels.Width * scale, pixels.Height * scale);
    }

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
            ApplyScale();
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
