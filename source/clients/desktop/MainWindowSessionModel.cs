using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;

namespace Cercano.Desktop;

public partial class MainWindow
{
    private async void PickSessionModel(object? sender, Avalonia.Interactivity.RoutedEventArgs args) =>
        OpenSessionModel(DataContext as WorkspaceViewModel);

    private async void OpenSessionModel(WorkspaceViewModel? model)
    {
        if (model != null)
            await model.PickSessionModelAsync(ConfirmSessionModelAsync);
    }

    private async Task<SessionModelChoice?> ConfirmSessionModelAsync(SessionModelOffer offer, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var choices = new ListBox { ItemsSource = offer.Choices, MaxHeight = 220 };
        AutomationProperties.SetName(choices, "Chat model choices");
        var apply = new Button { Content = "Apply to this chat", IsEnabled = false };
        var close = new Button { Content = offer.SupportsOwnedChange ? "Cancel" : "Close", IsCancel = true };
        var dialog = new Window
        {
            Title = "Chat model", Width = 460, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, CanResize = false,
            Content = new StackPanel
            {
                Margin = new Thickness(18), Spacing = 12,
                Children =
                {
                    new TextBlock { Text = $"Effective profile / model: {offer.Status.EffectiveLabel}", TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                    new TextBlock { Text = offer.Status.Override == null ? "Using normal routing" : "This chat has a model override" },
                    new TextBlock { Text = offer.SupportsOwnedChange
                        ? "Choose a tier or clear the override, then apply. This affects the next message in this chat, not delegation or background work."
                        : "Read only: this agent does not support changing the model from the pinned terminal.",
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                    offer.Choices.Count == 0 ? new TextBlock { Text = "No tier choices or override to clear." } : choices,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8, Children = { close, apply }
                    }
                }
            }
        };
        apply.IsVisible = offer.SupportsOwnedChange && offer.Choices.Count != 0;
        choices.SelectionChanged += (_, _) => apply.IsEnabled = offer.SupportsOwnedChange && choices.SelectedItem != null;
        apply.Click += (_, _) =>
        {
            if (!token.IsCancellationRequested && offer.SupportsOwnedChange && choices.SelectedItem is SessionModelChoice choice)
                dialog.Close(choice);
        };
        close.Click += (_, _) => dialog.Close();
        using var cancel = token.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (dialog.IsVisible) dialog.Close();
        }));
        return await dialog.ShowDialog<SessionModelChoice?>(this);
    }
}
