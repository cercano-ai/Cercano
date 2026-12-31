using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Cercano.Desktop;

/// Windows owned by the main window (rename, stop, takeover, recovery, setup) draw at the app zoom.
/// Each is its own top level, so it gets one layout transform of its own. The dialog's scale is
/// always set to the main window's, never multiplied, so nested owners cannot stack it.
/// Popups inside a dialog inherit its transform as they do in the main window.
public partial class MainWindow
{
    private sealed class OwnedZoom(Size minimum)
    {
        public readonly ScaleTransform Transform = new(1, 1);
        public readonly Size Minimum = minimum; // At 100%; restored from this so steps never compound.
        public double Scale = 1;
    }

    private static readonly ConditionalWeakTable<Window, OwnedZoom> ownedZoom = new();

    // Show and ShowDialog set Owner after the first layout and before CenterOwner, the same
    // point where the palette copies the owner's theme.
    private static void FollowOwners() => WindowBase.OwnerProperty.Changed.AddClassHandler<Window>((dialog, change) =>
    {
        if (change.NewValue is Window && dialog is not MainWindow) ApplyOwnerZoom(dialog, opening: true);
    });

    private static void FollowOwnerZoom(Window window)
    {
        if (window is not MainWindow) ApplyOwnerZoom(window, opening: false);
        foreach (var owned in window.OwnedWindows) FollowOwnerZoom(owned);
    }

    private static MainWindow? ZoomSource(Window window)
    {
        for (var current = window.Owner as Window; current != null; current = current.Owner as Window)
            if (current is MainWindow main) return main;
        return null;
    }

    private static void ApplyOwnerZoom(Window dialog, bool opening)
    {
        if (ZoomSource(dialog) is not { } main) return;
        if (!ownedZoom.TryGetValue(dialog, out var zoom))
        {
            zoom = new(new(dialog.MinWidth, dialog.MinHeight));
            ownedZoom.Add(dialog, zoom);
            var content = dialog.Content as Control;
            dialog.Content = null;
            dialog.Content = new LayoutTransformControl { LayoutTransform = zoom.Transform, Child = content };
        }
        var scale = main.AppScale;
        if (scale == zoom.Scale)
        {
            // Nothing to resize at 100%, but CenterOwner still centers by client size; recenter by frame.
            if (opening) RecenterWhenOpened(dialog, main, null);
            return;
        }
        var ratio = scale / zoom.Scale;
        zoom.Scale = scale;
        zoom.Transform.ScaleX = zoom.Transform.ScaleY = scale;

        // Fixed sizes grow with the content but stay on screen; content-sized heights follow the layout.
        var area = WorkingArea(dialog, main);
        dialog.MinWidth = Math.Min(zoom.Minimum.Width * scale, area.Width);
        dialog.MinHeight = Math.Min(zoom.Minimum.Height * scale, area.Height);
        var width = double.IsFinite(dialog.Width) ? dialog.Width : dialog.ClientSize.Width;
        dialog.Width = Math.Max(dialog.MinWidth, Math.Min(width * ratio, area.Width));
        if (!dialog.SizeToContent.HasFlag(SizeToContent.Height))
        {
            var height = double.IsFinite(dialog.Height) ? dialog.Height : dialog.ClientSize.Height;
            dialog.Height = Math.Max(dialog.MinHeight, Math.Min(height * ratio, area.Height));
        }
        else if (double.IsFinite(area.Height)) dialog.MaxHeight = area.Height;
        if (!opening) return;

        // Show sized the window before it had an owner and writes that size back to Width and Height
        // after this point. Reapply the zoomed size once it opens, then center on the owner again.
        RecenterWhenOpened(dialog, main, (dialog.Width, dialog.Height));
    }

    private static void RecenterWhenOpened(Window dialog, MainWindow main, (double Width, double Height)? size)
    {
        void Opened(object? sender, EventArgs e)
        {
            dialog.Opened -= Opened;
            if (size is { } zoomed)
            {
                dialog.Width = zoomed.Width;
                if (!dialog.SizeToContent.HasFlag(SizeToContent.Height)) dialog.Height = zoomed.Height;
                dialog.UpdateLayout();
            }
            if (dialog.WindowStartupLocation == WindowStartupLocation.CenterOwner) CenterOn(dialog, main);
        }
        dialog.Opened += Opened;
    }

    private static void CenterOn(Window dialog, Window owner)
    {
        var scaling = dialog.DesktopScaling;
        var frame = dialog.FrameSize is { } outer ? outer - dialog.ClientSize : default;
        var rect = new PixelRect(PixelSize.FromSize(dialog.ClientSize + frame, scaling));
        var centered = new PixelRect(owner.Position, PixelSize.FromSize(owner.FrameSize ?? owner.ClientSize, owner.DesktopScaling))
            .CenterRect(rect);
        try
        {
            if ((dialog.Screens.ScreenFromWindow(owner) ?? dialog.Screens.Primary)?.WorkingArea is { } area)
            {
                if (area.X <= area.Right - rect.Width) centered = centered.WithX(Math.Clamp(centered.X, area.X, area.Right - rect.Width));
                if (area.Y <= area.Bottom - rect.Height) centered = centered.WithY(Math.Clamp(centered.Y, area.Y, area.Bottom - rect.Height));
            }
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or NullReferenceException) { }
        dialog.Position = centered.Position;
    }

    private static Size WorkingArea(Window dialog, Window owner)
    {
        try
        {
            if ((dialog.Screens.ScreenFromWindow(owner) ?? dialog.Screens.Primary) is { Scaling: > 0 } screen &&
                screen.WorkingArea is { Width: > 0, Height: > 0 } area)
                return new(area.Width / screen.Scaling, area.Height / screen.Scaling);
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or NullReferenceException) { }
        return new(double.PositiveInfinity, double.PositiveInfinity);
    }
}
