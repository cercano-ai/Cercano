using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public sealed class EditableSettingsTests
{
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GeneralDevelopmentFieldsSaveAndReadBack(bool pinned)
    {
        using var agent = new Fixture { IsPinned = pinned };
        var (page, window) = await OpenAsync(agent, model => new GeneralSettings(model));
        try
        {
            T Field<T>(string name) where T : Control => page.GetVisualDescendants().OfType<T>()
                .Single(c => AutomationProperties.GetName(c) == name);
            var apply = Find(page, "Apply changes");
            Assert.False(apply.IsEnabled);
            Assert.True(Field<ToggleSwitch>("Stop agent on exit").IsEnabled);
            Field<ToggleSwitch>("Plain english").IsChecked = false;
            Field<ToggleSwitch>("Compact conversations").IsChecked = true;
            Field<NumericUpDown>("Maximum tool steps").Value = -1;
            Assert.True(apply.IsEnabled);
            Click(apply);
            Assert.Equal(new Agent.UpdateConfigRequest
            {
                CompactionEnabled = "true", ToolLoopMaxIterations = "-1", WatchdogChecks = "design-decisions,future-check"
            }, Assert.Single(agent.Patches));
            Assert.Equal(-1, Field<NumericUpDown>("Maximum tool steps").Value);
            Assert.False(Field<ToggleSwitch>("Plain english").IsChecked);
            Assert.False(apply.IsEnabled);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("saved")]
    [InlineData("pinned")]
    [InlineData("stale")]
    [InlineData("invalid")]
    [InlineData("mismatch")]
    [InlineData("ended")]
    [InlineData("old")]
    public async Task MistralSettingsSaveOnlyChangesAndReadBack(string mode)
    {
        using var lifetime = new CancellationTokenSource();
        using var agent = new Fixture { IsPinned = mode == "pinned", Persist = mode != "mismatch" };
        agent.Config.OpenRuntime = "mistralrs";
        agent.Config.MistralrsPaMemoryFraction = "0.5";
        if (mode == "old") agent.Config.SupportsLlamaSettings = false;
        var (page, window) = await OpenAsync(agent, model => new RuntimeSettings(model), lifetime.Token);
        try
        {
            var save = Find(page, "Save mistral.rs settings");
            if (mode == "old")
            {
                Assert.False(save.IsEffectivelyVisible);
                Click(save);
                Assert.Empty(agent.Patches);
                return;
            }
            TextBox Box(string name) => page.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == name);
            Assert.True(save.IsEffectivelyVisible);
            Assert.False(save.IsEnabled);
            Box("MistralMemoryFraction").Text = mode == "invalid" ? "1.5" : "";
            Box("MistralMemoryMb").Text = "2048";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.True(save.IsEnabled);
            if (mode == "stale") agent.Config.MistralrsIsq = "Q8_0";
            if (mode == "ended") lifetime.Cancel();
            Click(save);
            if (mode is "stale" or "invalid" or "ended") { Assert.Empty(agent.Patches); return; }
            Assert.Equal(new Agent.UpdateConfigRequest { MistralrsPaMemoryFraction = "-", MistralrsPaMemoryMb = "2048" },
                Assert.Single(agent.Patches));
            Assert.Equal(mode != "mismatch", page.GetVisualDescendants().OfType<TextBlock>()
                .Any(t => t.Text == "Saved mistral.rs settings."));
            Assert.False(save.IsEnabled);
        }
        finally { window.Close(); }
    }

    private static async Task<(Control Page, Window Window)> OpenAsync(Fixture agent, Func<WorkspaceViewModel, Control> create,
        CancellationToken token = default)
    {
        var model = new WorkspaceViewModel();
        await model.LoadAsync(agent, "fixture", default);
        var page = create(model);
        var window = new Window { Content = new ScrollViewer { Content = page }, Width = 900, Height = 900 };
        window.Show();
        await ((ISettingsPage)page).RefreshAsync(token);
        window.UpdateLayout();
        return (page, window);
    }

    private static Button Find(Control page, string label) =>
        page.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, label));
    private static void Click(Button button) => button.RaiseEvent(new(Button.ClickEvent));

    private sealed class Fixture : IAgentSession, IGeneralConfigSession
    {
        public bool IsPinned { get; init; }
        public bool Persist { get; init; } = true;
        public List<Agent.UpdateConfigRequest> Patches { get; } = [];
        public Agent.GetConfigResponse Config { get; } = new()
        {
            SupportsLlamaSettings = true, WatchdogMode = "strict", WatchdogEscalateAfter = "2", ToolLoopMaxIterations = 40,
            WatchdogChecks = "design-decisions,plain-english,future-check"
        };
        public Task<Agent.GetConfigResponse> ReadGeneralConfigAsync(CancellationToken token) => Task.FromResult(Config.Clone());
        public Task<Agent.UpdateConfigResponse> UpdateGeneralConfigAsync(Agent.UpdateConfigRequest patch, CancellationToken token)
        {
            Patches.Add(patch.Clone());
            if (Persist)
            {
                if (patch.CompactionEnabled != "") Config.CompactionEnabled = patch.CompactionEnabled == "true";
                if (patch.ToolLoopMaxIterations != "") Config.ToolLoopMaxIterations = int.Parse(patch.ToolLoopMaxIterations);
                if (patch.WatchdogChecks != "") Config.WatchdogChecks = patch.WatchdogChecks == "-" ? "" : patch.WatchdogChecks;
                if (patch.MistralrsPaMemoryFraction == "-") Config.MistralrsPaMemoryFraction = "";
                if (patch.MistralrsPaMemoryMb != "") Config.MistralrsPaMemoryMb = patch.MistralrsPaMemoryMb;
            }
            return Task.FromResult(new Agent.UpdateConfigResponse { Success = true });
        }
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>([]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
