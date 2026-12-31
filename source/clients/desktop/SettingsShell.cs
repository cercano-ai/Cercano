using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using PathIconShape = Avalonia.Controls.Shapes.Path;

namespace Cercano.Desktop;

public interface ISettingsPage
{
    Task RefreshAsync(CancellationToken token);
}

public partial class MainWindow
{
    private static readonly (string? Group, string Name, string Icon)[] SettingsNavigation =
    [
        ("WORKSPACE", "General", "M2 6H22 M2 18H22 M7 3V9 M16 15V21"),
        ("INFERENCE", "Cloud accounts", "M6 18C-1 18 0 8 6 9C8 0 19 3 19 11C25 12 23 18 19 18Z"),
        (null, "Routing", "M2 12H8L14 5H22 M8 12L14 19H22 M18 1L22 5L18 9 M18 15L22 19L18 23"),
        (null, "Runtime", "M2 4H22V20H2Z M6 8L10 12L6 16 M12 16H18"),
        (null, "Local models", "M2 7L12 2L22 7L12 12Z M2 12L12 17L22 12 M2 17L12 22L22 17"),
        ("INTEGRATIONS", "MCP", "M7 2V7 M17 2V7 M4 7H20V10Q20 18 12 18Q4 18 4 10Z M12 18V23"),
        ("INTERFACE", "Appearance", "M12 2A10 10 0 1 0 12 22A10 10 0 1 0 12 2 M12 2V22 M12 6H19 M12 10H21 M12 14H21 M12 18H19"),
        ("INSPECTION", "Token metrics", "M3 2V21H22 M8 17V11 M14 17V4 M20 17V8"),
        (null, "Context", "M4 2H16L21 7V22H4Z M8 10H17 M8 14H17 M8 18H14")
    ];

    private readonly Dictionary<string, ScrollViewer> settingsPages = new();
    private string currentPage = "General";
    private CancellationTokenSource? settingsRead;
    private IInputElement? previousFocus;

    private void InitializeSettings()
    {
        KeyDown += (_, e) =>
        {
            if (e.Handled || HelpOverlay.IsVisible) return;
            if (DesktopShortcuts.Settings.Matches(e))
                OpenSettings();
            else if (e.Key == Key.Escape && SettingsRoot.IsVisible) ReturnToChat();
            else return;
            e.Handled = true;
        };
        Closed += (_, _) => EndSettingsPage();
        SettingsButton.Click += (_, _) => OpenSettings();
        BackButton.Click += (_, _) => ReturnToChat();
        foreach (var (group, name, icon) in SettingsNavigation)
        {
            if (group is not null)
                SettingsMenu.Children.Add(new TextBlock { Classes = { "label", "settings-group" }, Text = group });

            var geometry = Geometry.Parse(icon);
            var button = new Button
            {
                Classes = { "settings-nav" },
                Content = name,
                ContentTemplate = new FuncDataTemplate<string>((label, _) => new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 14,
                    Children =
                    {
                        new PathIconShape { Data = geometry, Width = 14, Height = 14, Stretch = Stretch.Uniform, StrokeThickness = 1.4 },
                        new TextBlock { Classes = { "label" }, Text = label }
                    }
                })
            };
            AutomationProperties.SetName(button, name);
            button.Click += (_, _) => SelectPage(name);
            SettingsMenu.Children.Add(button);
        }
    }

    private void OpenSettings()
    {
        if (SettingsRoot.IsVisible || ProjectOrganizerOpen || DataContext is not WorkspaceViewModel { Viewing: false, ChangingChat: false }) return;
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

    // In-page links behave like the sidebar item, including focus, as Cloud accounts → Routing does.
    private void OpenLinkedPage(string name)
    {
        SelectPage(name);
        SettingsMenu.Children.OfType<Button>().First(button => Equals(button.Content, name)).Focus();
    }

    private async void SelectPage(string name)
    {
        if (DataContext is not WorkspaceViewModel workspace || workspace.Viewing) return;
        EndSettingsPage();
        currentPage = name;
        SettingsTitle.Text = $"Settings  /  {name}";
        foreach (var button in SettingsMenu.Children.OfType<Button>())
            button.Classes.Set("active", Equals(button.Content, name));
        if (!settingsPages.TryGetValue(name, out var page))
        {
            Control content = name switch
            {
                "Appearance" => new AppearanceSettings(this),
                "Cloud accounts" => new CloudAccounts(workspace, openRouting: () =>
                {
                    SelectPage("Routing");
                    SettingsMenu.Children.OfType<Button>().First(button => Equals(button.Content, "Routing")).Focus();
                }),
                "MCP" => new McpSettings(workspace),
                "Local models" => new LocalModelsSettings(workspace, openRuntime: () => OpenLinkedPage("Runtime")),
                "Routing" => new RoutingSettings(workspace, openRuntime: () => OpenLinkedPage("Runtime")),
                "Runtime" => new RuntimeSettings(workspace, openModels: () => OpenLinkedPage("Local models")),
                "General" => new GeneralSettings(workspace),
                "Token metrics" or "Context" => new UsageSettings(workspace, name == "Context"),
                _ => throw new ArgumentOutOfRangeException(nameof(name))
            };
            SettingsUi.PlaceInColumn(content);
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
