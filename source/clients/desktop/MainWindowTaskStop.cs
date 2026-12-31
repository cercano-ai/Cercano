using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Cercano.Desktop;

public partial class MainWindow
{
    private async void StopTask(object? sender, RoutedEventArgs args)
    {
        if (DataContext is WorkspaceViewModel model)
            await model.RequestTaskStopAsync(ConfirmTaskStopAsync);
    }

    private async Task<bool> ConfirmTaskStopAsync(TaskStopTarget target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var stop = new Button { Content = "Request stop" }.As(ActionKind.Danger);
        var cancel = new Button { Content = "Cancel", IsCancel = true }.As(ActionKind.Secondary);
        var dialog = new Window
        {
            Title = "Stop task?", Width = 460, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, CanResize = false,
            Content = new StackPanel
            {
                Margin = new Thickness(18), Spacing = 12,
                Children =
                {
                    new TextBlock { Text = $"Request a stop for Task {target.TabNumber}? This does not close the tab.", TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = $"Parent: {target.ParentId}\nTask: {target.TaskId}\nChild: {target.ChildId}", TextWrapping = TextWrapping.Wrap },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8, Children = { cancel, stop }
                    }
                }
            }
        };
        dialog.Opened += (_, _) => cancel.Focus();
        stop.Click += (_, _) => dialog.Close(!token.IsCancellationRequested);
        cancel.Click += (_, _) => dialog.Close(false);
        using var registration = token.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (dialog.IsVisible) dialog.Close(false);
        }));
        return await dialog.ShowDialog<bool>(this);
    }
}
