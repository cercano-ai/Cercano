using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Grpc.Core;
using Xunit;

namespace Cercano.Desktop.Tests;

// Workspace-level behavior for the "what to do next" suggestion: one fetch
// after a normally completed turn, none otherwise, and every result dropped
// once the chat or session is no longer current. The session is a scripted
// fake, so every wait below is bounded and no hidden thread lingers.
public sealed class NextPromptWorkspaceTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(15);

    private static async Task WaitFor(Func<bool> condition, CancellationToken token)
    {
        while (!condition()) await Task.Delay(20, token);
    }

    [Fact]
    public async Task CompletedTurnFetchesOnceAndShowsTheSuggestion()
    {
        using var session = new TurnFake { Suggest = "next: try the tests" };
        using var timeout = new CancellationTokenSource(WaitLimit);
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await vm.HistoryLoaded;
        Assert.Equal("", vm.Suggestion);
        vm.Draft = "first message";
        await vm.Send();
        Assert.Equal(1, session.Turns);
        await WaitFor(() => vm.Suggestion == "next: try the tests", timeout.Token);
        Assert.Equal(1, session.Suggests); // exactly one fetch per completed turn
        Assert.Equal("mine", Assert.Single(session.Requests));
        Assert.Equal(1, session.Turns); // the fetch path never sends a turn
        // The slot is stable; no second fetch arrives while idle.
        await Task.Delay(200, timeout.Token);
        Assert.Equal(1, session.Suggests);
    }

    [Fact]
    public async Task InterruptedTurnNeverFetches()
    {
        using var session = new TurnFake { FailTurn = true };
        using var timeout = new CancellationTokenSource(WaitLimit);
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await vm.HistoryLoaded;
        vm.Draft = "first message";
        await vm.Send();
        await WaitFor(() => Enumerable.Range(0, vm.Transcript.Count).Any(i =>
            vm.Transcript[i].Kind == TranscriptKind.Warning), timeout.Token);
        await Task.Delay(200, timeout.Token);
        Assert.Equal(1, session.Turns);
        Assert.Equal(0, session.Suggests);
        Assert.Equal("", vm.Suggestion);
    }

    [Fact]
    public async Task EmptyResultLeavesTheSlotEmpty()
    {
        using var session = new TurnFake { Suggest = "" };
        using var timeout = new CancellationTokenSource(WaitLimit);
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await vm.HistoryLoaded;
        vm.Draft = "first message";
        await vm.Send();
        await WaitFor(() => session.Suggests == 1, timeout.Token);
        Assert.Equal("", vm.Suggestion);
    }

    [Fact]
    public async Task SwitchingChatsClearsTheSuggestion()
    {
        using var session = new TurnFake { Suggest = "next: write tests" };
        using var timeout = new CancellationTokenSource(WaitLimit);
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await vm.HistoryLoaded;
        vm.Draft = "first message";
        await vm.Send();
        await WaitFor(() => vm.Suggestion == "next: write tests", timeout.Token);
        vm.Selected = vm.Chats.First(chat => chat.Id == "other");
        Assert.Equal("", vm.Suggestion);
        vm.Selected = vm.Chats.First(chat => chat.Id == "mine");
        Assert.Equal("", vm.Suggestion); // the slot was cleared, not restored
        Assert.Equal(1, session.Suggests);
    }

    [Fact]
    public async Task LateResultForAnotherChatIsDropped()
    {
        using var session = new TurnFake
        {
            Suggest = "late: stale advice",
            Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        using var timeout = new CancellationTokenSource(WaitLimit);
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await vm.HistoryLoaded;
        vm.Draft = "first message";
        await vm.Send();
        await WaitFor(() => session.Suggests == 1, timeout.Token);
        vm.Selected = vm.Chats.First(chat => chat.Id == "other");
        Assert.Equal("", vm.Suggestion);
        session.Gate!.TrySetResult();
        await Task.Delay(200, timeout.Token);
        Assert.Equal("", vm.Suggestion);
    }

    [Fact]
    public async Task HangingFetchIsCancelledWithTheWorkspaceAndNeverShows()
    {
        using var session = new TurnFake { Hang = true };
        using var lifetime = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(WaitLimit);
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", lifetime.Token);
        await vm.HistoryLoaded;
        vm.Draft = "first message";
        await vm.Send();
        await WaitFor(() => session.Suggests == 1, timeout.Token);
        await Task.Delay(200, timeout.Token);
        Assert.Equal("", vm.Suggestion);
        lifetime.Cancel();
        await WaitFor(() => session.Cancelled, timeout.Token);
        Assert.Equal("", vm.Suggestion);
    }

    [Fact]
    public async Task ViewerNeverCallsTheSuggestionSession()
    {
        using var viewer = new ViewerFake();
        var vm = new WorkspaceViewModel();
        await vm.WatchAsync(viewer, CancellationToken.None);
        vm.StartSuggestionFetch();
        await Task.Delay(200);
        Assert.Equal(0, viewer.Suggests);
        Assert.Equal("", vm.Suggestion);
    }

    [Fact]
    public async Task FailureTextNeverReachesTheWorkspace()
    {
        using var session = new TurnFake { SuggestError = "secret-detail" };
        using var timeout = new CancellationTokenSource(WaitLimit);
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await vm.HistoryLoaded;
        vm.Draft = "first message";
        await vm.Send();
        await WaitFor(() => session.Suggests == 1, timeout.Token);
        await Task.Delay(200, timeout.Token);
        Assert.Equal("", vm.Suggestion);
        Assert.DoesNotContain("secret-detail", vm.Status);
    }

    [Fact]
    public async Task ClearSuggestionEmptiesTheSlot()
    {
        using var session = new TurnFake { Suggest = "next: try the tests" };
        using var timeout = new CancellationTokenSource(WaitLimit);
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await vm.HistoryLoaded;
        vm.Draft = "first message";
        await vm.Send();
        await WaitFor(() => vm.Suggestion == "next: try the tests", timeout.Token);
        vm.ClearSuggestion();
        Assert.Equal("", vm.Suggestion);
        Assert.Equal(1, session.Suggests); // clearing never refetches
    }

    [Fact]
    public async Task AdoptingANewSessionClearsTheSlot()
    {
        using var session = new TurnFake { Suggest = "next: try the tests" };
        using var next = new TurnFake { Suggest = "next: other session", PinnedConversation = "fresh" };
        using var timeout = new CancellationTokenSource(WaitLimit);
        var vm = new WorkspaceViewModel
        {
            AcquireChat = _ => Task.FromResult<IAgentSession>(next),
            AdoptChat = _ => { },
        };
        await vm.LoadAsync(session, "local", default);
        await vm.HistoryLoaded;
        vm.Draft = "first message";
        await vm.Send();
        await WaitFor(() => vm.Suggestion == "next: try the tests", timeout.Token);
        vm.Draft = "";
        await vm.StartChat();
        Assert.Equal(0, next.Suggests); // nothing fetched yet for the new session
        Assert.Equal("", vm.Suggestion);
        Assert.Equal(1, session.Suggests);
    }

    // Standalone scripted session: an own pinned chat ("mine"), a turn stream
    // that completes normally (or fails), and a scripted suggestion result.
    private class TurnFake : IAgentSession, ITurnSession, INextPromptSession
    {
        public string? PinnedConversation { get; init; } = "mine";
        public string Suggest { get; init; } = "";
        public bool FailTurn { get; init; }
        public bool Hang { get; init; }
        public string? SuggestError { get; init; }
        public TaskCompletionSource? Gate { get; init; }
        public int Turns { get; private set; }
        public int Suggests { get; private set; }
        public List<string> Requests { get; } = [];
        public bool Cancelled { get; private set; }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>(
                [new("mine", "Own", "", ""), new("other", "Other", "", "")]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield break;
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            CancellationToken token)
        {
            Turns++;
            await Task.Yield();
            if (FailTurn) throw new RpcException(new Status(StatusCode.Unavailable, "gone"));
            yield return new Agent.StreamProcessResponse
            {
                FinalResponse = new Agent.ProcessRequestResponse { Output = "done" },
            };
        }

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            IReadOnlyList<Agent.InlineImage> images, CancellationToken token) => SendAsync(id, text, token);

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            IReadOnlyList<Agent.InlineImage> images, string devWorkDir, CancellationToken token) =>
            SendAsync(id, text, token);

        public async Task<string> SuggestNextAsync(string chat, CancellationToken token)
        {
            Suggests++;
            Requests.Add(chat);
            try
            {
                if (Hang) await Task.Delay(Timeout.InfiniteTimeSpan, token);
                else if (Gate != null) await Gate.Task.WaitAsync(token);
                if (SuggestError != null) throw new InvalidOperationException(SuggestError);
                return Suggest;
            }
            catch (OperationCanceledException)
            {
                Cancelled = true;
                throw;
            }
        }

        public void Dispose() { }
    }

    // A viewer reply session: nothing is owned, nothing is fetched.
    private sealed class ViewerFake : IAgentSession, IReplyViewer, INextPromptSession
    {
        public int Suggests { get; private set; }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) =>
            throw new NotSupportedException();

        public Task<string> SuggestNextAsync(string chat, CancellationToken token)
        {
            Suggests++;
            throw new InvalidOperationException("Read-only viewer.");
        }

        public IAsyncEnumerable<Agent.StreamProcessResponse> Replies(CancellationToken token) => EmptyReplies();

        public Task<Agent.GetConversationTurnsResponse> Snapshot(CancellationToken token) =>
            throw new NotSupportedException();

        public void Dispose() { }

        private async IAsyncEnumerable<Agent.StreamProcessResponse> EmptyReplies()
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}
