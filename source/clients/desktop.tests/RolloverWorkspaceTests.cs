using Grpc.Core;
using Xunit;

namespace Cercano.Desktop.Tests;

// Terminal parity for the rollover offer: the payload streams mid-turn, the prompt
// stays pending until the user answers, and only then Accept/Decline runs — once.
public sealed class RolloverWorkspaceTests
{
    [Fact]
    public async Task OfferShownDuringStreamAndStaysAfterTurnEnds()
    {
        var session = new FakeSession();
        var (vm, chatId) = await StartTurn(session);

        // The offer is stored while the turn is still streaming and it survives
        // the turn's finally block.
        var prompt = vm.CurrentRollover;
        Assert.NotNull(prompt);
        Assert.Equal("offer-1", prompt.OfferId);
        Assert.Equal(FakeSession.Reason, prompt.Reason);
        Assert.Equal(FakeSession.Preview, prompt.Preview);
        Assert.False(prompt.Pinned);
        Assert.Equal(0, session.AcceptCalls);
        Assert.Equal(0, session.DeclineCalls);

        session.End.TrySetResult();
        await session.Send!.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.NotNull(vm.CurrentRollover);

        // The payload never reached TurnOutput: no transcript row carries it.
        Assert.DoesNotContain(Rows(vm.Transcript), r => r.Text.Contains(FakeSession.Reason, StringComparison.Ordinal));

        // A second offer for the same chat is ignored while one is pending.
        vm.OfferRollover(chatId, "offer-2", "other reason", "other preview");
        Assert.Equal("offer-1", vm.CurrentRollover!.OfferId);

        // Answering stays with the user: nothing was sent to the agent so far.
        Assert.Equal(0, session.AcceptCalls);
        Assert.Equal(0, session.DeclineCalls);
        Assert.Equal(1, session.Calls); // the single turn; no background traffic
    }

    [Fact]
    public async Task AcceptSelectsFreshChatAndAppendsSeamRow()
    {
        var session = new FakeSession { AcceptResult = "fresh-1", HoldAccept = new() };
        var (vm, chatId) = await StartTurn(session);
        var prompt = vm.CurrentRollover!;

        var decide = vm.DecideRolloverAsync(prompt, true);
        session.HoldAccept!.TrySetResult("fresh-1");
        await decide;

        Assert.Equal(1, session.AcceptCalls);
        Assert.Equal(chatId, session.AcceptedChat);
        Assert.Equal("offer-1", session.AcceptedOffer);
        Assert.Equal("fresh-1", vm.Selected!.Id);
        Assert.Contains(vm.Chats, c => c.Id == "fresh-1");
        // startedHere owns the fresh chat: an offer for it is stored (unpinned →
        // ownership comes from startedHere alone).
        vm.OfferRollover("fresh-1", "probe", "probe reason", "probe preview");
        Assert.Equal("probe", vm.CurrentRollover!.OfferId);
        await vm.DecideRolloverAsync(vm.CurrentRollover, false);
        Assert.Equal(1, session.DeclineCalls);
        // The seam row landed on the new chat's transcript.
        Assert.Contains(Rows(vm.Transcript), r => r.Kind == TranscriptKind.Info &&
            r.Text == "↪ Rolled over to a fresh session — continuing there.");
        Assert.Equal(1, session.Calls);

        await EndTurn(session);
    }

    [Fact]
    public async Task AcceptFailureShowsFixedStatusAndKeepsSelection()
    {
        var session = new FakeSession();
        var (vm, chatId) = await StartTurn(session);
        var prompt = vm.CurrentRollover!;

        await vm.DecideRolloverAsync(prompt, true);

        Assert.Equal(1, session.AcceptCalls);
        Assert.Equal(chatId, session.AcceptedChat);
        Assert.Equal("Rollover could not start.", vm.Status);
        Assert.Equal(chatId, vm.Selected!.Id);
        Assert.Null(vm.CurrentRollover);
        Assert.Contains(Rows(vm.Transcript), r => r.Kind == TranscriptKind.Info &&
            r.Text == "Rollover could not start.");
        Assert.Equal(0, session.DeclineCalls);
        Assert.Equal(1, session.Calls);

        await EndTurn(session);
    }

