using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// New project and Organize projects… are compact, unboxed vector icon actions on the right of the
// PROJECTS section heading (the same label row as PINNED and RECENTS), not standalone sidebar links.
// Reuses the ProjectOrganizerWindowTests fixture: synthetic chats, in-memory store, isolated HOME.
public sealed partial class ProjectOrganizerWindowTests
{
    private static ListBoxItem SectionRow(Window window, string label) =>
        Assert.Single(window.FindControl<ListBox>("ChatList")!.GetVisualDescendants().OfType<ListBoxItem>(),
            i => i.DataContext is SidebarEntry { SectionHeader: true } e && e.Label == label);

    private static TextBlock SectionLabel(ListBoxItem row) =>
        Assert.Single(row.GetVisualDescendants().OfType<TextBlock>(),
            t => t.Classes.Contains("label") && t.Text == ((SidebarEntry)row.DataContext!).Label);

    private static Button HeadingAction(Window window, string name) =>
        Assert.Single(SectionRow(window, "PROJECTS").GetVisualDescendants().OfType<Button>(), b => b.Name == name);

    [AvaloniaFact]
    public async Task ProjectsHeadingCarriesRightAlignedUnboxedIconActions()
    {
        await using var f = await Fixture.StartAsync();
        var window = f.Window;
        var list = window.FindControl<ListBox>("ChatList")!;
        var row = SectionRow(window, "PROJECTS");
        var label = SectionLabel(row);

        foreach (var (name, automation, tip) in new[] { ("SidebarNewProject", "New project", "New project"),
                     ("SidebarOrganizeProjects", "Organize projects", "Organize projects…") })
        {
            var b = HeadingAction(window, name);
            Assert.True(b.IsEffectivelyVisible, string.Join(" < ", b.GetVisualAncestors().Prepend(b).OfType<Control>()
                .Where(c => !c.IsVisible).Select(c => $"{c.GetType().Name}#{c.Name}")));
            Assert.True(b.IsEnabled);
            Assert.True(b.Focusable);
            Assert.Equal(automation, AutomationProperties.GetName(b));
            Assert.False(string.IsNullOrEmpty(AutomationProperties.GetHelpText(b)));
            Assert.Equal(tip, ToolTip.GetTip(b));
            Assert.IsType<Avalonia.Controls.Shapes.Path>(b.Content); // a vector icon, no text link
            Assert.True(b.Bounds.Width <= 24 && b.Bounds.Height <= 24, $"{name} {b.Bounds}"); // compact
            Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(b.Background).Color); // unboxed
            // Same row as the label, right of it and right-aligned within the sidebar list.
            var box = b.TranslatePoint(default, list)!.Value;
            var text = label.TranslatePoint(default, list)!.Value;
            Assert.True(box.X > text.X + label.Bounds.Width, $"{name} {box} vs label {text}+{label.Bounds.Width}");
            Assert.True(list.Bounds.Width - (box.X + b.Bounds.Width) < 60, $"{name} {box}+{b.Bounds.Width} in {list.Bounds.Width}");
            Assert.True(box.Y < text.Y + label.Bounds.Height && box.Y + b.Bounds.Height > text.Y, $"{name} {box} h{b.Bounds.Height} vs label {text} h{label.Bounds.Height}");
        }
        var (plus, wand) = (HeadingAction(window, "SidebarNewProject"), HeadingAction(window, "SidebarOrganizeProjects"));
        var wandRight = wand.TranslatePoint(new Point(wand.Bounds.Width, 0), list)!.Value.X;
        Assert.True(plus.TranslatePoint(default, list)!.Value.X < wand.TranslatePoint(default, list)!.Value.X); // folder-plus, then wand
        Assert.InRange(list.Bounds.Width - wandRight, 0, 16); // right-aligned against the sidebar edge

