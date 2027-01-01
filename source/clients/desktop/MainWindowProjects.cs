using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Cercano.Desktop;

// Phase 3 item 2: named project controls in the sidebar. Project headers and chat rows carry a
// context menu (right-click, Shift+F10 or the Menu key) rebuilt from live state each time it
// opens; chats can also be dragged onto a group header. There is no row overflow button.
// Every change is one adapter action, so the shared Undo (item 4) labels it via ProjectUndoLabel.
public partial class MainWindow
{
    private const double ProjectDragThreshold = 6;
    private const string DropTargetClass = "project-drop-target";
    private (IPointer Pointer, Point Start, ChatSummary Chat, string Title)? projectDragPress;
    private ChatSummary? projectDrag;
    private Button? projectDropTarget;
    private SidebarEntry? menuEntry; // the row whose pointer menu is opening

    private void InitializeProjectOrganizer()
    {
        InitializeOrganizerInvitation();
        InitializeProjectDragPreview();
        SidebarLists.AddHandler(PointerPressedEvent, ProjectDragPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        SidebarLists.AddHandler(PointerMovedEvent, ProjectDragMoved, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        SidebarLists.AddHandler(PointerReleasedEvent, ProjectDragReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        SidebarLists.AddHandler(PointerCaptureLostEvent, (_, _) => EndProjectDrag(), RoutingStrategies.Direct | RoutingStrategies.Bubble, handledEventsToo: true);
        SidebarLists.AddHandler(ContextRequestedEvent, (_, e) => menuEntry = RowButton(e.Source)?.DataContext as SidebarEntry,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        SidebarLists.AddHandler(KeyDownEvent, SidebarMenuKey, RoutingStrategies.Tunnel);
    }

    private static Button? RowButton(object? source) =>
        (source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is { ContextMenu: not null } button ? button : null;

    // Shift+F10 and the Menu key open the focused row's menu on every platform.
    private void SidebarMenuKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && projectDrag != null)
        {
            EndProjectDrag();
            e.Handled = true;
            return;
        }
        var menuKey = e.Key == Key.Apps || (e.Key == Key.F10 && e.KeyModifiers == KeyModifiers.Shift);
        if (!menuKey || RowButton(e.Source) is not { } button) return;
        e.Handled = true;
        // ContextMenu.Open skips Opening, so fill it here and open only when there is something to show.
        if (FillSidebarMenu(button.ContextMenu!, button.DataContext as SidebarEntry)) button.ContextMenu!.Open(button);
    }

    // ---- menus ----

    // Rebuilt on every open: containers are recycled and projects change elsewhere.
    private void SidebarMenuOpening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (sender is not ContextMenu menu || !FillSidebarMenu(menu, menuEntry)) e.Cancel = true;
    }

    private bool FillSidebarMenu(ContextMenu menu, SidebarEntry? entry)
    {
        menu.Items.Clear();
        if (entry == null || DataContext is not WorkspaceViewModel { CanOrganizeProjects: true, ChangingChat: false } model) return false;
        if (entry.Chat is { } chat) BuildChatMenu(menu, chat, model);
        else if (entry is { ProjectHeader: true, NamedGroup: true, ProjectId: { } id } && model.FindProject(id) is { } project) BuildProjectMenu(menu, project, model);
        else if (entry.UnfiledGroup) BuildUnfiledMenu(menu, model); // Phase 5: Organize projects
        return menu.Items.Count > 0; // Folders, Archived and section labels have no menu.
    }

    private void BuildChatMenu(ContextMenu menu, ChatSummary chat, WorkspaceViewModel model)
    {
        var move = new MenuItem { Header = "Move to project" };
        foreach (var target in model.ProjectTargets(chat))
        {
            var item = new MenuItem { Header = target.Name, IsEnabled = !target.Current };
            AutomationName(item, target.Current ? $"{target.Name} (current)" : $"Move to {target.Name}");
            item.Click += async (_, _) => await model.MoveChatToProjectAsync(chat, target.ProjectId);
            move.Items.Add(item);
        }
        menu.Items.Add(move);
    }

    // Hook for Phase 3 item 3: "New chat in project" belongs here and should call
    // WorkspaceViewModel.CreateProjectChatAsync(project.Id, workDir ?? project.DefaultDir).
    private void BuildProjectMenu(ContextMenu menu, ProjectInfo project, WorkspaceViewModel model)
    {
        menu.Items.Add(NewProjectChatMenuItem(project, model));
        menu.Items.Add(MenuAction("Rename project…", () => RenameProjectAsync(project, model)));
        menu.Items.Add(MenuAction("Default directory…", () => ProjectDirectoryAsync(project, model)));
        menu.Items.Add(MenuAction("Delete project…", () => DeleteProjectAsync(project, model)));
    }

    private static MenuItem MenuAction(string header, Func<Task> run)
    {
        var item = new MenuItem { Header = header };
        item.Click += async (_, _) => await run();
        return item;
    }

    private static T AutomationName<T>(T control, string name) where T : Control
    {
        Avalonia.Automation.AutomationProperties.SetName(control, name);
        return control;
    }

    // ---- dialogs ----

    private async void NewProject(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not WorkspaceViewModel model || !model.CanOrganizeProjects) return;
        var name = AutomationName(new TextBox { PlaceholderText = "Project name" }, "Project name");
        var dir = AutomationName(new TextBox { PlaceholderText = "Default directory (optional)" }, "Default directory (optional)");
        await ProjectDialogAsync(model, "New project", "Create", ActionKind.Primary,
            [Caption("Name"), name, Caption("Default directory for new chats (optional, full path)"), dir],
            name,
            () => !string.IsNullOrWhiteSpace(name.Text) && WorkspaceViewModel.ValidProjectDirectory(dir.Text),
            () => model.CreateProjectAsync(name.Text!, dir.Text));
    }

    private Task RenameProjectAsync(ProjectInfo project, WorkspaceViewModel model)
    {
        var name = AutomationName(new TextBox { Text = project.Name, PlaceholderText = "Project name" }, "Project name");
        return ProjectDialogAsync(model, "Rename project", "Rename", ActionKind.Primary, [name], name,
            () => !string.IsNullOrWhiteSpace(name.Text) && name.Text.Trim() != project.Name,
            () => model.RenameProjectAsync(project.Id, name.Text!));
    }

    private Task ProjectDirectoryAsync(ProjectInfo project, WorkspaceViewModel model)
    {
        var dir = AutomationName(new TextBox { Text = project.DefaultDir, PlaceholderText = "No default directory" }, "Default directory");
        return ProjectDialogAsync(model, "Default directory", "Save", ActionKind.Primary,
            [Caption($"New chats in “{project.Name}” start here unless you choose another folder. Existing chats keep their folders. Leave blank to clear."), dir],
            dir,
            () => WorkspaceViewModel.ValidProjectDirectory(dir.Text) && (dir.Text ?? "").Trim() != project.DefaultDir,
            () => model.SetProjectDirectoryAsync(project.Id, dir.Text));
    }

    private Task DeleteProjectAsync(ProjectInfo project, WorkspaceViewModel model) =>
        ProjectDialogAsync(model, "Delete project", "Delete project", ActionKind.Danger,
            [Caption(WorkspaceViewModel.DeleteProjectExplanation(project))], null, () => true,
            () => model.DeleteProjectAsync(project.Id));

    private static TextBlock Caption(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    // One modal shape for every project action. A failure keeps the dialog open with the
    // adapter's status; an unconfirmed change can be retried with the same action identity.
    private async Task ProjectDialogAsync(WorkspaceViewModel model, string title, string confirmText, ActionKind kind,
        Control[] body, TextBox? focus, Func<bool> valid, Func<Task<ProjectOutcome>> apply)
    {
        var danger = kind == ActionKind.Danger;
        // Destructive confirmation is never the Enter default and starts on Cancel.
        var confirm = new Button { Content = confirmText, IsDefault = !danger }.As(kind);
        var cancel = new Button { Content = "Cancel", IsCancel = true }.As(ActionKind.Secondary);
        var feedback = new TextBlock { IsVisible = false, TextWrapping = TextWrapping.Wrap };
        var busy = false;
        var panel = new StackPanel { Margin = new Thickness(18), Spacing = 10 };
        foreach (var c in body) panel.Children.Add(c);
        panel.Children.Add(feedback);
        panel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 4, 0, 0), Children = { cancel, confirm }
        });
        var dialog = new Window
        {
            Title = title, Width = 420, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = panel
        };
        void Refresh() => confirm.IsEnabled = !busy && valid();
        foreach (var box in body.OfType<TextBox>()) box.TextChanged += (_, _) => Refresh();
        dialog.Opened += (_, _) =>
        {
            if (focus != null) { focus.Focus(); focus.SelectAll(); }
            else cancel.Focus();
        };
        cancel.Click += (_, _) => dialog.Close();
        confirm.Click += async (_, _) =>
        {
            if (busy || !valid()) return;
            busy = true;
            cancel.IsEnabled = false;
            Refresh();
            feedback.Text = "Saving…";
            feedback.IsVisible = true;
            var outcome = await apply();
            if (!dialog.IsVisible) return;
            if (outcome is ProjectOutcome.Applied or ProjectOutcome.NoOp)
            {
                dialog.Close();
                return;
            }
            busy = false;
            cancel.IsEnabled = true;
            feedback.Text = model.Status;
            Refresh();
            if (focus != null) focus.Focus(); else cancel.Focus();
        };
        Refresh();
        await dialog.ShowDialog(this);
    }

    // ---- drag and drop ----

    private void ProjectDragPressed(object? sender, PointerPressedEventArgs e)
    {
        projectDragPress = null;
        if (!e.GetCurrentPoint(SidebarLists).Properties.IsLeftButtonPressed || DataContext is not WorkspaceViewModel { CanOrganizeProjects: true } ||
            (e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is not { } button ||
            !button.Classes.Contains("chat-open") || button.DataContext is not SidebarEntry { Chat: { } chat } entry) return;
        projectDragPress = (e.Pointer, e.GetPosition(SidebarLists), chat, entry.Label);
    }

    private void ProjectDragMoved(object? sender, PointerEventArgs e)
    {
        if (projectDragPress is not { } press || press.Pointer != e.Pointer) return;
        if (!e.GetCurrentPoint(SidebarLists).Properties.IsLeftButtonPressed)
        {
            EndProjectDrag();
            return;
        }
        var at = e.GetPosition(SidebarLists);
        if (projectDrag == null)
        {
            if (Math.Abs(at.X - press.Start.X) < ProjectDragThreshold && Math.Abs(at.Y - press.Start.Y) < ProjectDragThreshold) return;
            projectDrag = press.Chat;
            // Taking capture releases the row button, so the drag never also opens the chat.
            e.Pointer.Capture(SidebarLists);
            if (projectDrag == null) return; // capture hand-off cancelled the drag
            ShowProjectDragPreview(press.Title, e);
        }
        else MoveProjectDragPreview(e);
        MarkDropTarget(DropHeaderAt(at));
        e.Handled = true;
    }

    private async void ProjectDragReleased(object? sender, PointerReleasedEventArgs e)
    {
        var chat = projectDrag;
        var target = projectDrag != null ? DropHeaderAt(e.GetPosition(SidebarLists)) : null;
        var dragging = projectDrag != null;
        projectDragPress = null;
        projectDrag = null;
        MarkDropTarget(null);
        HideProjectDragPreview();
        if (!dragging) return;
        e.Handled = true;
        e.Pointer.Capture(null);
        if (chat != null && target?.DataContext is SidebarEntry entry && DataContext is WorkspaceViewModel model)
            await model.MoveChatToProjectAsync(chat, entry.ProjectId);
    }

    private void EndProjectDrag()
    {
        HideProjectDragPreview();
        if (projectDrag == null) return;
        projectDrag = null;
        projectDragPress = null;
        MarkDropTarget(null);
    }

    // Only named project headers and Unfiled accept a chat.
    private Button? DropHeaderAt(Point point) =>
        SidebarLists.InputHitTest(point) is Visual hit && hit.FindAncestorOfType<Button>(includeSelf: true) is
            { DataContext: SidebarEntry { ProjectHeader: true, NamedGroup: true } } header ? header : null;

    private void MarkDropTarget(Button? header)
    {
        if (ReferenceEquals(header, projectDropTarget)) return;
        projectDropTarget?.Classes.Remove(DropTargetClass);
        projectDropTarget = header;
        header?.Classes.Add(DropTargetClass);
    }
}
