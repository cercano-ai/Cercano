using System.Text.Json;

namespace Cercano.Desktop;

/// The app zoom level, stored beside the other local desktop preferences (appearance.json, window.json).
internal sealed record ZoomSetting(int Percent)
{
    public static ZoomSetting? Load(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length <= 4096) return JsonSerializer.Deserialize<ZoomSetting>(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return null;
    }

    public bool Save(string path)
    {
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
    private string? zoomPath;

    // Restores the saved app zoom and remembers later changes. Windows that never call
    // this (tests, render modes) neither read nor write user settings. Values that the
    // zoom chords cannot produce leave the window at 100%.
    public void LoadAppZoom(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException(nameof(path));
        zoomPath = null; // Restoring is not a change to save.
        if (ZoomSetting.Load(path) is { Percent: var percent } &&
            percent is >= MinimumZoom and <= MaximumZoom && percent % ZoomStep == 0)
            SetZoom(percent);
        zoomPath = path;
    }

    private void ZoomChanged()
    {
        if (zoomPath != null) new ZoomSetting(zoomPercent).Save(zoomPath);
        FollowOwnerZoom(this);
    }
}
