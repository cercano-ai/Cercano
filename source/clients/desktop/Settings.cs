using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

partial class Workspace
{
    readonly Grid workspaceView;
    readonly Border settingsView = new() { IsVisible = false };
    readonly Border pageHost = new();
    readonly StackPanel menu = new() { Spacing = 4 };
    readonly Dictionary<int, ScrollViewer> pages = [];
    readonly TextBlock breadcrumb = Label("");
    int selectedPage;

    static readonly string[] pageNames =
        ["General", "Cloud accounts", "Routing", "Runtime", "Local models", "MCP", "Appearance", "Token metrics", "Context"];
    static readonly string[] symbols = [
        "M2 6H22 M2 18H22 M7 3V9 M16 15V21",
        "M6 18C-1 18 0 8 6 9C8 0 19 3 19 11C25 12 23 18 19 18Z",
        "M2 12H8L14 5H22 M8 12L14 19H22 M18 1L22 5L18 9 M18 15L22 19L18 23",
        "M2 4H22V20H2Z M6 8L10 12L6 16 M12 16H18",
        "M2 7L12 2L22 7L12 12Z M2 12L12 17L22 12 M2 17L12 22L22 17",
        "M7 2V7 M17 2V7 M4 7H20V10Q20 18 12 18Q4 18 4 10Z M12 18V23",
        "M12 2A10 10 0 1 0 12 22A10 10 0 1 0 12 2 M12 2V22 M12 6H19 M12 10H21 M12 14H21 M12 18H19",
        "M3 2V21H22 M8 17V11 M14 17V4 M20 17V8",
        "M4 2H16L21 7V22H4Z M8 10H17 M8 14H17 M8 18H14"
    ];

    void SettingsShortcut(object? sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        if (e.Key == Key.OemComma && e.KeyModifiers == (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control))
            ShowSettings();
        else if (e.Key == Key.Escape && settingsView.IsVisible) BackToChat();
        else return;
        e.Handled = true;
    }

    void BackToChat()
    {
        settingsView.IsVisible = false;
        workspaceView.IsVisible = true;
        if (tab == 0) editor.Focus();
    }

    void ShowSettings()
    {
        if (settingsView.Child == null)
        {
            var top = Layout("Auto,*,Auto", true, Label("  ▒▒ CERCANO    ", Orange, 17),
                breadcrumb, ActionButton("←  Back to chat   esc", BackToChat, Gold));
            var nav = Box(Layout("*,Auto", false, new ScrollViewer { Content = menu },
                Stack(false, 7, Label("  LOCAL DEMO", Cyan, 12), Label("  Changes last this session", Muted, 12))), "Sidebar", 14);
            settingsView.Child = Layout("50,*", false, Box(top, Deep, 7),
                Layout("266,1,*", true, nav, new Border { Background = Ink(Line) }, pageHost));
        }
        workspaceView.IsVisible = false;
        settingsView.IsVisible = true;
        GoToPage(selectedPage);
    }

    void GoToPage(int index)
    {
        selectedPage = index;
        breadcrumb.Text = "Settings  /  " + pageNames[index];
        menu.Children.Clear();
        for (int i = 0; i < pageNames.Length; i++)
        {
            int id = i;
            bool active = id == index;
            string? group = id switch { 0 => "WORKSPACE", 1 => "INFERENCE", 5 => "INTEGRATIONS", 6 => "INTERFACE", 7 => "INSPECTION", _ => null };
            if (group != null)
            {
                var caption = Label(group, Muted, 11);
                caption.Margin = new(14, 20, 0, 6);
                menu.Children.Add(caption);
            }
            var item = ActionButton("", () => GoToPage(id), bg: active ? "Selected" : "Transparent");
            item.HorizontalAlignment = HorizontalAlignment.Stretch;
            item.Padding = new(14, 11);
            item.Content = Stack(true, 14, new Avalonia.Controls.Shapes.Path
            {
                Data = Geometry.Parse(symbols[i]), Width = 14, Height = 14, Stretch = Stretch.Uniform,
                Stroke = Ink(active ? Gold : Muted), StrokeThickness = 1.4
            }, Label(pageNames[i], active ? Gold : "Chat", 14));
            Avalonia.Automation.AutomationProperties.SetName(item, pageNames[i]);
            menu.Children.Add(item);
        }
        if (!pages.TryGetValue(index, out var view))
        {
            var content = index switch
            {
                0 => GeneralPage(), 1 => AccountsPage(), 2 => RoutingPage(), 3 => RuntimePage(),
                4 => ModelsPage(), 5 => McpPage(), 6 => AppearancePage(), 7 => MetricsPage(),
                _ => ContextPage()
            };
            var panel = new Border { Child = content, MaxWidth = 1020, Padding = new(40, 32, 40, 48) };
            pages[index] = view = new ScrollViewer { Content = panel };
        }
        pageHost.Child = view;
    }

