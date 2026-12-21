using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;

namespace Cercano.Desktop;

public interface ISettingsPage
{
    Task RefreshAsync(CancellationToken token);
}

public partial class MainWindow
{
    private readonly Dictionary<string, ScrollViewer> settingsPages = new();
    private string currentPage = "General";
    private CancellationTokenSource? settingsRead;
    private IInputElement? previousFocus;

    private void InitializeSettings()
    {
        KeyDown += (_, e) =>
        {
            if (e.Handled) return;
            if (e.Key == Key.OemComma && e.KeyModifiers == (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control))
                OpenSettings();
            else if (e.Key == Key.Escape && SettingsRoot.IsVisible) ReturnToChat();
            else return;
            e.Handled = true;
        };
        Closed += (_, _) => EndSettingsPage();
        SettingsButton.Click += (_, _) => OpenSettings();
        BackButton.Click += (_, _) => ReturnToChat();
        foreach (var name in new[] { "General", "Cloud accounts", "Routing", "Runtime", "Local models", "MCP", "Appearance", "Token metrics", "Context" })
        {
            var button = new Button { Content = name, HorizontalAlignment = HorizontalAlignment.Stretch,
                IsEnabled = name is "MCP" or "Runtime" or "General" or "Cloud accounts" or "Appearance" or "Token metrics" or "Context" };
            button.Click += (_, _) => SelectPage(name);
            SettingsMenu.Children.Add(button);
        }
    }

    private void OpenSettings()
    {
        if (SettingsRoot.IsVisible || DataContext is not WorkspaceViewModel { Viewing: false }) return;
        previousFocus = FocusManager?.GetFocusedElement();
        WorkspaceGrid.IsVisible = false;
        SettingsRoot.IsVisible = true;
        BackButton.Focus();
        SelectPage(currentPage);
    }

    private void ReturnToChat()
    {
        EndSettingsPage();
        SettingsRoot.IsVisible = false;
        WorkspaceGrid.IsVisible = true;
        previousFocus?.Focus();
        previousFocus = null;
    }

    private void EndSettingsPage()
    {
        var previous = settingsRead;
        settingsRead = null;
        previous?.Cancel();
        previous?.Dispose();
    }

    private async void SelectPage(string name)
    {
        if (DataContext is not WorkspaceViewModel workspace || workspace.Viewing) return;
        EndSettingsPage();
        currentPage = name;
        SettingsTitle.Text = $"Settings  /  {name}";
        if (!settingsPages.TryGetValue(name, out var page))
        {
            Control content = name switch
            {
                "Appearance" => new AppearanceSettings(this),
                "Cloud accounts" => new CloudAccounts(workspace),
                "MCP" => new McpSettings(workspace),
                "Runtime" => new RuntimeSettings(workspace),
                "General" => new GeneralSettings(workspace),
                "Token metrics" or "Context" => new UsageSettings(workspace, name == "Context"),
                _ => throw new ArgumentOutOfRangeException(nameof(name))
            };
            content.Margin = new Thickness(28);
            page = new ScrollViewer { Content = content };
            settingsPages.Add(name, page);
            PageHost.Children.Add(page);
        }
        foreach (var item in settingsPages.Values) item.IsVisible = item == page;
        var read = new CancellationTokenSource();
        settingsRead = read;
        try { await ((ISettingsPage)page.Content!).RefreshAsync(read.Token); }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
    }
}
