using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Cercano.Desktop;

/// <summary>A top-level sidebar section whose label carries a fold triangle.</summary>
public enum SidebarSection { Pinned, Recents, Projects }

/// Whether each top-level sidebar section is unfolded, stored beside the other local desktop
/// preferences (appearance.json, window.json, zoom.json, recap.json). All start expanded.
internal sealed record SidebarSectionFoldSetting(bool PinnedExpanded = true, bool RecentsExpanded = true, bool ProjectsExpanded = true)
{
    public static SidebarSectionFoldSetting? Load(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length <= 4096) return JsonSerializer.Deserialize<SidebarSectionFoldSetting>(file);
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

// Design A of docs/features/desktop/recap-comps.html applied to PINNED, RECENTS and PROJECTS: only the
// small Lime ▾/▸ button folds a section. A fold hides the section's rows (Show more included) but keeps
// the label and its actions; project folds, paging, Needs input and the selection are left alone.
// Search shows every match without changing the folds, like the Archived fold.
public sealed partial class WorkspaceViewModel
{
    private readonly bool[] sectionExpanded = [true, true, true];
    private string? sectionFoldPath;

    // Restores the folds and remembers later changes. Models that never call this
    // (tests, render modes) neither read nor write user settings.
    public void LoadSidebarSectionFolds(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("A fully qualified path is required.", nameof(path));
        sectionFoldPath = null; // Restoring is not a change to save.
        var saved = SidebarSectionFoldSetting.Load(path) ?? new();
        sectionExpanded[(int)SidebarSection.Pinned] = saved.PinnedExpanded;
        sectionExpanded[(int)SidebarSection.Recents] = saved.RecentsExpanded;
        sectionExpanded[(int)SidebarSection.Projects] = saved.ProjectsExpanded;
        sectionFoldPath = path;
        Changed(nameof(Sidebar));
    }

    public bool SidebarSectionExpanded(SidebarSection section) => sectionExpanded[(int)section];

    private bool SectionFolded(SidebarSection section) => Query.Length == 0 && !sectionExpanded[(int)section];

    internal void ToggleSidebarSection(SidebarSection section)
    {
        if (Query.Length != 0) return;
        sectionExpanded[(int)section] = !sectionExpanded[(int)section];
        if (sectionFoldPath != null && !new SidebarSectionFoldSetting(sectionExpanded[0], sectionExpanded[1], sectionExpanded[2]).Save(sectionFoldPath))
            Status = "Could not save sidebar folds.";
        Changed(nameof(Sidebar));
    }
}

public partial class MainWindow
{
    // The list is rebuilt by a fold, so focus follows the section's new triangle.
    private void ToggleSidebarSection(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SidebarEntry { Section: { } section } entry } button ||
            !ReferenceEquals(DataContext, entry.Model)) return;
        e.Handled = true;
        NavigationMethod? refocus = !button.IsFocused ? null
            : button.Classes.Contains(":focus-visible") ? NavigationMethod.Tab : NavigationMethod.Pointer;
        entry.Model.ToggleSidebarSection(section);
        if (refocus is not { } method || FocusSectionToggle(section, method)) return;
        Dispatcher.UIThread.Post(() => FocusSectionToggle(section, method), DispatcherPriority.Background);
    }

    private bool FocusSectionToggle(SidebarSection section, NavigationMethod method)
    {
        ChatList.UpdateLayout();
        return ChatList.GetVisualDescendants().OfType<Button>().FirstOrDefault(b =>
                   b.Name == "SidebarSectionToggle" && b.IsEffectivelyVisible &&
                   b.DataContext is SidebarEntry { Section: { } s } && s == section) is { } toggle &&
               toggle.Focus(method);
    }
}
