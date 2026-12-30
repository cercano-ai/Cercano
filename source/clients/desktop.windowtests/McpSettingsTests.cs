using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public sealed class McpSettingsTests
{
    [AvaloniaFact]
    public async Task OnlyCurrentConfirmedCommandCanCreate()
    {
        using var agent = new Fixture();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(agent, agent.Address, CancellationToken.None);
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            Button Find(string label) => window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, label));
            window.FindControl<Button>("SettingsButton")!.RaiseEvent(new(Button.ClickEvent));
            window.UpdateLayout();
            Find("MCP").RaiseEvent(new(Button.ClickEvent));
            window.UpdateLayout();
            TextBox Field(string hint) => window.GetVisualDescendants().OfType<TextBox>().Single(b => b.PlaceholderText == hint);
            var name = Field("Server name");
            name.Text = "existing";
            Field("Executable on the agent").Text = "fixture";
            Field("Arguments, one per line").Text = "--dir\nfolder with spaces";
            var review = Find("Review server");
            review.Command!.Execute(null);
            var confirm = Find("Save and start");
            Assert.False(confirm.IsVisible);
            name.Text = "new";
            review.Command!.Execute(null);
            var stale = confirm.Command!;
            window.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && Equals(b.Content, "Cancel")).Command!.Execute(null);
            review.Command!.Execute(null);
            stale.Execute(null);
            Assert.Empty(agent.Requests);
            var current = confirm.Command!;
            current.Execute(null);
            current.Execute(null);
            var request = Assert.Single(agent.Requests);
            Assert.Equal("new", request.Name);
            Assert.Equal(new[] { "--dir", "folder with spaces" }, request.Args.ToArray());
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("name is in use") == true);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task RestartAndRemoveRequireFreshReview()
    {
        using var agent = new Fixture();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(agent, agent.Address, CancellationToken.None);
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            Button Find(string label)
            {
                window.UpdateLayout();
                return window.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && Equals(b.Content, label));
            }
            window.FindControl<Button>("SettingsButton")!.RaiseEvent(new(Button.ClickEvent));
            Find("MCP").RaiseEvent(new(Button.ClickEvent));
            Find("Remove").Command!.Execute(null);
            var stale = Find("Confirm Remove").Command!;
            Find("Cancel").Command!.Execute(null);
            Find("Restart").Command!.Execute(null);
            stale.Execute(null);
            Assert.Empty(agent.Changes);
            var restart = Find("Confirm Restart").Command!;
            restart.Execute(null);
            restart.Execute(null);
            Assert.Equal(("original", McpAction.Restart), Assert.Single(agent.Changes));
            Find("Remove").Command!.Execute(null);
            Find("Confirm Remove").Command!.Execute(null);
            Assert.Equal(2, agent.Changes.Count);
            Assert.Equal(("replacement", McpAction.Remove), agent.Changes[1]);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task ToggleShowsSavedStateAndChangesOnlyAfterReview()
    {
        using var agent = new Fixture { Enabled = true };
        var model = new WorkspaceViewModel();
        await model.LoadAsync(agent, agent.Address, CancellationToken.None);
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            Button Find(string label)
            {
                window.UpdateLayout();
                return window.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && Equals(b.Content, label));
            }
            ToggleSwitch Toggle()
            {
                window.UpdateLayout();
                return window.GetVisualDescendants().OfType<ToggleSwitch>().Single(t => t.IsEffectivelyVisible &&
                    AutomationProperties.GetName(t) == "Enable existing");
            }
            bool Shows(string text)
            {
                window.UpdateLayout();
                return window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text?.Contains(text) == true);
            }
            window.FindControl<Button>("SettingsButton")!.RaiseEvent(new(Button.ClickEvent));
            Find("MCP").RaiseEvent(new(Button.ClickEvent));
            Assert.True(Shows("stdio  ·  3 tools"));

            Toggle().IsChecked = false;
            Assert.True(Toggle().IsChecked);
            Assert.False(Toggle().IsEffectivelyEnabled);
            var stale = Find("Confirm Disable").Command!;
            Find("Cancel").Command!.Execute(null);
            stale.Execute(null);
            Assert.Empty(agent.Changes);

            Toggle().IsChecked = false;
            Find("Confirm Disable").Command!.Execute(null);
            Assert.False(Toggle().IsChecked);
            Assert.True(Shows("Server disabled."));
            Assert.True(Shows("○ Disabled"));
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && Equals(b.Content, "Restart"));

            Toggle().IsChecked = true;
            Assert.False(Toggle().IsChecked);
            Assert.True(Shows("runs the saved command now"));
            Find("Confirm Enable").Command!.Execute(null);
            Assert.True(Toggle().IsChecked);
            Assert.Equal([McpAction.Disable, McpAction.Enable], agent.Changes.Select(c => c.Item2));

            // The page shows the agent's state, not the requested one.
            agent.Refuse = true;
            Toggle().IsChecked = false;
            Find("Confirm Disable").Command!.Execute(null);
            Assert.True(Toggle().IsChecked);
            Assert.True(Shows("Disable not confirmed"));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task OlderAgentHasNoToggle()
    {
        using var agent = new Fixture();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(agent, agent.Address, CancellationToken.None);
        var page = new McpSettings(model);
        await page.RefreshAsync(CancellationToken.None);
        var window = new Window { Content = page };
        window.Show();
        try
        {
            window.UpdateLayout();
            Assert.Empty(window.GetVisualDescendants().OfType<ToggleSwitch>());
        }
        finally { window.Close(); }
    }

    private sealed class Fixture : IMcpSession, IAgentSession
    {
        public bool? Enabled { get; set; }
        public bool Refuse { get; set; }
        public List<(string, McpAction)> Changes { get; } = [];
        public Task<McpOutcome> ChangeServerAsync(McpEntry entry, McpAction action, CancellationToken token)
        {
            Changes.Add((entry.RegistrationId, action));
            if (!Refuse && (action is McpAction.Enable or McpAction.Disable))
            {
                Enabled = action == McpAction.Enable;
                return Task.FromResult(McpOutcome.Changed);
            }
            return Task.FromResult(McpOutcome.Unknown);
        }
        public string Address => "fixture:123";
        public List<Agent.AddMcpServerRequest> Requests { get; } = [];
        public Task<IReadOnlyList<McpEntry>> ListServersAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<McpEntry>>([new("existing", "ready", 3, Changes.Count == 0 ? "original" : "replacement",
                Enabled, Enabled == null ? "" : "stdio")]);
        public Task<McpOutcome> CreateServerAsync(Agent.AddMcpServerRequest request, CancellationToken token)
        {
            Requests.Add(request);
            return Task.FromResult(McpOutcome.Duplicate);
        }
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>([]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
