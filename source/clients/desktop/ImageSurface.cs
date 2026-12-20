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
    private readonly Image image = new();
    private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ScrollViewer scroll = new();
    private CancellationTokenSource? pending;
    private Bitmap? bitmap;
    private bool attached;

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
            message.Text = null;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (InvalidDataException)
        {
            if (pending == request) message.Text = "Image damaged or too large.";
        }
        finally { if (pending == request) pending = null; }
    }
}
