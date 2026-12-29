using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;

namespace Cercano.Desktop;

/// <summary>
/// Medium inline image for a local image referenced by an assistant reply. It shows the
/// alt-text label until a bounded thumbnail decodes (and stays on the label if the
/// image is unsafe, missing or damaged). Loading goes through
/// <see cref="WorkspaceViewModel.LoadReplyThumbnailAsync"/>, which reuses the
/// <see cref="ReplyImages"/> workspace validation. The owning template calls
/// <see cref="Release"/> when the reference disappears or the row view is dropped;
/// Markdown rebuilds while streaming only re-parent the control, so no reload.
/// </summary>
internal sealed class ReplyThumbnail : Button
{
    internal const double BoundWidth = 480, BoundHeight = 300;
    private readonly TranscriptRow row;
    private readonly string reference;
    private readonly string alt;
    internal string Alt => alt;
    private readonly InlineImage image = new()
    {
        Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly,
        MaxWidth = BoundWidth, MaxHeight = BoundHeight,
        HorizontalAlignment = HorizontalAlignment.Left
    };
    private CancellationTokenSource? pending;
    private Bitmap? bitmap;
    private ReplyThumbnailSource? source; // validated bytes behind the shown thumbnail
    private string? folder; // folder the current result (or failure) came from
    private bool released;

    public ReplyThumbnail(TranscriptRow row, string reference, string alt)
    {
        this.row = row;
        this.reference = reference;
        this.alt = alt;
        Margin = new(0, 0, 6, 6);
        Classes.Add("quiet");
        Avalonia.Automation.AutomationProperties.SetName(this, "Preview reply image " + alt);
        Avalonia.Automation.AutomationProperties.SetName(image, alt);
        ToolTip.SetTip(this, reference);
        ShowLabel();
        Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not { DataContext: WorkspaceViewModel vm }) return;
            if (ReplyImages.WorkspacePath(vm.ReplyImageFolder, reference) == null &&
                LocalFileLink.PathFromUri(reference) != null && (source == null || folder != vm.ReplyImageFolder) &&
                !vm.HasOpenReplyImage(row, reference) && !await Load(explicitClick: true)) return;
            // One consent click both shows the image inline and opens it, from the same bytes.
            await vm.OpenReplyImage(row, reference, source);
        };
        AttachedToVisualTree += (_, _) => _ = Load();
        // Rebuilds re-parent synchronously; a view dropped by virtualization stays
        // detached, so free its bitmap and reload if it is shown again.
        DetachedFromVisualTree += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (TopLevel.GetTopLevel(this) != null || released) return;
            Cancel();
            folder = null;
        });
    }

    private void ShowLabel() => Content = "🖼  " + alt;

    /// True when this call showed the image inline.
    private async Task<bool> Load(bool explicitClick = false)
    {
        if (released || TopLevel.GetTopLevel(this) is not { DataContext: WorkspaceViewModel vm } top) return false;
        var target = vm.ReplyImageFolder;
        if (target == folder && (!explicitClick || pending != null)) return false;
        Cancel();
        folder = target;
        var outside = ReplyImages.WorkspacePath(target, reference) == null && LocalFileLink.PathFromUri(reference) != null;
        var name = outside ? "Load local image " : "Preview reply image ";
        Avalonia.Automation.AutomationProperties.SetName(this, name + alt);
        if (outside && !explicitClick && !vm.HasOpenReplyImage(row, reference))
        {
            Content = "Load local image: " + alt;
            return false;
        }
        // A row scrolled back or resumed keeps the height it had while its image reloads.
        var sizeKey = (row.Id, target, reference);
        if (vm.ReplyImageSizes.TryGetValue(sizeKey, out var known))
        {
            image.Reserved = known;
            ShowImage();
        }
        // Decode for the display density, so the image is sharp without keeping full-size pixels.
        var scale = Math.Clamp(top.RenderScaling, 1, 2);
        var bound = new PixelSize((int)Math.Ceiling(BoundWidth * scale), (int)Math.Ceiling(BoundHeight * scale));
        using var request = pending = new CancellationTokenSource();
        (Bitmap Bitmap, ReplyThumbnailSource Source)? result = null;
        try { result = await vm.LoadReplyThumbnailAsync(row, reference, bound, request.Token, explicitClick); }
        catch (OperationCanceledException) { }
        finally { if (pending == request) pending = null; }
        // A newer load, a release or a folder change wins over this late result.
        if (request.IsCancellationRequested || released || folder != target)
        {
            result?.Bitmap.Dispose();
            return false;
        }
        if (result is not { } loaded)
        {
            vm.ReplyImageSizes.Remove(sizeKey);
            Resize(() =>
            {
                if (outside) Content = "Image unavailable: " + alt;
                else ShowLabel();
            });
            return false;
        }
        Avalonia.Automation.AutomationProperties.SetName(this, "Preview reply image " + alt);
        source = loaded.Source;
        vm.ReplyImageSizes[sizeKey] = loaded.Bitmap.Size;
        Resize(() =>
        {
            image.Source = bitmap = loaded.Bitmap;
            ShowImage();
        });
        return true;
    }

    private void Resize(Action change)
    {
        if (this.FindAncestorOfType<TranscriptControl>() is { } history) history.ResizeInPlace(this, change);
        else change();
    }

    private void ShowImage()
    {
        if (image.Parent != null) return; // already shown, reserving its size
        var caption = new TextBlock
        {
            Text = alt, FontSize = 12, TextWrapping = TextWrapping.Wrap, MaxWidth = BoundWidth
        };
        caption.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Muted"));
        Content = new StackPanel { Spacing = 3, Children = { image, caption } };
    }

    private void Cancel()
    {
        pending?.Cancel();
        pending = null;
        image.Source = null;
        bitmap?.Dispose();
        bitmap = null;
        source = null;
        image.Reserved = default;
        (image.Parent as Panel)?.Children.Remove(image);
        ShowLabel();
    }

    /// Cancels any decode and disposes the bitmap; the control is not reused.
    internal void Release()
    {
        released = true;
        Cancel();
        folder = null;
    }

    // Measures like the loaded image while its bitmap is still decoding.
    private sealed class InlineImage : Image
    {
        internal Size Reserved { get; set; }

        protected override Size MeasureOverride(Size availableSize) => Source == null && Reserved != default
            ? Stretch.CalculateSize(availableSize, Reserved, StretchDirection)
            : base.MeasureOverride(availableSize);
    }
}
