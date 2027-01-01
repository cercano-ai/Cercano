using Avalonia.Input;
using Avalonia.Interactivity;

namespace Cercano.Desktop;

// Plain Escape presses the selected working chat's Stop button. It is the last
// Escape layer: Help, Find, Settings, previews, menus, popovers, the organizer and
// dialogs all see Escape first and handle it.
public partial class MainWindow
{
    private bool escapeDown;
    private bool escapeRepeat;

    private void InitializeEscapeStop()
    {
        // Avalonia 12 has no repeat flag, so latch on every key-down (even one another
        // layer handled) and release on key-up: holding Escape never stops a later reply.
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            escapeRepeat = escapeDown;
            escapeDown = true;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyUpEvent, (_, e) => { if (e.Key == Key.Escape) escapeDown = false; },
            RoutingStrategies.Tunnel, handledEventsToo: true);
        Deactivated += (_, _) => escapeDown = false;
        KeyDown += EscapeStopKeyDown;
    }

    private void EscapeStopKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None || escapeRepeat) return;
        if (HelpOverlay.IsVisible || PreviewOverlay.IsVisible || SettingsRoot.IsVisible || FindBar.IsVisible ||
            ProjectOrganizerOpen || modelPopover != null || !WorkspaceGrid.IsVisible) return;
        // The Stop button's own guards: shown for the selected working chat, enabled unless changing chat.
        if (DataContext is not WorkspaceViewModel { CanStop: true, ChangingChat: false } model) return;
        model.Stop();
        e.Handled = true;
    }
}
