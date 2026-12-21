using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public sealed class RuntimeInstallTests
{
    [AvaloniaFact]
    public async Task ConfirmationIsSingleUseAndBoundToPage()
    {
        using var agent = new Fixture();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(agent, agent.Address, CancellationToken.None);
        var page = new RuntimeSettings(model);
        var window = new Window { Content = page };
        window.Show();
        try
        {
            Button Find(string label) => page.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && Equals(b.Content, label));
            static void Click(Button button) => button.RaiseEvent(new(Button.ClickEvent));
            using var lifetime = new CancellationTokenSource();
            await page.RefreshAsync(lifetime.Token);
            window.UpdateLayout();
            Click(Find("Install llama-server…"));
            Assert.Contains(page.GetVisualDescendants().OfType<TextBlock>(), b => b.Text?.Contains(agent.Address) == true);
            var stale = Find("Confirm installation");
            Click(Find("Cancel"));
            Click(Find("Install llama-server…"));
            Click(stale);
            var old = Find("Confirm installation");
            lifetime.Cancel();
            Click(old);
            Assert.Equal(0, agent.Calls);
            await page.RefreshAsync(CancellationToken.None);
            Click(Find("Install llama-server…"));
            var confirm = Find("Confirm installation");
            Click(confirm);
            Click(confirm);
            Assert.Equal(1, agent.Calls);
            Assert.Equal(1, agent.Probes);
            Assert.Contains(page.GetVisualDescendants().OfType<TextBlock>(), b => b.Text?.Contains("not ready") == true);
            agent.IsPinned = true;
            await page.RefreshAsync(CancellationToken.None);
            Assert.DoesNotContain(page.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && Equals(b.Content, "Install llama-server…"));
        }
        finally { window.Close(); }
    }

    private sealed class Fixture : IAgentSession, IGeneralConfigSession, IRuntimeProbe, IRuntimeInstaller
    {
        public string Address => "fixture:123";
        public bool IsPinned { get; set; }
        public int Calls, Probes;
        public Task<bool> InstallLlamaAsync(IProgress<int> progress, CancellationToken token)
        {
            Calls++;
            progress.Report(1);
            return Task.FromResult(true);
        }
        public Task<bool> ReadyAsync(string runtime, CancellationToken token)
        {
            Assert.Equal("llama_server", runtime);
            Probes++;
            return Task.FromResult(false);
        }
        public Task<Agent.GetConfigResponse> ReadGeneralConfigAsync(CancellationToken token) => Task.FromResult(new Agent.GetConfigResponse { OpenRuntime = "llama_server" });
        public Task<Agent.UpdateConfigResponse> UpdateGeneralConfigAsync(Agent.UpdateConfigRequest patch, CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>([]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