    [Fact]
    public async Task RpcExceptionOnAcceptNeverLeaksAgentErrorText()
    {
        var session = new FakeSession
        {
            AcceptException = new RpcException(new Status(StatusCode.FailedPrecondition,
                "secret-detail about the host")),
        };
        var (vm, _) = await StartTurn(session);

        await vm.DecideRolloverAsync(vm.CurrentRollover!, true);

        Assert.Equal(1, session.AcceptCalls);
        Assert.Equal("Rollover could not start.", vm.Status);
        Assert.DoesNotContain("secret-detail", vm.Status, StringComparison.Ordinal);
        Assert.DoesNotContain(Rows(vm.Transcript), r => r.Text.Contains("secret-detail", StringComparison.Ordinal));

        await EndTurn(session);
    }

    [Fact]
    public async Task DeclineNotifiesTheAgentAndStays()
    {
        var session = new FakeSession();
        var (vm, chatId) = await StartTurn(session);
        var prompt = vm.CurrentRollover!;

        await vm.DecideRolloverAsync(prompt, false);

        Assert.Equal(1, session.DeclineCalls);
        Assert.Equal(chatId, session.DeclinedChat);
        Assert.Equal("offer-1", session.DeclinedOffer);
        Assert.Null(vm.CurrentRollover);
        Assert.Contains(Rows(vm.Transcript), r => r.Kind == TranscriptKind.Info &&
            r.Text == "Staying in this session.");
        Assert.Equal(0, session.AcceptCalls);
        Assert.Equal(1, session.Calls);

        await EndTurn(session);
    }

    [Fact]
    public async Task PinnedSessionIsInformationalOnly()
    {
        var session = new FakeSession { PinnedConversation = "mine", Listed = true };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await vm.HistoryLoaded;
        Assert.Equal("mine", vm.Selected!.Id);
        vm.Draft = "grow";
        session.Send = vm.Send();

        var prompt = vm.CurrentRollover;
        Assert.NotNull(prompt);
        Assert.True(prompt.Pinned);

        // Even the accept path is informational: no RPC, the prompt is removed.
        await vm.DecideRolloverAsync(prompt, true);
        Assert.Equal(0, session.AcceptCalls);
        Assert.Equal(0, session.DeclineCalls);
        Assert.Null(vm.CurrentRollover);
        Assert.DoesNotContain(Rows(vm.Transcript), r => r.Text.Contains("Rolled over", StringComparison.Ordinal));

        // The pinned offer can be shown again once answered, and dismissing it
        // still never contacts the agent.
        vm.OfferRollover("mine", "offer-2", "again", "again preview");
        prompt = vm.CurrentRollover;
        Assert.NotNull(prompt);
        await vm.DecideRolloverAsync(prompt, false);
        Assert.Equal(0, session.AcceptCalls);
        Assert.Equal(0, session.DeclineCalls);
        Assert.Null(vm.CurrentRollover);

        await EndTurn(session);
    }

    [Fact]
    public async Task AnsweringTwiceCallsTheAgentOnce()
    {
        var session = new FakeSession { AcceptResult = "fresh-1", HoldAccept = new() };
        var (vm, _) = await StartTurn(session);
        var prompt = vm.CurrentRollover!;

        var first = vm.DecideRolloverAsync(prompt, true);
        var second = vm.DecideRolloverAsync(prompt, true);
        session.HoldAccept!.TrySetResult("fresh-1");
        await first;
        await second;

        Assert.Equal(1, session.AcceptCalls);
        Assert.Equal(0, session.DeclineCalls);

        await EndTurn(session);
    }

    [Fact]
    public async Task OfferIsNotStoredForAChatThisWindowDoesNotOwn()
    {
        var session = new FakeSession { PinnedConversation = "mine", Listed = true };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await vm.HistoryLoaded;
        vm.Selected = vm.Chats.Single(c => c.Id == "other");
        await vm.HistoryLoaded;

        vm.OfferRollover("other", "offer-x", "reason", "preview");

        Assert.Null(vm.CurrentRollover);
        Assert.Equal(0, session.AcceptCalls);
        Assert.Equal(0, session.DeclineCalls);
    }

