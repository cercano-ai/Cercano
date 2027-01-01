using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Cercano.Desktop;

/// Whether each recap is unfolded, stored beside the other local desktop preferences
/// (appearance.json, window.json, zoom.json). Both start expanded.
internal sealed record RecapFoldSetting(bool SidebarExpanded = true, bool MainExpanded = true)
{
    public static RecapFoldSetting? Load(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length <= 4096) return JsonSerializer.Deserialize<RecapFoldSetting>(file);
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

/// Design A of docs/features/desktop/recap-comps.html: the small Lime disclosure button in each
/// recap header folds its recap to a slim 36 DIP row and back; the header text stays selectable. The sidebar and main chat recaps fold independently,
/// and the state belongs to the window, so changing or hovering chats never reopens a recap.
public partial class MainWindow
{
    internal const double RecapHeaderHeight = 36;
    private string? recapFoldPath;

    public bool SidebarRecapExpanded { get; private set; } = true;
    public bool MainRecapExpanded { get; private set; } = true;

    // Restores both fold states and remembers later changes. Windows that never call this
    // (tests, render modes) neither read nor write user settings.
    public void LoadRecapFolds(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException(nameof(path));
        recapFoldPath = null; // Restoring is not a change to save.
        var saved = RecapFoldSetting.Load(path) ?? new();
        SetSidebarRecapExpanded(saved.SidebarExpanded);
        SetMainRecapExpanded(saved.MainExpanded);
        recapFoldPath = path;
    }

    private void ToggleSidebarRecap(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        SetSidebarRecapExpanded(!SidebarRecapExpanded);
    }

    private void ToggleMainRecap(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        SetMainRecapExpanded(!MainRecapExpanded);
    }

    public void SetSidebarRecapExpanded(bool expanded)
    {
        SidebarRecapExpanded = expanded;
        SidebarRecapBody.IsVisible = expanded;
        ShowFold(SidebarRecapToggle, SidebarRecapDisclosure, expanded, "sidebar recap");
        FitZoomedChrome(); // Owns the sidebar recap height.
        SaveRecapFolds();
    }

    public void SetMainRecapExpanded(bool expanded)
    {
        MainRecapExpanded = expanded;
        MainRecapText.IsVisible = expanded;
        ShowFold(MainRecapToggle, MainRecapDisclosure, expanded, "chat recap");
        SaveRecapFolds();
    }

    private static void ShowFold(Button toggle, TextBlock disclosure, bool expanded, string what)
    {
        disclosure.Text = expanded ? "▾" : "▸";
        AutomationProperties.SetName(disclosure, expanded ? "Recap expanded" : "Recap collapsed");
        var action = (expanded ? "Collapse " : "Expand ") + what;
        AutomationProperties.SetName(toggle, action);
        ToolTip.SetTip(toggle, action);
    }

    private void SaveRecapFolds()
    {
        if (recapFoldPath != null) new RecapFoldSetting(SidebarRecapExpanded, MainRecapExpanded).Save(recapFoldPath);
    }

    // Expanded recaps give way first when zoom leaves little room; the folded header (plus its divider) stays longer.
    private double SidebarRecapHeight(double available) => SidebarRecapExpanded
        ? (available < 70 ? 0 : available)
        : (available < RecapHeaderHeight + 1 ? 0 : RecapHeaderHeight + 1);
}
