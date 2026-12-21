using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Grpc.Core;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.WindowTests;

public sealed class LocalModelTierSettingsTests
{
    [AvaloniaFact]
    public async Task SetsAndClearsVisionAndDisplaysEffectiveReadback()
    {
        using var agent = new Fixture();
        var workspace = new WorkspaceViewModel();
        await workspace.LoadAsync(agent, agent.Address, default);
        var page = new LocalModelsSettings(workspace);
        var window = new Window { Width = 800, Height = 720, Content = new ScrollViewer { Content = page } };
        window.Show();
        try
        {
            await page.RefreshAsync(default);
            window.UpdateLayout();
            page.GetVisualDescendants().OfType<ComboBox>().Single(c => c.PlaceholderText == "Open tier").SelectedIndex = 4;
            page.GetVisualDescendants().OfType<ComboBox>().Single(c => c.PlaceholderText == "Choose a downloaded model").SelectedIndex = 0;
            var set = FindButton(page, "Set model");
            Assert.True(set.IsEnabled);
            set.RaiseEvent(new(Button.ClickEvent));
            Assert.Equal("Model tier saved and verified.", Text(page).Single(t => t.StartsWith("Model tier saved")));
            Assert.Contains("Effective model: Downloaded vision", Text(page));

            FindButton(page, "Clear override").RaiseEvent(new(Button.ClickEvent));
            Assert.Contains("Effective model: Default vision", Text(page));
            Assert.Contains(Text(page), t => t.Contains("not whether an override exists"));
            Assert.Equal(new[] { "Downloaded vision", "-" }, agent.Patches.Select(p => p.ModelTierValue));
            Assert.All(agent.Patches, p => Assert.Equal("llama_server.vision", p.ModelTierKey));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task RejectsChoiceChangedDuringPreflight()
    {
        using var agent = new Fixture();
        var workspace = new WorkspaceViewModel();
        await workspace.LoadAsync(agent, agent.Address, default);
        var page = new LocalModelsSettings(workspace);
        var window = new Window { Width = 800, Height = 720, Content = new ScrollViewer { Content = page } };
        window.Show();
        try
        {
            await page.RefreshAsync(default);
            window.UpdateLayout();
            var tier = page.GetVisualDescendants().OfType<ComboBox>().Single(c => c.PlaceholderText == "Open tier");
            tier.SelectedIndex = 4;
            var model = page.GetVisualDescendants().OfType<ComboBox>().Single(c => c.PlaceholderText == "Choose a downloaded model");
            model.SelectedIndex = 0;
            var set = FindButton(page, "Set model");
            Assert.True(set.IsEnabled);
            agent.OnConfigRead = () => tier.SelectedIndex = 0;
            set.RaiseEvent(new(Button.ClickEvent));
            Assert.Equal(2, agent.ConfigReads);
            Assert.Empty(agent.Patches);
            Assert.Contains(Text(page), t => t.Contains("Refresh and choose again"));
            Assert.False(FindButton(page, "Clear override").IsEnabled);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("old agent")]
    [InlineData("pinned")]
    [InlineData("viewer")]
    public async Task DoesNotWriteOutsideEditableScope(string mode)
    {
        using var agent = new Fixture { IsPinned = mode == "pinned", OldAgent = mode == "old agent" };
        var workspace = new WorkspaceViewModel();
        if (mode == "viewer") await workspace.WatchAsync(agent, default);
        await workspace.LoadAsync(agent, agent.Address, default);
        var page = new LocalModelsSettings(workspace);
        var window = new Window { Width = 800, Height = 720, Content = new ScrollViewer { Content = page } };
        window.Show();
        try
        {
            await page.RefreshAsync(default);
            window.UpdateLayout();
            Assert.Equal(mode == "viewer" ? 0 : 1, page.GetVisualDescendants().OfType<ListBox>().Single().ItemCount);
            if (mode == "viewer")
            {
                Assert.Equal(0, agent.ConfigReads);
                Assert.DoesNotContain(page.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Clear override"));
            }
            else if (agent.OldAgent)
            {
                Assert.Contains(Text(page), t => t.StartsWith("Could not read model tiers"));
                Assert.DoesNotContain(page.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Clear override"));
            }
            else
            {
                var clear = FindButton(page, "Clear override");
                Assert.Equal(!agent.IsPinned, clear.IsEnabled);
                clear.RaiseEvent(new(Button.ClickEvent));
            }
            Assert.Empty(agent.Patches);
        }
        finally { window.Close(); }
    }

    private static Button FindButton(LocalModelsSettings page, string label) =>
        page.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, label));

    private static IEnumerable<string> Text(LocalModelsSettings page) =>
        page.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? "");

    private sealed class Fixture : IAgentSession, ILocalModelsSession, IGeneralConfigSession, IReplyViewer
    {
        public string Address => "fixture:123";
        public bool IsPinned { get; init; }
        public bool OldAgent { get; init; }
        private string vision = "Current vision";
        public List<Wire.UpdateConfigRequest> Patches { get; } = [];
        public Task<Wire.ListRuntimeModelsResponse> ListRuntimeModelsAsync(CancellationToken token) =>
            Task.FromResult(new Wire.ListRuntimeModelsResponse { Models = { new Wire.RuntimeModel {
                Id = "fixture-vision", DisplayName = "Downloaded vision", Runtime = "llama_server", DownloadState = "downloaded" } } });
        public int ConfigReads { get; private set; }
        public Action? OnConfigRead { get; set; }
        public Task<Wire.GetConfigResponse> ReadGeneralConfigAsync(CancellationToken token)
        {
            ConfigReads++;
            OnConfigRead?.Invoke();
            return OldAgent
                ? Task.FromException<Wire.GetConfigResponse>(new RpcException(new Status(StatusCode.Unimplemented, "fixture")))
                : Task.FromResult(new Wire.GetConfigResponse { OpenRuntime = "llama_server", ModelTiers = { { "llama_server.vision", vision } } });
        }
        public Task<Wire.UpdateConfigResponse> UpdateGeneralConfigAsync(Wire.UpdateConfigRequest patch, CancellationToken token)
        {
            Patches.Add(patch.Clone());
            vision = patch.ModelTierValue == "-" ? "Default vision" : patch.ModelTierValue;
            return Task.FromResult(new Wire.UpdateConfigResponse { Success = true });
        }
        public IAsyncEnumerable<Wire.StreamProcessResponse> Replies(CancellationToken token) => throw new IOException();
        public Task<Wire.GetConversationTurnsResponse> Snapshot(CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>([]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
