using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

partial class Workspace
{
    Control McpPage()
    {
        var servers = new StackPanel { Spacing = 14 };
        var form = new Border { IsVisible = false };
        void Add(string name, string transport)
        {
            var state = Label("● Enabled", Lime);
            var toggle = Switch(true);
            toggle.IsCheckedChanged += (_, _) =>
            {
                state.Text = toggle.IsChecked == true ? "● Enabled" : "○ Disabled";
                state.Foreground = Ink(toggle.IsChecked == true ? Lime : Muted);
            };
            servers.Children.Add(PanelBox(Row(name, transport, Stack(true, 18, state, toggle))));
        }
        Add("Filesystem", "stdio  ·  Project workspace");
        Add("Documentation", "HTTP  ·  docs.example.com/mcp");
        var name = new TextBox { PlaceholderText = "Server name", MaxLength = 60 };
        var transport = Choice(0, "stdio", "HTTP");
        var endpoint = new TextBox { PlaceholderText = "Command or endpoint" };
        form.Child = PanelBox(Stack(false, 12, Label("New server", Gold), name, transport, endpoint,
            Stack(true, 10, ActionButton("Add to demo", () =>
            {
                if (string.IsNullOrWhiteSpace(name.Text) || string.IsNullOrWhiteSpace(endpoint.Text)) return;
                Add(name.Text, transport.SelectedItem + "  ·  " + endpoint.Text);
                name.Text = endpoint.Text = "";
                form.IsVisible = false;
            }, Deep, Gold), ActionButton("Cancel", () => form.IsVisible = false))));
        return Page("MCP", "Manage connections to Model Context Protocol servers. Demo entries never run commands.",
            Layout("*,Auto", true, Label("Servers", Gold, 14), ActionButton("+ Add server", () => form.IsVisible = true, Gold, "Create")),
            form, servers);
    }

    Control AppearancePage()
    {
        var theme = Choice(isDaylight ? 1 : 0, "cr4k3r_j4x", "Daylight");
        theme.SelectionChanged += (_, _) => SetDaylight(theme.SelectedIndex == 1);
        var size = new Slider { Minimum = 12, Maximum = 24, Value = editor.FontSize, TickFrequency = 1, IsSnapToTickEnabled = true, Width = 180 };
        var sampleText = Copy("Message Cercano…", size.Value, "Body");
        var value = Label($"{size.Value} px", Gold);
        size.ValueChanged += (_, _) =>
        {
            foreach (var input in editors) input.FontSize = size.Value;
            sampleText.FontSize = size.Value;
            value.Text = $"{size.Value} px";
        };
        var chips = Stack(true, 7);
        foreach (var role in new[] { Orange, Gold, Lime, Cyan, "Warning", "Error" })
            chips.Children.Add(new Border { Background = Ink(role), Width = 30, Height = 18, CornerRadius = new(3) });
        return Page("Appearance", "Preview the workspace theme and adjust the text editor.",
            Group("Theme", Row("Color scheme", "Applies immediately across the desktop.", theme), Row("Palette", "", chips)),
            Group("Composer", Row("Font size", "", Stack(true, 16, size, value))),
            Stack(false, 12, Label("Live preview", Gold, 14),
                Box(Label("▶  Check the current branch.", Lime, 14), Navy, 14),
                Label("✓  Read   git status", "Success"), Copy("The working tree is clean.", 16, "Body"),
                Stack(true, 12, Label("recap", Lime), Label("Checked the current branch.", Gold)),
                new Border { Child = sampleText, Padding = new(14), Background = Ink(Surface), BorderThickness = new(0,2,0,0), BorderBrush = Ink(Lime) }));
    }

    static Control Meter(string title, string count, double percent, string color)
    {
        var fill = new Border { Background = Ink(color), CornerRadius = new(2) };
        var bar = new Grid { Height = 7, Background = Ink(Line), VerticalAlignment = VerticalAlignment.Center };
        bar.ColumnDefinitions.Add(new ColumnDefinition(percent, GridUnitType.Star));
        bar.ColumnDefinitions.Add(new ColumnDefinition(100 - percent, GridUnitType.Star));
        bar.Children.Add(fill);
        return Layout("170,*,20,116", true, Copy(title, 15, "Body"), bar, new Border(),
            new TextBlock { Text = count, TextAlignment = TextAlignment.Right, Foreground = Ink(color), FontFamily = "Menlo, Consolas, monospace" });
    }
    Control MetricsPage()
    {
        var period = Choice(1, "Today", "Past 7 days", "Past 30 days", "All time");
        var report = new Border();
        void UpdateReport()
        {
            int factor = new[] { 1, 7, 30, 90 }[period.SelectedIndex];
            string Total(int n) => (n * factor).ToString("N0");
            Control Stat(string label, int amount, string color) => PanelBox(Stack(false, 8, Label(label), Copy(Total(amount), 24, color)));
            report.Child = Stack(false, 26, Layout("*,12,*,12,*", true, Stat("Input", 168000, Cyan), new Border(),
                Stat("Output", 32000, Gold), new Border(), Stat("Total tokens", 200000, Lime)),
                Group("By model tier", Meter("1: Primary", Total(116000), 58, Lime), Meter("2: Secondary", Total(62000), 31, Cyan),
                    Meter("3: Local", Total(22000), 11, Gold)),
                Group("By task", Meter("Chat", Total(98000), 49, Lime), Meter("Implementation", Total(54000), 27, Cyan),
                    Meter("Compaction", Total(34000), 17, Gold), Meter("Other", Total(14000), 7, Muted)));
        }
        period.SelectionChanged += (_, _) => UpdateReport();
        UpdateReport();
        return Page("Token metrics", "Sample token consumption across conversations.",
            Row("Reporting period", "", period), report);
    }

    Control ContextPage() => Page("Context", "Read-only breakdown of the sample conversation’s context window.",
        Group("Desktop workspace", Meter("Window used", "27.8k / 128k", 21.72, Lime)),
        Group("Context composition", Meter("Conversation", "13,600", 48.92, Gold),
            Meter("Tool results", "7,200", 25.9, Cyan), Meter("Instructions", "4,800", 17.27, Lime),
            Meter("Tool definitions", "2,200", 7.91, Muted)),
        Group("Latest compaction", Row("Summary", "The desktop layout and keyboard shortcuts were reviewed. Screenshot export needs a writable folder.", Label("6 turns", Cyan))));
}
