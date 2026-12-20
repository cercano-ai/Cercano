using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Cercano.Desktop;

public sealed class HistoryView : ScrollViewer
{
    public HistoryView()
    {
        HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled;
        DataContextChanged += (_, _) => Content = DataContext is TranscriptRows rows ? new TranscriptControl(rows) : null;
    }
}

public partial class MainWindow : Window
{
    public MainWindow()
    {
        AvaloniaXamlLoader.Load(this);
    }

    private async void RenameChat(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        if (sender is not MenuItem { DataContext: SidebarEntry { Chat: { } chat, Model: var model } }
            || model.Viewing) return;
        var title = new TextBox { Text = chat.Title, PlaceholderText = "Chat title" };
        var save = new Button { Content = "Rename", IsDefault = true, IsEnabled = false };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var dialog = new Window
        {
            Title = "Rename chat", Width = 380, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, CanResize = false,
            Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(18), Spacing = 14,
                Children = { title, new StackPanel
                {
                    Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                    Children = { cancel, save }
                } }
            }
        };
        dialog.Opened += (_, _) => { title.Focus(); title.SelectAll(); };
        title.TextChanged += (_, _) => save.IsEnabled = !string.IsNullOrWhiteSpace(title.Text)
            && title.Text.Trim() != chat.Title;
        cancel.Click += (_, _) => dialog.Close();
        save.Click += (_, _) => dialog.Close(title.Text?.Trim());
        if (await dialog.ShowDialog<string?>(this) is { Length: > 0 } name)
            await model.RenameAsync(chat, name);
    }
}
