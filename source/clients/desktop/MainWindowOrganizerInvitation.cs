using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Cercano.Desktop;

// Phase 5 item 1: the one-time Organize projects invitation and the lasting entry points
// (the sidebar Projects area button and the Unfiled header menu). Every path ends in
// OpenProjectOrganizer(), which only opens the scope step; analysis starts there on request.
// The first eligible invitation for an agent opens that step by itself, with a short welcome.
public partial class MainWindow
{
    /// <summary>Raised whenever an entry point asks for the organizer (test and diagnostics hook).</summary>
    internal event Action? ProjectOrganizerRequested;

    private WorkspaceViewModel? invitationModel;
    private DispatcherTimer? invitationRetry;

    private void InitializeOrganizerInvitation()
    {
        void Watch(WorkspaceViewModel? next)
        {
            if (invitationModel != null) invitationModel.PropertyChanged -= InvitationChanged;
            invitationModel = next;
            if (next != null) next.PropertyChanged += InvitationChanged;
        }
        DataContextChanged += (_, _) =>
        {
            Watch(DataContext as WorkspaceViewModel);
            QueueOrganizerWelcome();
        };
        Opened += (_, _) => QueueOrganizerWelcome();
        Closed += (_, _) =>
        {
            invitationRetry?.Stop();
            Watch(null);
        };
    }

    private void InvitationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WorkspaceViewModel.ShowOrganizerInvitation) or nameof(WorkspaceViewModel.CanUseProjectOrganizer))
            QueueOrganizerWelcome();
    }

    // Posted: the invitation is published in the middle of sidebar and history updates.
    private void QueueOrganizerWelcome() => Dispatcher.UIThread.Post(OfferOrganizerWelcome, DispatcherPriority.Background);

    private void OfferOrganizerWelcome()
    {
        if (!IsVisible || DataContext is not WorkspaceViewModel
            { ShowOrganizerInvitation: true, CanUseProjectOrganizer: true, OrganizerStep: OrganizerStep.Closed } model)
        {
            invitationRetry?.Stop();
            return;
        }
        if (OrganizerWelcomeBlocked(model))
        {
            // The sidebar banner stays available meanwhile. Dialogs, menus and overlays share no
            // closing event, so look again until the way is clear or the invitation is answered.
            invitationRetry ??= new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background, (_, _) => OfferOrganizerWelcome());
            invitationRetry.Start();
            return;
        }
        invitationRetry?.Stop();
        OpenProjectOrganizer(welcome: true);
    }

    // Never cover, or take focus from, something the user already has open.
    private bool OrganizerWelcomeBlocked(WorkspaceViewModel model) =>
        HelpOverlay.IsVisible || PreviewOverlay.IsVisible || SettingsRoot.IsVisible || !WorkspaceGrid.IsVisible ||
        model.ChangingChat || model.ShowingProjectContext || setupOpening != null || projectDrag != null ||
        OwnedWindows.Any(w => w.IsVisible) ||
        Composer.Child is TextBox { IsFocused: true, Text.Length: > 0 } || // mid-message
        this.GetVisualDescendants().OfType<Control>().Any(c => c is Popup { IsOpen: true } ||
            c.ContextMenu is { IsOpen: true } || c is Button { Flyout.IsOpen: true });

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
        if (hadFocus) ProjectsHeadingAction("SidebarOrganizeProjects")?.Focus(NavigationMethod.Tab);
    }

    /// <summary>A PROJECTS heading icon action (it lives in the ChatList template), realized and scrolled into view.</summary>
    internal Button? ProjectsHeadingAction(string name)
    {
        if (this.FindControl<ListBox>("ChatList") is not { } list ||
            list.Items.OfType<SidebarEntry>().FirstOrDefault(e => e.ProjectsSection) is not { } heading) return null;
        list.ScrollIntoView(heading);
        list.UpdateLayout();
        return list.ContainerFromItem(heading)?.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Name == name);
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
