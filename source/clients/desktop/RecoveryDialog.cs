using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace Cercano.Desktop;

internal sealed class RecoveryDialog : Window
{
    public RecoveryDialog(RecoveryWarning warning)
    {
        Title = "Terminate the old host and recover this conversation?";
        Width = 590;
        Height = 490;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var cancel = new Button { Content = "Cancel" }.As(ActionKind.Secondary);
        var confirm = new Button { Content = "Terminate old host and recover" }.As(ActionKind.Danger);
        cancel.Click += (_, _) => Close(false);
        confirm.Click += (_, _) => Close(true);
        Opened += (_, _) => cancel.Focus();
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key is not (Key.Enter or Key.Escape or Key.N or Key.Y)) return;
            e.Handled = true;
            Close(e.Key == Key.Y && e.KeyModifiers == KeyModifiers.None);
        }, RoutingStrategies.Tunnel);
        var body = new StackPanel { Margin = new Thickness(22), Spacing = 14 };
        Content = new ScrollViewer { Content = body };
        void Paragraph(string text, bool bold = false) => body.Children.Add(new TextBlock
        {
            Text = text, TextWrapping = TextWrapping.Wrap,
            FontWeight = bold ? FontWeight.Bold : FontWeight.Normal
        });
        Paragraph("All conversations and tasks on the old host will be interrupted. Unsaved output will be lost.", true);
        Paragraph($"Conversation: {warning.Conversation}\nOld host: {warning.Source}\nOwnership epoch: {warning.Epoch}\nOperation: {warning.Operation}\nDestination: {warning.Destination}");
        Paragraph("Without an inventory, the full impact is unknown. Committed history is preserved. Pending writes and external effects can remain uncertain. Interrupted actions will not replay.");
        Paragraph("The agent requests a graceful stop, then forces the exact old process to quit if necessary. It refuses recovery if it cannot verify process identity or containment. It checks ownership again before reassignment.");
        Paragraph("Approval applies only to this attempt. Y confirms. N, Escape or Enter cancels.");
        body.Children.Add(new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 12, Children = { cancel, confirm } });
    }
}
