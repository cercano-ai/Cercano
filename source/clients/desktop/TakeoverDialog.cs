using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace Cercano.Desktop;

internal sealed class TakeoverDialog : Window
{
    public TakeoverDialog(string conversation)
    {
        Title = "This conversation is open in another client. Take over here?";
        Width = 560;
        Height = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var cancel = new Button { Content = "Cancel" }.As(ActionKind.Secondary);
        var confirm = new Button { Content = "Take over here" }.As(ActionKind.Primary);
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
        Paragraph("The previous client will lose control. Running work will continue on its current host.", true);
        Paragraph($"Conversation: {conversation}");
        Paragraph("Attached viewers disconnect: any client currently attached to this conversation loses its live view and must reattach.");
        Paragraph("Approval applies only to this attempt. Y confirms. N, Escape or Enter cancels.");
        body.Children.Add(new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 12, Children = { cancel, confirm } });
    }
}
