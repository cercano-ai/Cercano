// Fixture tests for the internal ProcessingModeSettings(WorkspaceViewModel) : UserControl page.
// Contract pinned here:
//   - public Task RefreshAsync(CancellationToken) reads the agent config; the initial read never writes.
//   - One ComboBox whose items are, in order:
//       Cloud | Cloud + local helpers | Local + cloud fallback | Local only
//     mapped to the agent config LocusMode values:
//       cloud_only | cloud_primary | open_primary | open_only
//   - Buttons "Review change" / "Confirm change" / "Cancel": Review arms a single-use confirmation
//     for the selected mode; Confirm writes a sparse UpdateConfigRequest patch (LocusMode only) and
//     reads it back; Cancel and any stale/expired Confirm write nothing.
//   - Pinned sessions are read-only: the ComboBox is disabled and review is not offered.

using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public sealed class ProcessingModeTests
{
    private static readonly string[] Labels =
    [
        "Cloud",
        "Cloud + local helpers",
        "Local + cloud fallback",
        "Local only"
    ];

    private static readonly string[] Modes = ["cloud_only", "cloud_primary", "open_primary", "open_only"];

    [AvaloniaTheory]
    [InlineData("cloud_only", 1)] // Cloud -> Cloud + local helpers
    [InlineData("cloud_primary", 2)] // Cloud + local helpers -> Local + cloud fallback
    [InlineData("open_primary", 3)] // Local + cloud fallback -> Local only
    [InlineData("open_only", 0)] // Local only -> Cloud
    public async Task ConfirmWritesSparsePatchAndReadsBack(string initial, int target)
    {
        using var agent = new Fixture(initial);
        var model = new WorkspaceViewModel();
        await model.LoadAsync(agent, agent.Address, CancellationToken.None);
        var page = new ProcessingModeSettings(model);
        var window = new Window { Content = page };
        window.Show();
        try
        {
            using var lifetime = new CancellationTokenSource();
            await page.RefreshAsync(lifetime.Token);
            window.UpdateLayout();

            var combo = page.GetVisualDescendants().OfType<ComboBox>().Single();
            Assert.Equal(Labels, combo.Items.OfType<object>().Select(ItemText));
            Assert.Equal(Labels[Array.IndexOf(Modes, initial)], ItemText(combo.SelectedItem));
            Assert.Empty(agent.Patches); // the initial read never writes

            combo.SelectedIndex = target;
            window.UpdateLayout();
            Click(Find(page, "Review change"));
            var confirm = Find(page, "Confirm change");
            Assert.NotNull(TryFind(page, "Cancel"));
            Click(confirm);

            var expected = new Agent.UpdateConfigRequest { LocusMode = Modes[target] };
            Assert.Equal(expected, Assert.Single(agent.Patches)); // sparse patch: LocusMode only

            await page.RefreshAsync(CancellationToken.None);
            window.UpdateLayout();
            Assert.Equal(Labels[target], ItemText(combo.SelectedItem)); // readback shows the saved mode
            Assert.Null(TryFind(page, "Confirm change"));
            Assert.Null(TryFind(page, "Cancel"));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task CancelAndStaleConfirmationWriteNothing()
    {
        using var agent = new Fixture("cloud_primary");
        var model = new WorkspaceViewModel();
        await model.LoadAsync(agent, agent.Address, CancellationToken.None);
        var page = new ProcessingModeSettings(model);
        var window = new Window { Content = page };
        window.Show();
        try
        {
            using var lifetime = new CancellationTokenSource();
            await page.RefreshAsync(lifetime.Token);
            window.UpdateLayout();
            Assert.Empty(agent.Patches);
            var combo = page.GetVisualDescendants().OfType<ComboBox>().Single();

            combo.SelectedIndex = 3; // Local only
            window.UpdateLayout();
            Click(Find(page, "Review change"));
            var stale = Find(page, "Confirm change");
            Click(Find(page, "Cancel"));
            Assert.Null(TryFind(page, "Confirm change"));
            Assert.Null(TryFind(page, "Cancel"));
            Assert.Empty(agent.Patches);

            Click(stale); // captured confirm is no longer armed
            Assert.Empty(agent.Patches);

            combo.SelectedIndex = 3;
            window.UpdateLayout();
            Click(Find(page, "Review change"));
            Assert.NotNull(TryFind(page, "Confirm change"));
            Click(stale); // superseded by the new review
            Assert.Empty(agent.Patches);

            var current = Find(page, "Confirm change");
            lifetime.Cancel(); // page scope expired
            Click(current);
            Assert.Empty(agent.Patches);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task RepeatedConfirmWritesOnce()
    {
        using var agent = new Fixture("cloud_only");
        var model = new WorkspaceViewModel();
        await model.LoadAsync(agent, agent.Address, CancellationToken.None);
        var page = new ProcessingModeSettings(model);
        var window = new Window { Content = page };
        window.Show();
        try
        {
            using var lifetime = new CancellationTokenSource();
            await page.RefreshAsync(lifetime.Token);
            window.UpdateLayout();

            var combo = page.GetVisualDescendants().OfType<ComboBox>().Single();
            combo.SelectedIndex = 2; // Local + cloud fallback
            window.UpdateLayout();
            Click(Find(page, "Review change"));
            var confirm = Find(page, "Confirm change");

            Click(confirm);
            Click(confirm); // single-use confirmation

            Assert.Equal(new Agent.UpdateConfigRequest { LocusMode = "open_primary" }, Assert.Single(agent.Patches));
            Assert.Null(TryFind(page, "Confirm change"));
            Assert.Null(TryFind(page, "Cancel"));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task PinnedSessionIsReadOnly()
    {
        using var agent = new Fixture("cloud_primary") { IsPinned = true };
        var model = new WorkspaceViewModel();
        await model.LoadAsync(agent, agent.Address, CancellationToken.None);
        var page = new ProcessingModeSettings(model);
        var window = new Window { Content = page };
        window.Show();
        try
        {
            using var lifetime = new CancellationTokenSource();
            await page.RefreshAsync(lifetime.Token);
            window.UpdateLayout();

            var combo = page.GetVisualDescendants().OfType<ComboBox>().Single();
            Assert.False(combo.IsEffectivelyEnabled);
            Assert.Null(TryFind(page, "Review change"));
            Assert.Null(TryFind(page, "Confirm change"));
            Assert.Null(TryFind(page, "Cancel"));
            Assert.Empty(agent.Patches);

            combo.SelectedIndex = 0; // forced change cannot lead to a write
            window.UpdateLayout();
            Assert.Null(TryFind(page, "Review change"));
            Assert.Empty(agent.Patches);

            await page.RefreshAsync(CancellationToken.None);
            window.UpdateLayout();
            Assert.False(combo.IsEffectivelyEnabled);
            Assert.Empty(agent.Patches);
        }
        finally { window.Close(); }
    }

    private static string? ItemText(object? item) => item switch
    {
        ComboBoxItem container => container.Content?.ToString(),
        string text => text,
        _ => item?.ToString()
    };

    [AvaloniaFact]
    public async Task AnotherClientChangedModeDuringReview()
    {
        using var agent = new Fixture("open_only");
        var model = new WorkspaceViewModel();
        await model.LoadAsync(agent, agent.Address, default);
        var page = new ProcessingModeSettings(model);
        var window = new Window { Content = page };
        window.Show();
        try
        {
            await page.RefreshAsync(default);
            window.UpdateLayout();
            page.GetVisualDescendants().OfType<ComboBox>().Single().SelectedIndex = 0;
            Click(Find(page, "Review change"));
            Assert.Contains(page.GetVisualDescendants().OfType<TextBlock>(), b => b.Text?.Contains(agent.Address) == true && b.Text.Contains("all clients"));
            agent.LocusMode = "open_primary";
            Click(Find(page, "Confirm change"));
            Assert.Empty(agent.Patches);
        }
        finally { window.Close(); }
    }

    private static Button Find(Control page, string label) =>
        Assert.Single(page.GetVisualDescendants().OfType<Button>(),
            b => b.IsEffectivelyVisible && Equals(b.Content, label));

    private static Button? TryFind(Control page, string label) =>
        page.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.IsEffectivelyVisible && Equals(b.Content, label));

    private static void Click(Button button) => button.RaiseEvent(new(Button.ClickEvent));

    private sealed class Fixture(string locusMode) : IAgentSession, IGeneralConfigSession, IOllamaEndpoint
    {
        public string Address => "fixture:123";
        public bool IsPinned { get; set; }
        public string LocusMode { get; set; } = locusMode;
        public List<Agent.UpdateConfigRequest> Patches { get; } = [];
        public Task<Agent.GetConfigResponse> ReadGeneralConfigAsync(CancellationToken token) =>
            Task.FromResult(new Agent.GetConfigResponse { LocusMode = LocusMode });
        public Task<Agent.UpdateConfigResponse> UpdateGeneralConfigAsync(Agent.UpdateConfigRequest patch, CancellationToken token)
        {
            Patches.Add(patch.Clone());
            LocusMode = patch.LocusMode; // readback after the next read
            return Task.FromResult(new Agent.UpdateConfigResponse { Success = true });
        }
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>([]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