        // PROJECTS is an ordinary section row (same template as PINNED and RECENTS), before the groups.
        Assert.Equal(["PROJECTS"], list.Items.OfType<SidebarEntry>().Where(e => e.SectionHeader).Select(e => e.Label));
        Assert.Equal("PROJECTS", list.Items.OfType<SidebarEntry>().First(e => e.Header).Label);
        // The old standalone links are gone: every New project / Organize projects button is a heading action.
        Assert.All(Buttons(window).Where(b => Name(b) is "New project" or "Organize projects"),
            b => Assert.Contains(b, row.GetVisualDescendants()));
    }

    [AvaloniaFact]
    public async Task PinnedAndRecentsHeadingsShareTheLabelButHaveNoActions()
    {
        await using var f = await Fixture.StartAsync();
        var (window, model) = (f.Window, f.Model);
        model.TogglePin(model.Chats.Single(c => c.Id == "a1"));
        model.OpenChat(model.Chats.Single(c => c.Id == "loose"));
        Settle(window);
        var projects = SectionLabel(SectionRow(window, "PROJECTS"));
        foreach (var section in new[] { "PINNED", "RECENTS" })
        {
            var row = SectionRow(window, section);
            var label = SectionLabel(row);
            Assert.Equal(projects.FontSize, label.FontSize);
            Assert.Equal(projects.FontWeight, label.FontWeight);
            Assert.Equal(projects.Foreground, label.Foreground);
            Assert.Equal(projects.Classes, label.Classes);
            // Only the section fold triangle (SidebarSectionFoldWindowTests); no project actions.
            Assert.DoesNotContain(row.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && b.Name != "SidebarSectionToggle");
        }
    }

    [AvaloniaFact]
    public async Task HeadingActionsRouteToTheirHandlersByPointerAndKeyboard()
    {
        await using var f = await Fixture.StartAsync();
        var window = f.Window;
        var requests = 0;
        window.ProjectOrganizerRequested += () => requests++;

        Click(window, HeadingAction(window, "SidebarNewProject"));
        var dialog = await DialogAsync(window, "New project");
        dialog.Close();
        Settle(window);
        Assert.Equal(0, requests); // folder-plus never opens the organizer

        var newProject = HeadingAction(window, "SidebarNewProject");
        Assert.True(newProject.Focus(NavigationMethod.Tab));
        Press(window, PhysicalKey.Enter);
        (await DialogAsync(window, "New project")).Close();
        Settle(window);

        var organize = HeadingAction(window, "SidebarOrganizeProjects");
        Click(window, organize);
        Assert.Equal(1, requests);
        organize = HeadingAction(window, "SidebarOrganizeProjects");
        Assert.True(organize.Focus(NavigationMethod.Tab));
        Press(window, PhysicalKey.Space);
        Assert.Equal(2, requests);
        Assert.Equal(0, f.Store.Applies); // neither action changes the store by itself
        Assert.DoesNotContain(window.OwnedWindows, w => w.Title == "New project" && w.IsVisible);
    }

    [AvaloniaFact]
    public async Task HeadingActionsAreHiddenWithoutProjectSupportAndFollowAvailability()
    {
        await using (var older = await Fixture.StartAsync(older: true))
        {
            // Folder groups still get the PROJECTS label, but unsupported agents get no project actions.
            var row = SectionRow(older.Window, "PROJECTS");
            Assert.All(row.GetVisualDescendants().OfType<Button>().Where(b => b.Name is "SidebarNewProject" or "SidebarOrganizeProjects"),
                b => Assert.False(b.IsEffectivelyVisible));
            Assert.False(older.Window.FindControl<Control>("ProjectUndoArea")!.IsVisible);
        }

        await using var f = await Fixture.StartAsync();
        var (window, model) = (f.Window, f.Model);
        // Availability follows CanOpenProjectOrganizer / ChangingProjects on the heading row's model.
        var organize = HeadingAction(window, "SidebarOrganizeProjects");
        Assert.Equal(model.CanOpenProjectOrganizer, organize.IsEnabled);
        Assert.Equal(!model.ChangingProjects, HeadingAction(window, "SidebarNewProject").IsEnabled);
        // Search keeps the heading reachable while projects match.
        model.Query = "alpha";
        Settle(window);
        Assert.True(HeadingAction(window, "SidebarNewProject").IsEffectivelyVisible);
    }

    [AvaloniaFact]
    public async Task NotNowMovesFocusToTheHeadingOrganizeAction()
    {
        await using var f = await Fixture.StartAsync();
        var window = f.Window;
        Assert.True(Named(window, "Not now").Focus(NavigationMethod.Tab));
        Press(window, PhysicalKey.Enter);
        var organize = HeadingAction(window, "SidebarOrganizeProjects");
        Assert.True(organize.IsFocused);
        Assert.Same(organize, window.ProjectsHeadingAction("SidebarOrganizeProjects"));
    }

    [AvaloniaTheory]
    [InlineData(100)]
    [InlineData(200)]
    public async Task HeadingActionsStayInsideANarrowZoomedSidebar(int zoom)
    {
        await using var f = await Fixture.StartAsync();
        var window = f.Window;
        window.Width = PaneLayout.MinimumWindowWidth;
        typeof(MainWindow).GetMethod("SetZoom", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [zoom]);
        Settle(window);
        // A narrow or zoomed window hides the Projects pane automatically; show it the way a user does.
        if (!window.FindControl<Grid>("ProjectsPane")!.IsVisible)
            Click(window, window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("ProjectsToggle")!);
        Settle(window);
        Assert.True(window.FindControl<Grid>("ProjectsPane")!.IsEffectivelyVisible);
        var list = window.FindControl<ListBox>("ChatList")!;
        var label = SectionLabel(SectionRow(window, "PROJECTS"));
        var labelRight = label.TranslatePoint(new Point(label.Bounds.Width, 0), list)!.Value.X;
        foreach (var name in new[] { "SidebarNewProject", "SidebarOrganizeProjects" })
        {
            var b = HeadingAction(window, name);
            Assert.True(b.IsEffectivelyVisible, string.Join(" < ", b.GetVisualAncestors().Prepend(b).OfType<Control>()
                .Where(c => !c.IsVisible).Select(c => $"{c.GetType().Name}#{c.Name}")));
            var left = b.TranslatePoint(default, list)!.Value.X;
            Assert.True(left >= labelRight, $"{name} at {left} overlaps the label ending at {labelRight}");
            Assert.True(left + b.Bounds.Width <= list.Bounds.Width + 0.5, $"{name} {left}+{b.Bounds.Width} exceeds {list.Bounds.Width}");
        }
    }
}
