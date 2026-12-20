using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

partial class Workspace
{
    Control GeneralPage() => Page("General", "Manage tool permissions, agent lifetime and execution checks.",
        Group("Permissions",
            Row("Tool approval", "Choose when Cercano asks before running a tool.", Choice(0, "Strict", "Permissive", "Bypass"))),
        Group("Agent",
            Row("Stop agent on exit", "Shut down the agent when its last client disconnects.", Switch(false))),
        Group("Watchdog",
            Row("Check agent activity", "Monitor work for repeated or unproductive actions.", Switch(true)),
            Row("Intervention mode", "Choose how the agent must respond to a check.", Choice(0, "Challenge and justify", "Strict")),
            Row("Show checks in chat", "Include watchdog feedback in the transcript.", Switch(false)),
            Row("Escalate after", "Number of repeated checks before escalation.", new NumericUpDown
                { Value = 3, Minimum = 1, Maximum = 99, Width = 100, FormatString = "0", Background = Ink(Deep) })));

    readonly string[] accounts = ["OpenAI · Personal", "DeepInfra · Work", "Anthropic · Studio"];
    Control AccountsPage()
    {
        var editorHost = new Border();
        var list = new StackPanel { Spacing = 6 };
        string[][] models = [
            ["gpt-6-astra", "gpt-5.5", "gpt-5-mini"],
            ["glm-4.5-air", "Qwen3-Coder", "DeepSeek-V3"],
            ["Claude Opus 4", "Claude Sonnet 4", "Claude Haiku 4.5"]
        ];
        var profiles = accounts.Select((name, i) =>
            Stack(false, 22,
                Group("Account",
                    Row("Profile name", "", new TextBox { Text = name.Split(" · ")[1], Width = 220, Background = Ink(Deep) }),
                    Row("Authentication", "Sample connection", Label(i == 0 ? "ChatGPT sign-in" : "API key  ••••", Lime))),
                Group("Model quality",
                    Row("Premium", "", Choice(0, models[i])),
                    Row("Standard", "", Choice(1, models[i])),
                    Row("Light", "", Choice(2, models[i]))))).ToArray();
        void Display(int selected)
        {
            list.Children.Clear();
            for (int n = 0; n < accounts.Length; n++)
            {
                int id = n;
                var b = ActionButton(accounts[n], () => Display(id), n == selected ? Gold : "Chat", n == selected ? "Selected" : "Transparent");
                b.HorizontalAlignment = HorizontalAlignment.Stretch;
                b.Padding = new(12, 14);
                list.Children.Add(b);
            }
            editorHost.Child = profiles[selected];
        }
        Display(0);
        return Page("Cloud accounts", "Choose the models each account uses for Premium, Standard and Light tasks.",
            Layout("224,24,*", true, Stack(false, 10, Label("Profiles", Gold, 14), list), new Border(), editorHost),
            ActionButton("Configure task routing  →", () => GoToPage(2), Cyan));
    }

