using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;

namespace Cercano.Desktop;

internal enum WindowPresence { Active, Away, Unknown }

// Host hooks used just before the updated app opens. Every member runs its own
// UI-thread dispatch; the update flow only awaits them.
internal sealed record UpdateHandoff(Func<Task<WindowPresence>> Presence, Func<Task> Activate,
    Func<Task<string?>> Placement, string Opener = "/usr/bin/open", TimeSpan? Interval = null)
{
    internal const string ReturnStage = "Return to the Cercano window to finish the update…";

    // macOS opens the new app on the active Space. Wait (asynchronously) until the
    // source window is back on the active Space and not minimized so the
    // replacement appears where the user was working. If presence cannot be
    // determined, activate the window once and continue.
    internal async Task WaitForWindowAsync(Func<bool> current, Action<string> report, CancellationToken token)
    {
        var reported = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (!current()) throw new InvalidOperationException();
            switch (await Presence())
            {
                case WindowPresence.Active: return;
                case WindowPresence.Unknown:
                    await Activate();
                    return;
            }
            if (!reported)
            {
                reported = true;
                report(ReturnStage);
            }
            await Task.Delay(Interval ?? TimeSpan.FromMilliseconds(250), token);
        }
    }
}

// Source window placement handed to the replacement for one launch only.
internal sealed record WindowPlacement(PixelPoint? Position, double Width, double Height)
{
    internal const string Key = "CERCANO_UPDATE_WINDOW";
    private const double MaximumSize = 100_000;
    private const int MaximumCoordinate = 1_000_000;

    internal static bool ValidSize(double width, double height) => double.IsFinite(width) && double.IsFinite(height) &&
        width > 0 && height > 0 && width <= MaximumSize && height <= MaximumSize;

    public string? Format()
    {
        if (!ValidSize(Width, Height) || Position is { } p && (Math.Abs(p.X) > MaximumCoordinate || Math.Abs(p.Y) > MaximumCoordinate))
            return null;
        var size = string.Create(CultureInfo.InvariantCulture, $"{Width:R},{Height:R}");
        return Position is { } at ? string.Create(CultureInfo.InvariantCulture, $"{at.X},{at.Y},{size}") : size;
    }

    public static WindowPlacement? Parse(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 128) return null;
        var parts = value.Split(',');
        if (parts.Length is not (2 or 4)) return null;
        const NumberStyles real = NumberStyles.AllowDecimalPoint;
        var offset = parts.Length - 2;
        if (!double.TryParse(parts[offset], real, CultureInfo.InvariantCulture, out var width) ||
            !double.TryParse(parts[offset + 1], real, CultureInfo.InvariantCulture, out var height) || !ValidSize(width, height))
            return null;
        if (parts.Length == 2) return new(null, width, height);
        if (!int.TryParse(parts[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var x) ||
            !int.TryParse(parts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var y) ||
            Math.Abs(x) > MaximumCoordinate || Math.Abs(y) > MaximumCoordinate) return null;
        return new(new PixelPoint(x, y), width, height);
    }
}

// Public AppKit only: -[NSWindow isOnActiveSpace] and -isMiniaturized, through the
// NSWindow from Avalonia's public macOS platform handle. Call on the UI thread.
internal static class MacWindowSpace
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    [DllImport(ObjC)] private static extern IntPtr objc_getClass(string name);
    [DllImport(ObjC)] private static extern IntPtr sel_registerName(string name);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern byte SendByte(IntPtr receiver, IntPtr selector);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern byte SendByte(IntPtr receiver, IntPtr selector, IntPtr argument);

    internal static WindowPresence Presence(Window window)
    {
        if (window.WindowState == WindowState.Minimized) return WindowPresence.Away;
        if (!OperatingSystem.IsMacOS()) return WindowPresence.Unknown;
        try
        {
            if (window.TryGetPlatformHandle() is not IMacOSTopLevelPlatformHandle { NSWindow: var ns } || ns == IntPtr.Zero)
                return WindowPresence.Unknown;
            var type = objc_getClass("NSWindow");
            IntPtr kind = sel_registerName("isKindOfClass:"), responds = sel_registerName("respondsToSelector:"),
                space = sel_registerName("isOnActiveSpace"), minimized = sel_registerName("isMiniaturized");
            if (type == IntPtr.Zero || SendByte(ns, kind, type) == 0 || SendByte(ns, responds, space) == 0 ||
                SendByte(ns, responds, minimized) == 0) return WindowPresence.Unknown;
            return SendByte(ns, minimized) == 0 && SendByte(ns, space) != 0 ? WindowPresence.Active : WindowPresence.Away;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException)
        {
            return WindowPresence.Unknown;
        }
    }
}
