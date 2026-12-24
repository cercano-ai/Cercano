using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Terminal parity for the rollover offer at the window level: the prompt renders
// while the turn is live, and the buttons answer it through the view model.
public sealed class RolloverWindowTests
{
    [AvaloniaFact]
    public async Task OfferRendersWithReasonAndButtonsWhilePending()
    {
        using var window = await Open();
        try
        {
            window.Model.Draft = "grow";
            await window.Model.Send();
            window.UpdateLayout();

            var prompt = window.Model.CurrentRollover;
            Assert.NotNull(prompt);
            Assert.Equal("offer-1", prompt.OfferId);
            Assert.Equal(Fixture.Reason, prompt.Reason);
            Assert.Equal(Fixture.Preview, prompt.Preview);

            var texts = window.Window.GetVisualDescendants().OfType<TextBlock>()
                .Select(b => b.Text).Where(t => t != null).ToList();
            Assert.Contains(Fixture.Reason, texts);
            Assert.Contains(prompt.Heading, texts);
            // Both choices are offered, and none was used yet.
            var buttons = Buttons(window.Window).ToList();
            Assert.Contains("Start fresh session", buttons);
            Assert.Contains("Stay here", buttons);
            Assert.DoesNotContain("Dismiss", buttons);
            Assert.Equal(0, window.Session.AcceptCalls);
            Assert.Equal(0, window.Session.DeclineCalls);
            Assert.Equal(1, window.Session.Sends);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task StartFreshSessionSelectsTheNewChat()
    {
        using var window = await Open();
        try
        {
            window.Model.Draft = "grow";
            await window.Model.Send();
            window.UpdateLayout();

            // The unpinned workspace starts without a server chat list, so the model
            // minted a local chat id for the offered conversation; capture it before
            // the accept replaces the selection.
            var offeredChat = window.Model.Selected!.Id;

            FindButton("Start fresh session", window.Window).RaiseEvent(new(Button.ClickEvent));
            await WaitUntil(() => window.Model.Selected?.Id == "fresh-1");

            Assert.Equal("fresh-1", window.Model.Selected!.Id);
            Assert.Contains(window.Model.Chats, c => c.Id == "fresh-1");
            Assert.Equal(1, window.Session.AcceptCalls);
            Assert.Equal("offer-1", window.Session.AcceptedOffer);
            Assert.Equal(offeredChat, window.Session.AcceptedChat);
            Assert.Equal(0, window.Session.DeclineCalls);
            Assert.Contains(Rows(window.Model.Transcript), r => r.Kind == TranscriptKind.Info &&
                r.Text == "↪ Rolled over to a fresh session — continuing there.");
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task PinnedOfferShowsOnlyDismissAndDismissSendsNothing()
    {
        using var window = await Open(new Fixture { PinnedConversation = "mine" });
        try
        {
            window.Model.Draft = "grow";
            await window.Model.Send();
            window.UpdateLayout();

            var prompt = window.Model.CurrentRollover;
            Assert.NotNull(prompt);
            Assert.True(prompt.Pinned);

            var buttons = Buttons(window.Window).ToList();
            Assert.Equal(1, buttons.Count(n => n == "Dismiss"));
            Assert.DoesNotContain("Start fresh session", buttons);
            Assert.DoesNotContain("Stay here", buttons);
            // The pinned offer explains the path without asking the agent.
            var texts = window.Window.GetVisualDescendants().OfType<TextBlock>()
                .Select(b => b.Text).Where(t => t != null).ToList();
            Assert.Contains(texts, t => t.Contains("Resume chat", StringComparison.Ordinal));

            window.Window.GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(b.Content, "Dismiss") && b.IsEffectivelyVisible)
                .RaiseEvent(new(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.Null(window.Model.CurrentRollover);
            Assert.Equal(0, window.Session.AcceptCalls);
            Assert.Equal(0, window.Session.DeclineCalls);
        }
        finally { window.Close(); }
    }

    private static IReadOnlyList<TranscriptRow> Rows(TranscriptRows transcript) =>
        Enumerable.Range(0, transcript.Count).Select(i => transcript[i]).ToList();

    private static Button FindButton(string content, Window window) =>
        window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, content));

    /// <summary>Visible rollover-choice buttons; hidden template branches are ignored.</summary>
    private static IEnumerable<string> Buttons(Window window) =>
        window.GetVisualDescendants().OfType<Button>()
            .Where(b => b.IsEffectivelyVisible)
            .Select(b => b.Content as string)
            .OfType<string>();

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (!condition()) await Task.Delay(10);
        }
        Assert.True(condition(), "condition was not reached within the bounded wait");
    }

    private static async Task<RolloverWindow> Open(Fixture? session = null)
    {
        session ??= new Fixture();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "test", default);
        await model.HistoryLoaded;
        var window = new MainWindow { DataContext = model };
        window.Show();
        return new RolloverWindow(session, model, window);
    }

    private sealed class RolloverWindow(Fixture session, WorkspaceViewModel model, MainWindow window) : IDisposable
    {
        public Fixture Session => session;
        public WorkspaceViewModel Model => model;
        public MainWindow Window => window;
        /// <summary>Flushes one Avalonia layout pass after a model change.</summary>
        public void UpdateLayout() => window.UpdateLayout();
        public void Close() => window.Close();
        public void Dispose() => session.Dispose();
    }

    private sealed class Fixture : IAgentSession, IWorkspaceTurnSession, IRolloverSession
    {
        public const string Reason = "session grew long";
        public const string Preview = "handoff preview line";
        public int Sends { get; private set; }
        public int AcceptCalls { get; private set; }
        public int DeclineCalls { get; private set; }
        public string? AcceptedOffer { get; private set; }
        public string? AcceptedChat { get; private set; }
        public string? PinnedConversation { get; init; }

        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            System.Threading.CancellationToken token)
        {
            Sends++;
            yield return new() { TokenDelta = new() { Content = "partial" } };
            yield return new()
            {
                RolloverOffered = new() { OfferId = "offer-1", Reason = Reason, HandoffPreview = Preview },
            };
            yield return new() { FinalResponse = new() { Output = "done" } };
        }

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            IReadOnlyList<Agent.InlineImage> images, CancellationToken token) => SendAsync(id, text, token);

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            IReadOnlyList<Agent.InlineImage> images, string devWorkDir, CancellationToken token) =>
            SendAsync(id, text, token);

        public Task<string?> AcceptRolloverAsync(string offerId, string chat, CancellationToken token)
        {
            AcceptCalls++;
            AcceptedOffer = offerId;
            AcceptedChat = chat;
            return Task.FromResult<string?>("fresh-1");
        }

        public Task<bool> DeclineRolloverAsync(string offerId, string chat, CancellationToken token)
        {
            DeclineCalls++;
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>(PinnedConversation == null
                ? []
                : [new(PinnedConversation, "Pinned", "", "")]);

        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) =>
            AsyncEnumerable.Empty<HistoryPage>();

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) =>
            throw new NotSupportedException();
        public void Dispose() { }
    }
}
