using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Cercano.Desktop;

// Phase 5 item 1: the one-time Organize projects invitation and the lasting entry points
// (the sidebar Projects area button and the Unfiled header menu). Every path ends in
// OpenProjectOrganizer(), which only opens the review overlay; analysis starts there on request.
public partial class MainWindow
{
    /// <summary>Raised whenever an entry point asks for the organizer (test and diagnostics hook).</summary>
    internal event Action? ProjectOrganizerRequested;

    private void RequestProjectOrganizer()
    {
        if (DataContext is not WorkspaceViewModel { CanOpenProjectOrganizer: true }) return;
        ProjectOrganizerRequested?.Invoke();
        OpenProjectOrganizer();
    }

    private void OrganizeProjectsClick(object? sender, RoutedEventArgs e) => RequestProjectOrganizer();

    private void AcceptOrganizerInvitation(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not WorkspaceViewModel { CanOpenProjectOrganizer: true } model) return;
        model.AnswerOrganizerInvitation();
        RequestProjectOrganizer();
    }

    private void DismissOrganizerInvitation(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not WorkspaceViewModel model) return;
        var hadFocus = OrganizerInvitation.IsKeyboardFocusWithin;
        model.AnswerOrganizerInvitation();
        // Keyboard focus moves to the lasting entry point instead of being lost with the banner.
        if (hadFocus) SidebarOrganizeProjects.Focus(NavigationMethod.Tab);
    }

    // Unfiled header menu: Organize projects for the chats it holds, including new terminal chats.
    private void BuildUnfiledMenu(ContextMenu menu, WorkspaceViewModel model)
    {
        var item = new MenuItem { Header = "Organize projects…", IsEnabled = model.CanOpenProjectOrganizer };
        AutomationName(item, "Organize projects");
        item.Click += (_, _) => RequestProjectOrganizer();
        menu.Items.Add(item);
    }
}
