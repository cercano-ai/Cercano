namespace Cercano.Desktop;

public enum SidePane { Projects, Preview }

public readonly record struct PaneSizes(double ProjectsWidth, double PreviewWidth, double EditorMinimum)
{
    public bool ProjectsVisible => ProjectsWidth > 0;
    public bool PreviewVisible => PreviewWidth > 0;
    public double ProjectsSplitterWidth => ProjectsVisible ? PaneLayout.SplitterWidth : 0;
    public double PreviewSplitterWidth => PreviewVisible ? PaneLayout.SplitterWidth : 0;
}

public sealed class PaneLayout
{
    public const double MinimumWindowWidth = 800;
    public const double ProjectsMinimum = 220;
    public const double PreviewMinimum = 298;
    public const double EditorMinimum = 462;
    public const double SplitterWidth = 3;
    private const double DefaultProjectsWidth = 266;
    private const double DefaultPreviewWidth = 424;

    private double _projectsWidth = DefaultProjectsWidth;
    private double _previewWidth = DefaultPreviewWidth;
    private bool? _projectsOverride;
    private bool? _previewOverride;
    private SidePane _lastShown;

    public PaneSizes Measure(double width)
    {
        var (projects, preview) = Visibility(width);
        var projectsMin = projects ? ProjectsMinimum : 0;
        var previewMin = preview ? PreviewMinimum : 0;
        var splitters = (projects ? SplitterWidth : 0) + (preview ? SplitterWidth : 0);
        var contentWidth = width - splitters;
        // A manual show wins over the normal editor minimum, but only after both
        // side panes have been reduced to their minimum widths.
        var editorMin = Math.Clamp(contentWidth - projectsMin - previewMin, 0, EditorMinimum);
        var sideBudget = contentWidth - editorMin;
        var previewWidth = preview ? Math.Clamp(sideBudget - projectsMin, previewMin, _previewWidth) : 0;
        var projectsWidth = projects ? Math.Clamp(sideBudget - previewWidth, projectsMin, _projectsWidth) : 0;
        return new(projectsWidth, previewWidth, editorMin);
    }

    public void Toggle(SidePane pane, double width)
    {
        // Toggling back to the automatic choice hands control back to resizing.
        var before = Visibility(width);
        if (!(pane == SidePane.Projects ? before.Projects : before.Preview)) _lastShown = pane;
        if (pane == SidePane.Projects)
        {
            _projectsOverride = null;
            if (Visibility(width).Projects == before.Projects)
                _projectsOverride = !before.Projects;
        }
        else
        {
            _previewOverride = null;
            if (Visibility(width).Preview == before.Preview)
                _previewOverride = !before.Preview;
        }
    }

    /// Shows a pane on request (e.g. content opened into it); no-op when it is already visible.
    public void Reveal(SidePane pane, double width)
    {
        var current = Visibility(width);
        if (pane == SidePane.Projects ? current.Projects : current.Preview) return;
        _lastShown = pane;
        if (pane == SidePane.Projects) _projectsOverride = true;
        else _previewOverride = true;
    }

    /// Like <see cref="Reveal"/>, but never overrides a pane the user explicitly hid.
    public void RevealUnlessHidden(SidePane pane, double width)
    {
        if ((pane == SidePane.Projects ? _projectsOverride : _previewOverride) == false) return;
        Reveal(pane, width);
    }

    public void RememberWidth(SidePane pane, double width)
    {
        if (pane == SidePane.Projects && width >= ProjectsMinimum)
            _projectsWidth = width;
        else if (pane == SidePane.Preview && width >= PreviewMinimum)
            _previewWidth = width;
    }

    private (bool Projects, bool Preview) Visibility(double width)
    {
        var projects = _projectsOverride != false;
        var preview = _previewOverride != false;
        // Use the default widths for stable breakpoints: dragging a splitter must
        // not change when a pane collapses or reappears.
        var required = EditorMinimum + (projects ? DefaultProjectsWidth + SplitterWidth : 0)
            + (preview ? DefaultPreviewWidth + SplitterWidth : 0);
        if (width < required && projects && _projectsOverride is null)
        {
            projects = false;
            required -= DefaultProjectsWidth + SplitterWidth;
        }
        if (width < required && preview && _previewOverride is null)
            preview = false;
        // A zoomed-in window can be too narrow for both minimum widths; keep the pane shown last.
        if (projects && preview && width < ProjectsMinimum + PreviewMinimum + 2 * SplitterWidth)
            return (_lastShown == SidePane.Projects, _lastShown == SidePane.Preview);
        return (projects, preview);
    }
}
