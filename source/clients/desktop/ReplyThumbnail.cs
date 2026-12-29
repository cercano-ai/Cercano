using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Cercano.Desktop;

/// <summary>
/// Inline thumbnail for a local image referenced by an assistant reply. It shows the
/// alt-text label until a bounded thumbnail decodes (and stays on the label if the
/// image is unsafe, missing or damaged). Loading goes through
/// <see cref="WorkspaceViewModel.LoadReplyThumbnailAsync"/>, which reuses the
/// <see cref="ReplyImages"/> workspace validation. The owning template calls
/// <see cref="Release"/> when the reference disappears or the row view is dropped;
/// Markdown rebuilds while streaming only re-parent the control, so no reload.
/// </summary>
internal sealed class ReplyThumbnail : Button
{
    internal const double Bound = 160;
    private readonly TranscriptRow row;
    private readonly string reference;
    private readonly string alt;
    internal string Alt => alt;
    private readonly Image image = new()
    {
        Stretch = Stretch.Uniform, MaxWidth = Bound, MaxHeight = Bound,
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
        Click += (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not { DataContext: WorkspaceViewModel vm }) return;
            if (ReplyImages.WorkspacePath(vm.ReplyImageFolder, reference) == null &&
                LocalFileLink.PathFromUri(reference) != null && (source == null || folder != vm.ReplyImageFolder))
                Load(explicitClick: true);
            else
                _ = vm.OpenReplyImage(row, reference, source);
        };
        AttachedToVisualTree += (_, _) => Load();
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

    private async void Load(bool explicitClick = false)
    {
        if (released || TopLevel.GetTopLevel(this) is not { DataContext: WorkspaceViewModel vm }) return;
        var target = vm.ReplyImageFolder;
        if (target == folder && (!explicitClick || pending != null)) return;
        Cancel();
        folder = target;
        var outside = ReplyImages.WorkspacePath(target, reference) == null && LocalFileLink.PathFromUri(reference) != null;
        var name = outside ? "Load local image " : "Preview reply image ";
        Avalonia.Automation.AutomationProperties.SetName(this, name + alt);
        if (outside && !explicitClick)
        {
            Content = "Load local image: " + alt;
            return;
        }
        using var request = pending = new CancellationTokenSource();
        (Bitmap Bitmap, ReplyThumbnailSource Source)? result = null;
        try { result = await vm.LoadReplyThumbnailAsync(row, reference, request.Token, explicitClick); }
        catch (OperationCanceledException) { }
        finally { if (pending == request) pending = null; }
        // A newer load, a release or a folder change wins over this late result.
        if (request.IsCancellationRequested || released || folder != target)
        {
            result?.Bitmap.Dispose();
            return;
        }
        if (result is not { } loaded)
        {
            if (outside) Content = "Image unavailable: " + alt;
            else ShowLabel();
            return;
        }
        Avalonia.Automation.AutomationProperties.SetName(this, "Preview reply image " + alt);
        image.Source = bitmap = loaded.Bitmap;
        source = loaded.Source;
        var caption = new TextBlock
        {
            Text = alt, FontSize = 12, TextWrapping = TextWrapping.Wrap, MaxWidth = Bound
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
        ShowLabel();
    }

    /// Cancels any decode and disposes the bitmap; the control is not reused.
    internal void Release()
    {
        released = true;
        Cancel();
        folder = null;
    }
}
