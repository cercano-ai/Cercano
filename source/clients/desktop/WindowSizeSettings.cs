using System.Text.Json;
using Avalonia;
using Avalonia.Controls;

namespace Cercano.Desktop;

internal sealed record WindowSize(double Width, double Height)
{
    private const double Maximum = 100_000;

    private bool Valid => double.IsFinite(Width) && double.IsFinite(Height) &&
        Width > 0 && Height > 0 && Width <= Maximum && Height <= Maximum;

    public static WindowSize? Load(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length <= 4096 && JsonSerializer.Deserialize<WindowSize>(file) is { Valid: true } value) return value;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return null;
    }

    public bool Save(string path)
    {
        if (!Valid) return false;
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write)) JsonSerializer.Serialize(file, this);
            File.Move(temp, path, true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return false;
        }
    }
}

public partial class MainWindow
{
    private string? windowSizePath;
    private WindowSize? normalSize;

    // Restores the saved client size before the window is shown and remembers
    // the last Normal-state size for saving on close. Windows that never call
    // this (tests, render modes) neither read nor write user settings.
    public void LoadWindowSize(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException(nameof(path));
        var first = windowSizePath == null;
        windowSizePath = path;
        if (WindowSize.Load(path) is { } saved)
        {
            var (width, height) = FitScreen(saved.Width, saved.Height);
            Width = width;
            Height = height;
        }
        normalSize = new(Width, Height);
        if (!first) return;
        PropertyChanged += (_, e) =>
        {
            // Only Normal-state sizes are remembered so maximized, minimized or
            // full-screen dimensions never replace the restorable size.
            if (e.Property == ClientSizeProperty && WindowState == WindowState.Normal && ClientSize is { Width: > 0, Height: > 0 } size)
                normalSize = new(size.Width, size.Height);
        };
        Closed += (_, _) => { if (windowSizePath != null) normalSize?.Save(windowSizePath); };
    }

    private (double Width, double Height) FitScreen(double width, double height)
    {
        width = Math.Max(width, double.IsFinite(MinWidth) ? MinWidth : 0);
        height = Math.Max(height, double.IsFinite(MinHeight) ? MinHeight : 0);
        try
        {
            if ((Screens.ScreenFromWindow(this) ?? Screens.Primary) is { } screen && screen.Scaling > 0)
            {
                var area = screen.WorkingArea;
                if (area.Width > 0) width = Math.Min(width, Math.Max(area.Width / screen.Scaling, MinWidth));
                if (area.Height > 0) height = Math.Min(height, Math.Max(area.Height / screen.Scaling, MinHeight));
            }
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or NullReferenceException) { }
        return (width, height);
    }
}
