using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// The reference is desktop.study/Settings.cs and docs/features/desktop/settings/*.png.
public sealed class SettingsDesignTests
{
    [AvaloniaTheory]
    [InlineData("General")]
    [InlineData("Cloud accounts")]
    [InlineData("Routing")]
    [InlineData("Runtime")]
    [InlineData("Local models")]
    [InlineData("MCP")]
    [InlineData("Appearance")]
    [InlineData("Token metrics")]
    [InlineData("Context")]
    public void EveryPageUsesTheCenteredStudyColumn(string name)
    {
        var window = Open(name, 1440);
        try
        {
            var host = window.FindControl<Grid>("PageHost")!;
            var page = VisiblePage(window);
            var left = page.TranslatePoint(default, host)!.Value.X;
            Assert.Equal(940, page.Bounds.Width, 1); // 1020 less 40 of padding on each side.
            Assert.InRange(left - (host.Bounds.Width - 940) / 2, -1, 1); // Layout rounds to whole pixels.
            Assert.Equal(32, page.TranslatePoint(default, host)!.Value.Y, 1);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("General")]
    [InlineData("Cloud accounts")]
    [InlineData("Routing")]
    [InlineData("Runtime")]
    [InlineData("Local models")]
    [InlineData("MCP")]
    [InlineData("Appearance")]
    [InlineData("Token metrics")]
    [InlineData("Context")]
    public void OwnedPagesHaveTheStudyTitle(string name)
    {
        var window = Open(name, 1440);
        try
        {
            var title = Assert.Single(VisiblePage(window).GetVisualDescendants().OfType<TextBlock>(),
                text => text.IsEffectivelyVisible && text.Text == name && AutomationProperties.GetHeadingLevel(text) == 1);
            Assert.Equal(29, title.FontSize);
            Assert.Equal(FontWeight.SemiBold, title.FontWeight);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("Cloud accounts", "Profiles", "Account", "Models", "Add account")]
    [InlineData("MCP", "Servers")]
    [InlineData("Appearance", "Theme", "Composer", "Live preview", "Theme colors")]
    [InlineData("Token metrics", "By model", "By source")]
    [InlineData("Context", "Desktop workspace", "Context composition", "Compaction")]
    public async Task SectionHeadingsAreGoldMonospaceInBothThemes(string name, params string[] headings)
    {
        using var agent = new Fixture();
        var window = Open(name, 1440, await Load(agent));
        try
        {
            foreach (var (theme, gold) in new[] { ("cr4k3r_j4x", "#FFB84D"), ("daylight", "#7A4E0A") })
            {
                Palette.Apply(window, theme);
                window.UpdateLayout();
                foreach (var text in headings)
                {
                    var heading = Assert.Single(Texts(window), block => block.Text == text);
                    Assert.Equal(14, heading.FontSize);
                    Assert.Contains("Menlo", heading.FontFamily.ToString());
                    Assert.Equal(Color.Parse(gold), Assert.IsAssignableFrom<ISolidColorBrush>(heading.Foreground).Color);
                    Assert.Equal(2, AutomationProperties.GetHeadingLevel(heading));
                }
                Capture(window, name.ToLowerInvariant().Replace(' ', '-') + (theme == "daylight" ? "-daylight" : ""));
            }
        }
        finally { window.Close(); }
    }

    // Agent-backed pages need a configuration fixture; headings follow the study sections.
    [AvaloniaTheory]
    [InlineData("General", "llama_server", "Tool approvals", "Agent", "Watchdog", "Watchdog checks", "Agent loop",
        "Context management", "Data retention")]
    [InlineData("Routing", "llama_server", "Task routing", "Backup accounts · tried in order", "Redirects")]
    [InlineData("Runtime", "llama_server", "Local inference", "llama-server")]
    [InlineData("Runtime", "ollama", "Local inference", "Ollama")]
    [InlineData("Runtime", "mistralrs", "Local inference", "mistral.rs")]
    [InlineData("Local models", "llama_server", "Inventory", "Open model tiers")]
    public async Task AgentPageHeadingsAreGoldMonospaceInBothThemes(string name, string runtime, params string[] headings)
    {
        using var agent = new ConfigFixture { Runtime = runtime };
        var window = Open(name, 1440, await Load(agent, agent.Address));
        try
        {
            Settle(window);
            foreach (var (theme, gold) in new[] { ("cr4k3r_j4x", "#FFB84D"), ("daylight", "#7A4E0A") })
            {
                Palette.Apply(window, theme);
                window.UpdateLayout();
                foreach (var text in headings)
                {
                    var heading = Assert.Single(Texts(window), block => block.Text == text);
                    Assert.Equal(14, heading.FontSize);
                    Assert.Contains("Menlo", heading.FontFamily.ToString());
                    Assert.Equal(Color.Parse(gold), Assert.IsAssignableFrom<ISolidColorBrush>(heading.Foreground).Color);
                    Assert.Equal(2, AutomationProperties.GetHeadingLevel(heading));
                }
                var stem = name.ToLowerInvariant().Replace(' ', '-') + (name == "Runtime" && runtime != "llama_server" ? "-" + runtime : "");
                Capture(window, stem + (theme == "daylight" ? "-daylight" : ""));
            }
        }
        finally { window.Close(); }
    }

    // Runtime and Local models link to each other as in the study.
    [AvaloniaFact]
    public async Task RuntimeAndLocalModelsLinkToEachOther()
    {
        using var agent = new ConfigFixture();
        var window = Open("Routing", 1440, await Load(agent, agent.Address));
        var title = window.FindControl<TextBlock>("SettingsTitle")!;
        try
        {
            Settle(window);
            Click(window, Buttons(window).Single(button => AutomationProperties.GetName(button) == "Configure local runtime"));
            Assert.Equal("Settings  /  Runtime", title.Text);
            Settle(window);
            Click(window, Buttons(window).Single(button => Equals(button.Content, "Local models  →")));
            Assert.Equal("Settings  /  Local models", title.Text);
            Settle(window);
            Click(window, Buttons(window).Single(button => Equals(button.Content, "Configure runtime  →")));
            Assert.Equal("Settings  /  Runtime", title.Text);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("Cloud accounts")]
    [InlineData("MCP")]
    [InlineData("Appearance")]
    [InlineData("Token metrics")]
    [InlineData("Context")]
    [InlineData("General")]
    [InlineData("Routing")]
    [InlineData("Runtime")]
    [InlineData("Local models")]
    public async Task ControlsStayInsideThePageAtTheMinimumWidth(string name)
    {
        using var agent = new Fixture();
        using var config = new ConfigFixture();
        var agentPage = name is "General" or "Routing" or "Runtime" or "Local models";
        var window = Open(name, PaneLayout.MinimumWindowWidth, agentPage ? await Load(config, config.Address) : await Load(agent));
        try
        {
            Settle(window);
            var page = VisiblePage(window);
            Capture(window, name.ToLowerInvariant().Replace(' ', '-') + "-narrow");
            Assert.All(page.GetVisualDescendants().OfType<Control>().Where(control => control.IsEffectivelyVisible &&
                control is Button or ComboBox or TextBox or Slider or ToggleSwitch or NumericUpDown), control =>
            {
                var left = control.TranslatePoint(default, page)!.Value.X;
                Assert.True(left >= -0.5 && left + control.Bounds.Width <= page.Bounds.Width + 0.5,
                    $"{control.GetType().Name} {AutomationProperties.GetName(control)} spans {left} to {left + control.Bounds.Width}");
            });
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void AppearancePreviewFollowsFontSizeAndTheme()
    {
        var window = Open("Appearance", 1440);
        try
        {
            var page = VisiblePage(window);
            var sample = Assert.Single(page.GetVisualDescendants().OfType<TextBlock>(), text => text.Name == "ComposerSample");
            var size = Assert.Single(page.GetVisualDescendants().OfType<Slider>());
            Assert.Equal("Font size", AutomationProperties.GetName(size));
            size.Value = 21;
            Assert.Equal(21, sample.FontSize);
            Assert.Contains(Texts(window), text => text.Text == "21 px");
            page.GetVisualDescendants().OfType<ComboBox>()
                .Single(box => AutomationProperties.GetName(box) == "Color scheme").SelectedItem = "daylight";
            Assert.Equal(Color.Parse("#3B3020"), Assert.IsAssignableFrom<ISolidColorBrush>(sample.Foreground).Color);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task McpServersAreCardsAndTheFormOpensOnRequest()
    {
        using var agent = new Fixture();
        var window = Open("MCP", 1440, await Load(agent));
        try
        {
            var server = Assert.Single(Texts(window), text => text.Text == "files");
            Assert.Contains(server.GetVisualAncestors().OfType<Border>(), card => card.CornerRadius == new CornerRadius(7));
            Assert.Contains(Texts(window), text => text.Text == "● Ready");
            Assert.Contains(Texts(window), text => text.Text == "● Failed");
            Assert.Contains(Texts(window), text => text.Text == "○ Disabled");
            Assert.Contains(Texts(window), text => text.Text == "stdio  ·  1 tool");
            Assert.Contains(Buttons(window), button => AutomationProperties.GetName(button) == "Remove files");
            Assert.DoesNotContain(Buttons(window), button => Equals(button.Content, "Review server"));
            Click(window, Buttons(window).Single(button => Equals(button.Content, "+ Add server")));
            Assert.Contains(Buttons(window), button => Equals(button.Content, "Review server"));
            Click(window, Buttons(window).Single(button => Equals(button.Content, "Hide form")));
            Assert.DoesNotContain(Buttons(window), button => Equals(button.Content, "Review server"));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task ChangingCloudProfileDiscardsTheKeyAndSwitchesActions()
    {
        using var agent = new Fixture();
        var window = Open("Cloud accounts", 1440, await Load(agent));
        try
        {
            var profiles = VisiblePage(window).GetVisualDescendants().OfType<RadioButton>().ToArray();
            Assert.Equal([false, true], profiles.Select(profile => profile.IsChecked == true));
            Assert.DoesNotContain(Buttons(window), button => Equals(button.Content, "Set active"));
            Click(window, Buttons(window).Single(button => Equals(button.Content, "Set API key…")));
            var key = Assert.Single(VisiblePage(window).GetVisualDescendants().OfType<TextBox>(),
                box => box.IsEffectivelyVisible && box.PlaceholderText == "New API key");
            key.Text = "fixture-key";
            profiles[0].IsChecked = true;
            window.UpdateLayout();
            Assert.True(string.IsNullOrEmpty(key.Text));
            Assert.DoesNotContain(VisiblePage(window).GetVisualDescendants().OfType<TextBox>(),
                box => box.IsEffectivelyVisible && box.PlaceholderText == "New API key");
            Assert.False(profiles[1].IsChecked);
            Click(window, Buttons(window).Single(button => Equals(button.Content, "Set active")));
            Assert.Equal("personal", Assert.Single(agent.Activated));
            Click(window, Buttons(window).Single(button => Equals(button.Content, "Configure task routing  →")));
            Assert.Equal("Settings  /  Routing", window.FindControl<TextBlock>("SettingsTitle")!.Text);
        }
        finally { window.Close(); }
    }

    private static Task<WorkspaceViewModel> Load(Fixture agent) => Load(agent, agent.Address);

    private static async Task<WorkspaceViewModel> Load(IAgentSession agent, string address)
    {
        var model = new WorkspaceViewModel();
        await model.LoadAsync(agent, address, default);
        model.Selected = model.Chats.Single();
        await model.HistoryLoaded;
        return model;
    }

    // Lets agent reads that the page started on open complete before asserting.
    private static void Settle(MainWindow window)
    {
        for (var i = 0; i < 5; i++)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
    }

    private static MainWindow Open(string name, double width, WorkspaceViewModel? model = null)
    {
        var window = new MainWindow { Width = width, Height = 860, DataContext = model ?? new WorkspaceViewModel() };
        window.Show();
        Click(window, window.FindControl<Button>("SettingsButton")!);
        Click(window, window.FindControl<StackPanel>("SettingsMenu")!.Children.OfType<Button>()
            .Single(button => Equals(button.Content, name)));
        return window;
    }

    private static UserControl VisiblePage(MainWindow window) => Assert.Single(
        window.FindControl<Grid>("PageHost")!.GetVisualDescendants().OfType<UserControl>(),
        page => page is ISettingsPage && page.IsEffectivelyVisible);

    private static void Click(MainWindow window, Button button)
    {
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        window.UpdateLayout();
    }

    private static IEnumerable<TextBlock> Texts(MainWindow window) =>
        VisiblePage(window).GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible);

    private static IEnumerable<Button> Buttons(MainWindow window) =>
        VisiblePage(window).GetVisualDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible);

    // Optional populated renders for comparison with docs/features/desktop/settings.
    private static void Capture(MainWindow window, string name)
    {
        if (!VisualCaptureTests.CaptureEnabled) return;
        var folder = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "visual", "settings-populated"));
        Directory.CreateDirectory(folder);
        using var frame = window.CaptureRenderedFrame();
        frame!.Save(Path.Combine(folder, name + ".png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
    }

    private sealed class Fixture : IAgentSession, IMcpSession, IUsageSession, ICloudLoginSession, ICloudInventory,
        ICloudRemoval, ICloudActivation, ICloudModelCatalogSession
    {
        public List<string> Activated { get; } = [];
        public string Address => "fixture:123";
        public bool CanLogin => true;
        public Task<IReadOnlyList<CloudAccount>> AccountsAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<CloudAccount>>([new("personal", "openai", false, true), new("work", "anthropic", true, true)]);
        public Task<bool> ActivateAsync(string name, CancellationToken token) { Activated.Add(name); return Task.FromResult(true); }
        public Task<bool> RemoveAccountAsync(string name, CancellationToken token) => throw new NotSupportedException();
        public Task<CloudModelCatalogResult> ModelsAsync(string profile, CancellationToken token) => throw new NotSupportedException();
        public IAsyncEnumerable<LoginStep> LoginAsync(bool claude, string profile, bool setActive, CancellationToken token) => throw new NotSupportedException();
        public Task<bool> SubmitCodeAsync(string id, string code, CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<McpEntry>> ListServersAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<McpEntry>>([new("files", "ready", 1, "a", true, "stdio"), new("docs", "failed", 0, "b", true, "stdio"), new("paused", "disabled", 0, "c", false, "stdio"), new("legacy", "warming", 4)]);
        public Task<McpOutcome> ChangeServerAsync(McpEntry entry, McpAction action, CancellationToken token) => throw new NotSupportedException();
        public Task<McpOutcome> CreateServerAsync(Agent.AddMcpServerRequest request, CancellationToken token) => throw new NotSupportedException();
        private static Agent.TokenMetricTotals Totals(long input, long output) => new()
        {
            Records = 4, Input = new() { Tokens = input, KnownRecords = 4 }, Output = new() { Tokens = output, KnownRecords = 4 }
        };
        public Task<Agent.GetTokenMetricsResponse> ReadTokenMetricsAsync(string preset, CancellationToken token) =>
            Task.FromResult(new Agent.GetTokenMetricsResponse
            {
                Totals = Totals(1176000, 224000),
                Breakdowns =
                {
                    new Agent.TokenMetricBreakdown { Dimension = "model", Value = "large", Totals = Totals(700000, 112000) },
                    new Agent.TokenMetricBreakdown { Dimension = "model", Value = "small", Totals = Totals(476000, 112000) },
                    new Agent.TokenMetricBreakdown { Dimension = "source", Value = "chat", Totals = Totals(1176000, 224000) }
                }
            });
        public Task<Agent.GetContextUsageResponse> ReadContextUsageAsync(string id, CancellationToken token) =>
            Task.FromResult(new Agent.GetContextUsageResponse
            {
                UsageSource = "live", EstimatedRequestTokens = 27800, ContextWindowKnown = true, ModelMax = 128000,
                MessageTokens = 20800, SystemTokens = 4800, ToolSchemaTokens = 2200, RawTokens = 41200
            });
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("c1", "Desktop workspace", "Project", "")]);
        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            await Task.CompletedTask;
            yield return new(false, []);
        }
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }

    // A populated agent for General, Routing, Runtime and Local models. Writes are refused.
    private sealed class ConfigFixture : IAgentSession, IGeneralConfigSession, IRoutingSession, IApprovalSession,
        ILocalModelsSession, IOllamaEndpoint
    {
        public string Runtime { get; init; } = "llama_server";
        public string Address => "fixture:123";
        public bool IsPinned => false;
        public Task<Agent.GetConfigResponse> ReadGeneralConfigAsync(CancellationToken token) => Task.FromResult(new Agent.GetConfigResponse
        {
            SupportsLlamaSettings = true, OpenRuntime = Runtime, LlamaContextSize = "32768", LlamaGpuLayers = "auto",
            MistralrsPagedAttn = "auto", MistralrsPaMemoryFraction = "0.9", OllamaUrl = "http://localhost:11434",
            WatchdogEnabled = true, WatchdogMode = "challenge-and-justify", WatchdogEscalateAfter = "3", ToolLoopMaxIterations = 40,
            WatchdogChecks = "design-decisions,plain-english", CompactionEnabled = true, Port = "8080"
        });
        public Task<Agent.UpdateConfigResponse> UpdateGeneralConfigAsync(Agent.UpdateConfigRequest patch, CancellationToken token) =>
            throw new NotSupportedException();
        public Task<Agent.RoutingSnapshot> ReadRoutesAsync(CancellationToken token) => Task.FromResult(new Agent.RoutingSnapshot
        {
            Assignments = new() { Primary = "personal", Secondary = "work", PrimaryBackups = { "studio" } },
            Profiles = { new Agent.CloudProfileInfo { Name = "personal" }, new Agent.CloudProfileInfo { Name = "work" },
                new Agent.CloudProfileInfo { Name = "studio" } }
        });
        public Task<string> SaveRoutesAsync(Agent.RoutingAssignments expected, Agent.RoutingAssignments draft, CancellationToken token) =>
            throw new NotSupportedException();
        public Task<string> ReadApprovalAsync(CancellationToken token) => Task.FromResult("strict");
        public Task<bool> WriteApprovalAsync(string mode, CancellationToken token) => throw new NotSupportedException();
        public Task<Agent.ListRuntimeModelsResponse> ListRuntimeModelsAsync(CancellationToken token) =>
            Task.FromResult(new Agent.ListRuntimeModelsResponse
            {
                SystemRamBytes = 68719476736,
                Models =
                {
                    new Agent.RuntimeModel { Id = "qwen3-8b", DisplayName = "Qwen3 8B", Runtime = "llama_server", Active = true,
                        DownloadState = "downloaded", SizeBytes = 5368709120 },
                    new Agent.RuntimeModel { Id = "qwen3-4b", DisplayName = "Qwen3 4B", Runtime = "llama_server",
                        DownloadState = "not_downloaded", SizeBytes = 2684354560 }
                }
            });
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("c1", "Desktop workspace", "Project", "")]);
        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            await Task.CompletedTask;
            yield return new(false, []);
        }
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
