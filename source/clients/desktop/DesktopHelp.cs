using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;

namespace Cercano.Desktop;

internal static class DesktopShortcuts
{
    internal static KeyModifiers Primary => OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
    internal static readonly KeyGesture Help = new(Key.F1);
    internal static readonly KeyGesture Find = new(Key.F, Primary);
    internal static readonly KeyGesture Settings = new(Key.OemComma, Primary);

    internal static string Label(KeyGesture gesture)
    {
        List<string> parts = [];
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Control)) parts.Add("Ctrl");
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Meta)) parts.Add(OperatingSystem.IsMacOS() ? "Cmd" : "Meta");
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
        parts.Add(gesture.Key switch
        {
            Key.Enter => "Enter",
            Key.OemComma => ",",
            _ => gesture.Key.ToString(),
        });
        return string.Join('+', parts);
    }
}

public static class SendShortcutLabel
{
    // Send button caption for the composer's live gesture: plain Enter shows only ↵,
    // the configured modifier chord keeps its symbol, and no gesture shows just "Send".
    public static readonly IValueConverter Converter = new FuncValueConverter<KeyGesture?, string>(gesture =>
        gesture switch
        {
            null => "Send",
            { KeyModifiers: KeyModifiers.None } => "Send  ↵",
            { KeyModifiers: KeyModifiers.Meta } when OperatingSystem.IsMacOS() => "Send  ⌘↵",
            { KeyModifiers: KeyModifiers.Control } => "Send  Ctrl ↵",
            _ => "Send  " + DesktopShortcuts.Label(gesture),
        });
}

public partial class MainWindow
{
    private IInputElement? helpReturnFocus;

    private void InitializeHelp()
    {
        HelpFind.Text = $"Find in chat: {DesktopShortcuts.Label(DesktopShortcuts.Find)} searches loaded messages in the visible chat or task transcript. In the search box, Enter goes to the next match and Shift+Enter goes to the previous match. Escape closes Find.";
        HelpSettings.Text = $"Settings: use the Projects pane’s Settings button or {DesktopShortcuts.Label(DesktopShortcuts.Settings)}. Use Back to chat or Escape to return. Settings are not available in read-only reply windows.";
        HelpVersion.Text = $"Desktop assembly version: {typeof(MainWindow).Assembly.GetName().Version}";
        HelpCommands.Text = "Commands in the message box: /help, /search text, /s, /theme, /mcp, /runtime, /m, /mode, /model, /plan, /export, /traj, /tools, /tool, /restart-agent, /bounce, /rename title, /clear, /history, /c, /compact, /context, /setup, /d, /quit. /setup opens Routing settings for processing-mode review.";
        HelpButton.Click += (_, _) => OpenHelp();
        HelpClose.Click += (_, _) => CloseHelp();
        RebuildButton.Click += (_, _) => _ = RebuildAndRestart();
        RebuildCopyError.Click += (_, _) => _ = CopyUpdateError(Clipboard);
        HelpCopyUpdateError.Click += (_, _) => _ = CopyUpdateError(Clipboard);
        AddHandler(KeyDownEvent, HelpKeyDown, RoutingStrategies.Tunnel);
    }

    private void HelpKeyDown(object? sender, KeyEventArgs e)
    {
        if (DesktopShortcuts.Help.Matches(e)) OpenHelp();
        else if (HelpOverlay.IsVisible && e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None) CloseHelp();
        else return;
        e.Handled = true;
    }

    private void OpenHelp()
    {
        if (HelpOverlay.IsVisible || ProjectOrganizerOpen) return; // never opens underneath the organizer
        helpReturnFocus = FocusManager?.GetFocusedElement();
        HelpSend.Text = Composer.SendGesture is { } send
            ? $"Send a message: click Send or press {DesktopShortcuts.Label(send)} in the composer. Shift+Enter adds a line."
            : "Send a message: click Send. The keyboard send shortcut is disabled. Shift+Enter adds a line.";
        HelpOverlay.IsVisible = true;
        HelpClose.Focus();
        MainSurface.IsEnabled = false;
    }

    // Title-bar shortcut for Help > Restart with Update: same view-model flow, so its
    // dev gate, blockers, duplicate-start guard and handoff all apply unchanged.
    private async Task RebuildAndRestart()
    {
        if (DataContext is not WorkspaceViewModel { ShowRestartWithUpdate: true } model) return;
        RebuildPopover.IsOpen = true;
        if (!model.Updating) await model.RestartWithUpdate();
    }

    internal async Task CopyUpdateError(IClipboard? clipboard)
    {
        if (DataContext is not WorkspaceViewModel { HasUpdateError: true } model) return;
        var details = model.UpdateError;
        var copied = false;
        try
        {
            if (clipboard != null)
            {
                await clipboard.SetTextAsync(details);
                copied = true;
            }
        }
        catch (Exception) { /* An unavailable clipboard must not crash the UI or show success. */ }
        if (model.UpdateError == details) model.ReportUpdateCopy(copied);
    }

    private void CloseHelp()
    {
        MainSurface.IsEnabled = !PreviewOverlay.IsVisible;
        HelpOverlay.IsVisible = false;
        if (helpReturnFocus is not Control { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } control || !control.Focus())
            HelpButton.Focus();
        helpReturnFocus = null;
    }
}
