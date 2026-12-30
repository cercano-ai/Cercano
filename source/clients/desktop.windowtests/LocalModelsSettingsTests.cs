using Avalonia.LogicalTree;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public sealed class LocalModelsSettingsTests
{
    [AvaloniaFact]
    public async Task InventoryIsVirtualizedAndFiltersWithoutReadingAgain()
    {
        using var agent = new Fixture();
        var response = new Agent.ListRuntimeModelsResponse { SystemRamBytes = 16L << 30 };
        response.RecommendedOpenModels.Add("everyday", "fixture");
        response.Models.Add(new Agent.RuntimeModel {
            Id = "fixture", DisplayName = "Qwen Mini", Active = true, Runtime = "ollama",
            SizeBytes = 4L << 30, KvBytesPerToken = 262144, MaxContextTokens = 8192,
            DownloadState = "downloaded", DownloadError = "private", Path = "/private/model",
            DownloadUrl = "https://private.invalid", Source = "Bearer private" });
        response.Models.Add(new Agent.RuntimeModel { DisplayName = "Bearer private", Runtime = "ollama", DownloadState = "private" });
        response.Models.Add(new Agent.RuntimeModel { DisplayName = "Hosted", Acquisition = "serve" });
        for (var i = 0; i < 500; i++)
            response.Models.Add(new Agent.RuntimeModel { DisplayName = $"Model {i}", Runtime = "llama_server" });
        agent.Result = Task.FromResult(response);
        var workspace = new WorkspaceViewModel();
        await workspace.LoadAsync(agent, agent.Address, default);
        var page = new LocalModelsSettings(workspace);
        var window = new Window { Width = 850, Height = 720, Content = new ScrollViewer { Content = page } };
        window.Show();
        try
        {
            Assert.Equal(0, agent.Reads);
            await page.RefreshAsync(default);
            window.UpdateLayout();
            var list = page.GetVisualDescendants().OfType<ListBox>().Single();
            Assert.Equal(502, list.ItemCount);
            Assert.InRange(list.GetVisualDescendants().OfType<ListBoxItem>().Count(), 1, 50);
            var text = string.Join(" ", page.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
            foreach (var label in new[] { "Qwen Mini", "Active", "Downloaded", "Recommended", "4 GiB", "5 GiB RAM", "16 GiB system RAM", "Unnamed model" })
                Assert.Contains(label, text);
            Assert.DoesNotContain("private", text);
            page.GetVisualDescendants().OfType<TextBox>().Single(t => t.IsEffectivelyVisible && t.PlaceholderText == "Search models").Text = "qWen";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, list.ItemCount);
            var runtime = page.GetVisualDescendants().OfType<ComboBox>().Single();
            runtime.SelectedItem = "llama.cpp";
            Assert.Equal(0, list.ItemCount);
            runtime.SelectedItem = "Ollama";
            Assert.Equal(1, list.ItemCount);
            Assert.Equal(1, agent.Reads);
            agent.Result = Task.FromException<Agent.ListRuntimeModelsResponse>(new IOException("private"));
            page.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Refresh")).RaiseEvent(new(Button.ClickEvent));
            window.UpdateLayout();
            Assert.Equal(2, agent.Reads);
            Assert.Equal(0, list.ItemCount);
            Assert.DoesNotContain(page.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("private") == true);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task IgnoresLateReadsAfterCancellationOrGenerationChange()
    {
        using var agent = new Fixture();
        var workspace = new WorkspaceViewModel();
        await workspace.LoadAsync(agent, agent.Address, default);
        var page = new LocalModelsSettings(workspace);
        var list = ((StackPanel)page.Content!).GetLogicalDescendants().OfType<ListBox>().Single();
        var result = new Agent.ListRuntimeModelsResponse { Models = { new Agent.RuntimeModel { DisplayName = "Late" } } };
        using var cancellation = new CancellationTokenSource();
        var pending = new TaskCompletionSource<Agent.ListRuntimeModelsResponse>();
        agent.Result = pending.Task;
        var read = page.RefreshAsync(cancellation.Token);
        cancellation.Cancel();
        Assert.True(agent.Token.IsCancellationRequested);
        pending.SetResult(result);
        await read;
        Assert.Equal(0, list.ItemCount);

        pending = new();
        agent.Result = pending.Task;
        read = page.RefreshAsync(default);
        await workspace.LoadAsync(agent, agent.Address, default);
        pending.SetResult(result);
        await read;
        Assert.Equal(0, list.ItemCount);
    }

    [AvaloniaFact]
    public async Task ViewerCannotReadInventory()
    {
        using var agent = new Fixture();
        var workspace = new WorkspaceViewModel();
        await workspace.WatchAsync(agent, default);
        await workspace.LoadAsync(agent, agent.Address, default);
        await new LocalModelsSettings(workspace).RefreshAsync(default);
        Assert.Equal(0, agent.Reads);
    }

    [AvaloniaFact]
    public async Task DeleteRequiresCurrentSelectionAndConfirmation()
    {
        using var agent = new Fixture();
        var inventory = new Agent.ListRuntimeModelsResponse();
        foreach (var state in new[] { "downloaded", "downloading", "failed", "not_downloaded" })
            inventory.Models.Add(new Agent.RuntimeModel { Id = state, Runtime = "llama_server", DisplayName = "Model " + inventory.Models.Count,
                DownloadState = state, DownloadUrl = "https://private.invalid" });
        agent.Result = Task.FromResult(inventory);
        var workspace = new WorkspaceViewModel();
        await workspace.LoadAsync(agent, agent.Address, default);
        var page = new LocalModelsSettings(workspace);
        var window = new Window { Content = page, Width = 800, Height = 900 };
        window.Show();
        try
        {
            await page.RefreshAsync(default);
            var list = page.GetVisualDescendants().OfType<ListBox>().Single();
            Button Get(string title) => page.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, title));
            void Click(string title) => Get(title).RaiseEvent(new(Button.ClickEvent));
            list.SelectedIndex = 0;
            Click("Delete…");
            Assert.Contains(page.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("Model 0 (llama.cpp) from fixture:123") == true);
            Click("Keep files");
            Click("Delete…");
            var stale = Get("Delete permanently");
            list.SelectedIndex = 1;
            stale.RaiseEvent(new(Button.ClickEvent));
            Assert.Empty(agent.Changes);
            Assert.DoesNotContain(page.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Delete…"));
            Click("Cancel download");
            list.SelectedIndex = 2;
            Click("Delete…");
            var confirm = Get("Delete permanently");
            confirm.RaiseEvent(new(Button.ClickEvent));
            confirm.RaiseEvent(new(Button.ClickEvent));
            list.SelectedIndex = 3;
            Click("Download");
            Assert.Equal(new[] { (ModelAction.Cancel, "downloading"), (ModelAction.Delete, "failed"), (ModelAction.Download, "not_downloaded") }, agent.Changes);
            Assert.Equal(4, agent.Reads);
        }
        finally { window.Close(); }
    }

    private sealed class Fixture : IAgentSession, ILocalModelsSession, IReplyViewer, IModelTransfer
    {
        public List<(ModelAction, string)> Changes { get; } = [];
        public Task<bool> TransferAsync(ModelAction action, Agent.RuntimeModel model, CancellationToken token)
        {
            Changes.Add((action, model.Id));
            return Task.FromResult(true);
        }
        public string Address => "fixture:123";
        public int Reads { get; private set; }
        public CancellationToken Token { get; private set; }
        public Task<Agent.ListRuntimeModelsResponse> Result { get; set; } = Task.FromResult(new Agent.ListRuntimeModelsResponse());
        public Task<Agent.ListRuntimeModelsResponse> ListRuntimeModelsAsync(CancellationToken token)
        {
            Reads++;
            Token = token;
            return Result;
        }
        public IAsyncEnumerable<Agent.StreamProcessResponse> Replies(CancellationToken token) => throw new IOException();
        public Task<Agent.GetConversationTurnsResponse> Snapshot(CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>([]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