    Control RoutingPage()
    {
        string[] tiers = ["1: Primary", "2: Secondary", "3: Local"];
        string[] qualities = ["Premium", "Standard", "Light"];
        (string Task, int Tier, int Quality)[] defaults = [
            ("Chat", 0, 0), ("Compaction & recap", 1, 2), ("Default dispatch", 1, 1),
            ("Reconnaissance", 2, 2), ("Mechanical development", 2, 1), ("Investigation", 1, 1),
            ("Implementation", 1, 1), ("Review", 1, 1), ("Research", 1, 1), ("Git land", 2, 0), ("Watchdog", 2, 1)
        ];
        var taskRows = new StackPanel();
        var controls = new List<(ComboBox Tier, ComboBox Quality)>();
        Control Columns(Control name, Control tier, Control quality) =>
            Layout("*,*,14,*", true, name, tier, new Border(), quality);
        taskRows.Children.Add(new Border { Padding = new(16, 12), Child = Columns(
            Label("TASK", Muted, 11), Label("MODEL TIER", Muted, 11), Label("QUALITY", Muted, 11)) });
        foreach (var task in defaults)
        {
            var tier = Choice(task.Tier, tiers);
            var quality = Choice(task.Quality, qualities);
            controls.Add((tier, quality));
            tier.Width = quality.Width = double.NaN;
            Avalonia.Automation.AutomationProperties.SetName(tier, task.Task + " tier");
            Avalonia.Automation.AutomationProperties.SetName(quality, task.Task + " quality");
            taskRows.Children.Add(new Border { BorderBrush = Ink(Line), BorderThickness = new(0,1,0,0),
                Padding = new(16, 6), Child = Columns(Copy(task.Task, 15, "Body"), tier, quality) });
        }
        var reset = ActionButton("Reset task defaults", () =>
        {
            for (int i = 0; i < defaults.Length; i++)
            {
                controls[i].Tier.SelectedIndex = defaults[i].Tier;
                controls[i].Quality.SelectedIndex = defaults[i].Quality;
            }
        }, Cyan);
        Control Slot(int i, string name, Control field)
        {
            field.Width = double.NaN;
            return PanelBox(Stack(false, 14, Stack(true, 8, Label($"{i}:", Cyan, 16), Label(name, Lime, 16)), field), 15);
        }
        var local = ActionButton("", () => GoToPage(3), bg: Deep);
        local.HorizontalAlignment = HorizontalAlignment.Stretch;
        local.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        local.Height = 35;
        var engine = Copy(runtimePicker.SelectedItem!.ToString()!, 14, "Body");
        local.Content = Layout("*,Auto", true, engine, Label("Runtime ↗", Cyan, 12));
        runtimePicker.SelectionChanged += (_, _) => engine.Text = runtimePicker.SelectedItem?.ToString();
        var slots = Layout("*,12,*,12,*", true, Slot(1, "Primary", Choice(0, accounts)), new Border(),
            Slot(2, "Secondary", Choice(1, accounts)), new Border(), Slot(3, "Local", local));
        var secondary = Choice(0, "No redirect", "Primary", "Local");
        var localRedirect = Choice(0, "No redirect", "Primary", "Secondary");
        var redirect = Copy("Redirects apply to every task assigned to that tier.");
        void Guard(ComboBox changed)
        {
            bool cycle = secondary.SelectedIndex == 2 && localRedirect.SelectedIndex == 2;
            if (cycle) changed.SelectedIndex = 0;
            redirect.Text = cycle ? "That redirect would create a loop. Choose a different tier." : "Redirects apply to every task assigned to that tier.";
            redirect.Foreground = Ink(cycle ? "Error" : Muted);
        }
        secondary.SelectionChanged += (_, _) => Guard(secondary);
        localRedirect.SelectionChanged += (_, _) => Guard(localRedirect);
        string[] backup = ["None", ..accounts];
        return Page("Routing", "Assign an account to each tier, then choose the tier and model quality for each task.",
            slots, Stack(false, 8, Layout("*,Auto", true, Label("Task routing", Gold, 14), reset), PanelBox(taskRows, 0)),
            Group("Backup accounts", Row("Primary · first backup", "", Choice(3, backup)),
                Row("Primary · second backup", "", Choice(0, backup)), Row("Secondary backup", "", Choice(0, backup))),
            Group("Redirects", redirect, Row("Secondary", "", secondary), Row("Local", "", localRedirect)));
    }

    readonly ComboBox runtimePicker = Choice(0, "llama-server", "Ollama");
    Control RuntimePage()
    {
        var detail = new Border();
        var server = Group("llama-server", Row("Start automatically", "Launch the managed runtime when needed.", Switch(true)),
            Row("Context window", "Maximum tokens for the local model.", Choice(2, "8,192", "16,384", "32,768", "65,536")),
            Row("GPU offload", "Choose how many layers run on the GPU.", Choice(0, "Automatic", "All layers", "CPU only")));
        var ollama = Group("Ollama", Row("Server URL", "", new TextBox { Text = "http://localhost:11434", Width = 260 }));
        detail.Child = runtimePicker.SelectedIndex == 0 ? server : ollama;
        runtimePicker.SelectionChanged += (_, _) => detail.Child = runtimePicker.SelectedIndex == 0 ? server : ollama;
        return Page("Runtime", "Configure the inference engine that serves local tasks.",
            Group("Local inference", Row("Runtime", "Used by tier 3.", runtimePicker)), detail,
            Row("Model assignments", "Choose models for text, vision and embeddings.", ActionButton("Local models  →", () => GoToPage(4), Cyan)));
    }

    Control ModelsPage()
    {
        string[] text = ["Qwen3 8B", "Qwen3 4B", "Qwen3 Coder 30B"];
        return Page("Local models", "Select the local model for each workload.",
            Group("Text", Row("Most capable", "Premium tasks", Choice(2, text)), Row("Everyday", "Standard tasks", Choice(0, text)),
                Row("Fast light", "Light tasks", Choice(1, text)), Row("Fast light text", "Short text-only requests", Choice(1, text))),
            Group("Specialized", Row("Vision", "Image inspection", Choice(0, "Qwen3 VL 8B", "Qwen3 VL 4B")),
                Row("Embedding", "Semantic search", Choice(0, "Nomic Embed Text", "Qwen3 Embedding"))),
            ActionButton("Configure runtime  →", () => GoToPage(3), Cyan));
    }
}
