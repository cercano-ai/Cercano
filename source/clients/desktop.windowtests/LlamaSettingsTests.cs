using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public sealed class LlamaSettingsTests
{
    [AvaloniaTheory]
    [InlineData("old")]
    [InlineData("pinned")]
    [InlineData("stale")]
    [InlineData("unrelated")]
    [InlineData("failed")]
    [InlineData("mismatch")]
    [InlineData("both")]
    public async Task SavesOnlyChangedFieldsAndChecksReadback(string mode)
    {
        using var agent = new Fixture(mode);
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(agent, "fixture", CancellationToken.None);
        var page = new RuntimeSettings(vm);
        var window = new Window { Content = page };
        window.Show();
        try
        {
            await page.RefreshAsync(CancellationToken.None);
            window.UpdateLayout();
            ComboBox Picker(string name) => page.GetVisualDescendants().OfType<ComboBox>().Single(c => c.Name == name);
            var size = Picker("LlamaContextSize");
            var gpu = Picker("LlamaGpuLayers");
            var save = page.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Save llama-server settings"));
            Assert.False(save.IsEnabled);
            if (mode is "old" or "pinned")
            {
                Assert.False(size.IsEffectivelyEnabled);
                Assert.False(gpu.IsEffectivelyEnabled);
                save.RaiseEvent(new(Button.ClickEvent));
                Assert.Empty(agent.Writes);
                return;
            }
            Assert.Equal("12", gpu.SelectedItem?.ToString());
            size.SelectedIndex = 3;
            if (mode == "both") gpu.SelectedIndex = 2;
            agent.Config.LlamaGpuLayers = mode == "unrelated" ? "all" : "12";
            if (mode == "stale") agent.Config.LlamaContextSize = "8192";
            Assert.True(save.IsEnabled);
            save.RaiseEvent(new(Button.ClickEvent));
            save.RaiseEvent(new(Button.ClickEvent));
            if (mode == "stale") Assert.Empty(agent.Writes);
            else Assert.Equal(new Agent.UpdateConfigRequest { LlamaContextSize = "32768", LlamaGpuLayers = mode == "both" ? "0" : "" }, Assert.Single(agent.Writes));
            var saved = page.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.StartsWith("Saved llama-server") == true);
            Assert.Equal(mode is "unrelated" or "both", saved);
            if (mode == "unrelated") Assert.Equal("All layers", gpu.SelectedItem?.ToString());
        }
        finally { window.Close(); }
    }

    private sealed class Fixture(string mode) : IAgentSession, IGeneralConfigSession
    {
        public bool IsPinned => mode == "pinned";
        public Agent.GetConfigResponse Config { get; } = new() { OpenRuntime = "llama_server", SupportsLlamaSettings = mode != "old", LlamaContextSize = "auto", LlamaGpuLayers = "12" };
        public List<Agent.UpdateConfigRequest> Writes { get; } = [];
        public Task<Agent.GetConfigResponse> ReadGeneralConfigAsync(CancellationToken token) => Task.FromResult(Config.Clone());
        public Task<Agent.UpdateConfigResponse> UpdateGeneralConfigAsync(Agent.UpdateConfigRequest patch, CancellationToken token)
        {
            Writes.Add(patch);
            if (mode is not ("failed" or "mismatch")) Config.LlamaContextSize = patch.LlamaContextSize;
            if (patch.LlamaGpuLayers != "") Config.LlamaGpuLayers = patch.LlamaGpuLayers;
            return Task.FromResult(new Agent.UpdateConfigResponse { Success = mode != "failed" });
        }
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>([]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
