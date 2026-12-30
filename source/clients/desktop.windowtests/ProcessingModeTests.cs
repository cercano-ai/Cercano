// The locus processing-mode page was retired with the locus policy. Its replacement
// is the Routing settings page: "/setup" now opens Routing (MainWindow wires
// OpenSetup to SelectPage("Routing")), and the mode picker is gone.
// Contract pinned here:
//   - "/setup" (exact text, no attachments) opens the Routing page, sends no turn,
//     and writes nothing.
//   - "/setup" with arguments sends nothing, opens nothing, and keeps the draft
//     with the fixed status.
//   - Opening the Routing page only reads: nothing is written until an explicit
//     save of a changed draft; an unchanged draft and a refresh never write.

using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public sealed class ProcessingModeTests
{
    [AvaloniaTheory]
    [InlineData("/setup", true)]
    [InlineData("/SETUP", true)]
    [InlineData("/setup extra", false)]
    public async Task SetupOpensRoutingWithoutATurnOrWrite(string draft, bool opens)
    {
        using var agent = new Fixture();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(agent, "fixture", default);
        await model.HistoryLoaded;
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            var count = model.Transcript.Count;
            model.Draft = draft;
            await model.Send();
            window.UpdateLayout();
            Assert.Equal(opens, window.GetVisualDescendants().OfType<RoutingSettings>().SingleOrDefault()?.IsEffectivelyVisible == true);
            Assert.Equal(0, agent.Sends);
            Assert.Equal(0, agent.Saves); // navigation never writes
            Assert.Equal(count, model.Transcript.Count);
            if (opens) Assert.Equal("", model.Draft);
            else
            {
                Assert.Equal(draft, model.Draft);
                Assert.Equal("Use /setup without arguments to review processing settings.", model.Status);
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task OpeningRoutingReadsWithoutEverWriting()
    {
        using var agent = new Fixture();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(agent, "fixture", default);
        var page = new RoutingSettings(model);
        var window = new Window { Content = page };
        window.Show();
        try
        {
            await page.RefreshAsync(CancellationToken.None);
            window.UpdateLayout();
            Assert.True(agent.Reads >= 1);
            Assert.Equal(0, agent.Saves); // the initial read never writes

            var save = page.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Save routing"));
            Assert.False(save.IsEnabled); // unchanged draft: save is not armed
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            Assert.Equal(0, agent.Saves); // no unintended write

            await page.RefreshAsync(CancellationToken.None); // refresh only reads
            window.UpdateLayout();
            Assert.Equal(0, agent.Saves);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task UnchangedPinnedRoutingCannotWrite()
    {
        using var agent = new Fixture { IsPinned = true };
        var model = new WorkspaceViewModel();
        await model.LoadAsync(agent, "fixture", default);
        var page = new RoutingSettings(model);
        var window = new Window { Content = page };
        window.Show();
        try
        {
            await page.RefreshAsync(CancellationToken.None);
            window.UpdateLayout();
            var save = page.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Save routing"));
            Assert.False(save.IsEnabled);
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); // forced click cannot write
            window.UpdateLayout();
            Assert.Equal(0, agent.Saves);
        }
        finally { window.Close(); }
    }

    private sealed class Fixture : IAgentSession, ITurnSession, IRoutingSession
    {
        public int Sends, Saves, Reads;
        public bool IsPinned { get; init; }
        public string? PinnedConversation => null;

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token)
        {
            Sends++;
            throw new NotSupportedException(); // the tests must never reach the model
        }

        public Task<Agent.RoutingSnapshot> ReadRoutesAsync(CancellationToken token)
        {
            Reads++;
            return Task.FromResult(new Agent.RoutingSnapshot
            {
                Assignments = new() { Primary = "alpha" },
                Profiles = { new Agent.CloudProfileInfo { Name = "alpha" } }
            });
        }

        public Task<string> SaveRoutesAsync(Agent.RoutingAssignments expected, Agent.RoutingAssignments draft, CancellationToken token)
        {
            Saves++;
            return Task.FromResult("Routing saved. Restart required.");
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield break;
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