    static TextBlock Copy(string text, double size = 14, string color = Muted) => new()
    {
        Text = text, FontSize = size, Foreground = Ink(color), TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center
    };
    static Control TitleBlock(string title, string description)
    {
        var heading = Copy(title, 29, "Strong");
        heading.FontWeight = FontWeight.SemiBold;
        return Stack(false, 6, heading, Copy(description, 15));
    }
    static Border PanelBox(Control child, double pad = 18) => new()
    {
        Child = child, Background = Ink(Surface), CornerRadius = new(7), Padding = new(pad)
    };
    static Control Group(string title, params Control[] rows)
    {
        var stack = new StackPanel();
        foreach (var row in rows)
        {
            if (stack.Children.Count > 0) stack.Children.Add(new Border { Height = 1, Background = Ink(Line) });
            stack.Children.Add(new Border { Child = row, Padding = new(18, 12) });
        }
        return Stack(false, 10, Label(title, Gold, 14), PanelBox(stack, 0));
    }
    static Control Row(string name, string detail, Control field)
    {
        var left = Stack(false, 4, Copy(name, 16, "Strong"));
        if (detail.Length > 0) left.Children.Add(Copy(detail));
        left.VerticalAlignment = VerticalAlignment.Center;
        left.Margin = new(0, 0, 18, 0);
        field.VerticalAlignment = VerticalAlignment.Center;
        Avalonia.Automation.AutomationProperties.SetName(field, name);
        return Layout("*,Auto", true, left, field);
    }
    static ComboBox Choice(int selected, params string[] choices) => new()
    {
        ItemsSource = choices, SelectedIndex = selected, Width = 220, Background = Ink(Deep),
        Foreground = Ink("Body"), BorderBrush = Ink(Line), CornerRadius = new(4),
        FontSize = 14, Padding = new(12, 7), HorizontalAlignment = HorizontalAlignment.Stretch
    };
    static ToggleSwitch Switch(bool on) => new()
    {
        IsChecked = on, OnContent = "", OffContent = ""
    };
    static StackPanel Page(string name, string description, params Control[] parts)
    {
        var page = Stack(false, 26, TitleBlock(name, description));
        foreach (var part in parts) page.Children.Add(part);
        return page;
    }

    public void RenderSettings(string folder)
    {
        Directory.CreateDirectory(folder);
        editor.Text = "Draft before settings";
        ShowSettings();
        for (int i = 0; i < pageNames.Length; i++)
        {
            GoToPage(i);
            UpdateLayout();
            using var frame = this.CaptureRenderedFrame();
            var name = pageNames[i].ToLowerInvariant().Replace(' ', '-');
            frame!.Save(Path.Combine(folder, name + (isDaylight ? "-daylight" : "") + ".png"),
                new PngBitmapEncoderOptions());
        }
        BackToChat();
        if (editor.Text != "Draft before settings" || Current.Items.Count != 2 || !workspaceView.IsVisible)
            throw new InvalidOperationException("Settings lost workspace state");
    }
}