    [Fact]
    public async Task SwitchingChatClearsThePendingOffer()
    {
        var session = new FakeSession();
        var (vm, chatId) = await StartTurn(session);
        Assert.NotNull(vm.CurrentRollover);

        vm.NewChat();
        Assert.Null(vm.Selected);
        Assert.Null(vm.CurrentRollover);

        // Returning to the offer chat does not resurrect it.
        vm.Selected = vm.Chats.Single(c => c.Id == chatId);
        Assert.Null(vm.CurrentRollover);

        await EndTurn(session);
    }

    [Fact]
    public async Task LateAcceptAfterLeavingTheOfferChatIsReportedHonestly()
    {
        var session = new FakeSession { AcceptResult = "fresh-1", HoldAccept = new() };
        var (vm, chatId) = await StartTurn(session);
        var prompt = vm.CurrentRollover!;

        var decide = vm.DecideRolloverAsync(prompt, true);
        vm.NewChat();
        session.HoldAccept!.TrySetResult("fresh-1");
        await decide;

        Assert.Equal(1, session.AcceptCalls);
        Assert.Null(vm.Selected);
        // The fresh chat joined the inventory and the user is told where the
        // session continued, without yanking the selection.
        Assert.Contains(vm.Chats, c => c.Id == "fresh-1");
        Assert.Equal("Rolled over to a fresh session.", vm.Status);
        Assert.Equal(chatId, session.AcceptedChat);

        await EndTurn(session);
    }

    private static IReadOnlyList<TranscriptRow> Rows(TranscriptRows transcript) =>
        Enumerable.Range(0, transcript.Count).Select(i => transcript[i]).ToList();

    private static async Task<(WorkspaceViewModel Vm, string ChatId)> StartTurn(FakeSession session)
    {
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await vm.HistoryLoaded;
        vm.Draft = "long conversation";
        session.Send = vm.Send();
        return (vm, vm.Selected!.Id);
    }

    private static async Task EndTurn(FakeSession session)
    {
        if (session.Send == null || session.Send.IsCompleted) return;
        session.End.TrySetResult();
        await session.Send.WaitAsync(TimeSpan.FromSeconds(3));
    }

    private sealed class FakeSession : IAgentSession, IWorkspaceTurnSession, IRolloverSession
    {
        public const string Reason = "session grew long";
        public const string Preview = "handoff preview line";

        public int Calls { get; private set; }
        public int AcceptCalls { get; private set; }
        public int DeclineCalls { get; private set; }
        public string? AcceptedChat { get; private set; }
        public string? AcceptedOffer { get; private set; }
        public string? DeclinedChat { get; private set; }
        public string? DeclinedOffer { get; private set; }
        public Task? Send;
        public TaskCompletionSource End { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? PinnedConversation { get; init; }
        public bool Listed { get; init; }
        public string? AcceptResult { get; init; }
        public RpcException? AcceptException { get; init; }
        public TaskCompletionSource<string?>? HoldAccept { get; init; }

        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            CancellationToken token)
        {
            Calls++;
            yield return new() { TokenDelta = new() { Content = "partial" } };
            yield return new()
            {
                RolloverOffered = new() { OfferId = "offer-1", Reason = Reason, HandoffPreview = Preview },
            };
            await End.Task.WaitAsync(token); // EOF without a final response is ambiguous.
        }

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            IReadOnlyList<Agent.InlineImage> images, CancellationToken token) => SendAsync(id, text, token);

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            IReadOnlyList<Agent.InlineImage> images, string devWorkDir, CancellationToken token) =>
            SendAsync(id, text, token);

        public Task<string?> AcceptRolloverAsync(string offerId, string chat, CancellationToken token)
        {
            AcceptCalls++;
            AcceptedChat = chat;
            AcceptedOffer = offerId;
            if (AcceptException != null) throw AcceptException;
            return HoldAccept != null ? HoldAccept.Task : Task.FromResult(AcceptResult);
        }

        public Task<bool> DeclineRolloverAsync(string offerId, string chat, CancellationToken token)
        {
            DeclineCalls++;
            DeclinedChat = chat;
            DeclinedOffer = offerId;
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>(PinnedConversation == null
                ? []
                : Listed
                    ? [new(PinnedConversation, "Pinned", "", ""), new("other", "Other", "", "")]
                    : [new(PinnedConversation, "Pinned", "", "")]);

        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) =>
            AsyncEnumerable.Empty<HistoryPage>();

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
