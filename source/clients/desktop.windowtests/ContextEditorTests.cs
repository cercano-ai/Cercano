using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public class ContextEditorTests
{
    [AvaloniaFact]
    public async Task SetupOpensSettingsWithoutSendingATurn()
    {
        using var session = new Fixture("setup");
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "test", default);
        await model.HistoryLoaded;
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            var count = model.Transcript.Count;
            model.Draft = "/setup";
            await model.Send();
            window.UpdateLayout();
            Assert.True(window.GetVisualDescendants().OfType<ProcessingModeSettings>().Single().IsEffectivelyVisible);
            Assert.Empty(model.Draft);
            Assert.Equal(count, model.Transcript.Count);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("confirm")]
    [InlineData("cancel")]
    [InlineData("missing")]
    [InlineData("unchanged")]
    public async Task ReviewBeforeRemoval(string scenario)
    {
        using var session = new Fixture(scenario);
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "test", default);
        await model.HistoryLoaded;
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            model.Draft = "/c";
            await model.Send();
            window.UpdateLayout();
            var page = window.GetVisualDescendants().OfType<UsageSettings>().Single();
            Button? Find(string name) => page.GetVisualDescendants().OfType<Button>().SingleOrDefault(b => Equals(b.Content, name));
            void Click(Button button) { button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); window.UpdateLayout(); }
            var input = page.GetVisualDescendants().OfType<TextBox>().Single(t => t.PlaceholderText == "Describe the messages to remove");
            input.Text = "remove old";
            Click(Find("Propose removal")!);
            Assert.Equal(0, session.Writes);
            var yes = Find("Remove permanently");
            if (scenario == "missing") { Assert.Null(yes); return; }
            Assert.NotNull(yes);
            if (scenario == "cancel") Click(Find("Keep everything")!);
            Click(yes);
            Click(yes);
            await model.HistoryLoaded;
            Assert.Equal(scenario == "cancel" ? 0 : 1, session.Writes);
            Assert.Equal(scenario == "confirm" ? 1 : 2, model.Transcript.Count);
            Assert.Equal("keep", model.Transcript[0].Id);
            if (scenario == "unchanged") Assert.Contains(page.GetVisualDescendants().OfType<TextBlock>(), b => b.Text?.Contains("not confirmed") == true);
        }
        finally { window.Close(); }
    }

    private sealed class Fixture(string scenario) : IAgentSession, ITurnSession, IContextReview, IContextEditSession
    {
        public int Writes;
        public string PinnedConversation => "test";
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>([]);
        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            await Task.CompletedTask;
            var turns = new List<Agent.PersistedTurn> { new() { Id = "keep", Role = "user", Content = "keep" } };
            if (Writes == 0 || scenario != "confirm") turns.Add(new() { Id = "old", Role = "assistant", Content = "old" });
            yield return new(false, turns);
        }
        public Task<Agent.ProposeContextEditResponse> ProposeAsync(string chat, string instruction, CancellationToken token) =>
            Task.FromResult(new Agent.ProposeContextEditResponse { DeleteIds = { scenario == "missing" ? "absent" : "old" } });
        public Task<IReadOnlyList<Agent.ContextTurn>> ReviewTurnsAsync(string chat, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<Agent.ContextTurn>>([new() { Id = "old", Body = "old" }]);
        public Task<int> RemoveTurnsAsync(string chat, IReadOnlyList<string> ids, CancellationToken token)
        {
            Assert.Equal("test", chat);
            Assert.Equal("old", Assert.Single(ids));
            return Task.FromResult(++Writes);
        }
        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) => throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name,string key,CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
