using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Xunit;

namespace Cercano.Desktop.Tests;

// Workspace-level behavior for the session profile chip: the follow loop,
// the /plan command route and the SetProfileAsync refusals. The session is a
// scripted fake, so every wait below is bounded and no turn is ever sent.
public sealed class SessionProfileWorkspaceTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(15);

    private static async Task WaitFor(Func<bool> condition, CancellationToken token)
    {
        while (!condition()) await Task.Delay(20, token);
    }

    [Fact]
    public async Task OwnedChatShowsTheProfileAfterLoad()
    {
        using var session = new ProfileFake { ReadProfile = "plan" };
        using var timeout = new CancellationTokenSource(WaitLimit);
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await vm.HistoryLoaded;
        await WaitFor(() => vm.ProfileLabel == "PLAN", timeout.Token);
        Assert.True(vm.HasProfile);
        Assert.Equal("Leave plan mode", vm.PlanMenuLabel);
        Assert.Equal(0, session.Calls);
    }

    [Fact]
    public async Task UnownedChatsAreNeverReadAndClearTheLabel()
    {
        using var session = new ProfileFake { ReadProfile = "plan" };
        using var timeout = new CancellationTokenSource(WaitLimit);
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await vm.HistoryLoaded;
        await WaitFor(() => vm.ProfileLabel == "PLAN", timeout.Token);
        Assert.Equal(1, session.Reads);
        vm.Selected = vm.Chats.First(chat => chat.Id == "other");
        await WaitFor(() => session.Cancelled, timeout.Token);
        Assert.Equal("", vm.ProfileLabel);
        Assert.False(vm.HasProfile);
        Assert.Equal(1, session.Reads); // no profile read for a chat that is not owned
        Assert.Equal(0, session.Calls);
    }

    [Fact]
    public async Task PlanCommandEntersPlanModeOnceAndClearsTheDraft()
    {
        using var session = new ProfileFake { ReadProfile = "" };
        using var timeout = new CancellationTokenSource(WaitLimit);
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await vm.HistoryLoaded;
        await WaitFor(() => session.Subscribed.Task.IsCompleted, timeout.Token);
        vm.Draft = "/plan";
        await vm.Send();
        Assert.Equal("", vm.Draft);
        Assert.Equal(1, session.Sets);
        Assert.Equal("plan", session.LastSet);
        await WaitFor(() => vm.ProfileLabel == "PLAN", timeout.Token);
        Assert.Equal("Profile PLAN is on. The agent can only read and plan.", vm.Status);
        Assert.Equal("Leave plan mode", vm.PlanMenuLabel);
        Assert.Equal(0, session.Calls);
    }

    [Theory]
    [InlineData("/plan off")]
    [InlineData("/plan default")]
    [InlineData("/plan none")]
    [InlineData("/plan exit")]
    public async Task LeaveArgumentsSendDefaultAndClearTheLabel(string draft)
    {
        using var session = new ProfileFake { ReadProfile = "plan" };
        using var timeout = new CancellationTokenSource(WaitLimit);
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await vm.HistoryLoaded;
        await WaitFor(() => vm.ProfileLabel == "PLAN", timeout.Token);
        vm.Draft = draft;
        await vm.Send();
        Assert.Equal("", vm.Draft);
        Assert.Equal(1, session.Sets);
        Assert.Equal("default", session.LastSet);
        await WaitFor(() => vm.ProfileLabel == "", timeout.Token);
        Assert.Equal("Plan mode is off.", vm.Status);
        Assert.Equal("Plan mode", vm.PlanMenuLabel);
        Assert.Equal(0, session.Calls);
    }

    [Fact]
    public async Task CustomProfileNameIsSentAsIs()
    {
        using var session = new ProfileFake { ReadProfile = "" };
        using var timeout = new CancellationTokenSource(WaitLimit);
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await vm.HistoryLoaded;
        await WaitFor(() => session.Subscribed.Task.IsCompleted, timeout.Token);
        vm.Draft = "/plan custom-name";
        await vm.Send();
        Assert.Equal("", vm.Draft);
        Assert.Equal(1, session.Sets);
        Assert.Equal("custom-name", session.LastSet);
        await WaitFor(() => vm.ProfileLabel == "CUSTOM-NAME", timeout.Token);
        Assert.Equal("Profile CUSTOM-NAME is on.", vm.Status);
        Assert.Equal(0, session.Calls);
    }

    [Theory]
    [InlineData("/plan has*star")]
    [InlineData("/plan has!mark")]
    [InlineData("/plan has.dot")]
    [InlineData("/plan aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public async Task InvalidNamesAreRefusedWithoutAnyCall(string prefix)
    {
        using var session = new ProfileFake { ReadProfile = "" };
        using var timeout = new CancellationTokenSource(WaitLimit);
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await vm.HistoryLoaded;
        await WaitFor(() => session.Subscribed.Task.IsCompleted, timeout.Token);
        var draft = prefix + "secret-name";
        vm.Draft = draft;
        await vm.Send();
        Assert.Equal("Not sent. Check the profile name.", vm.Status);
        Assert.Equal(draft, vm.Draft);
        Assert.Equal(0, session.Sets);
        Assert.Equal(0, session.Calls);
    }

    [Fact]
    public async Task AgentRefusalKeepsTheLabel()
    {
        using var session = new ProfileFake { ReadProfile = "plan", SetResult = false };
        using var timeout = new CancellationTokenSource(WaitLimit);
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await vm.HistoryLoaded;
        await WaitFor(() => vm.ProfileLabel == "PLAN", timeout.Token);
        vm.Draft = "/plan off";
        await vm.Send();
        Assert.Equal("The agent did not accept that profile.", vm.Status);
        Assert.Equal("", vm.Draft);
        Assert.Equal("PLAN", vm.ProfileLabel); // label unchanged until the agent accepts
        Assert.Equal(0, session.Calls);
    }

    [Fact]
    public async Task ChangeEventsUpdateTheLabel()
    {
        using var session = new ProfileFake { ReadProfile = "" };
        using var timeout = new CancellationTokenSource(WaitLimit);
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await vm.HistoryLoaded;
        await session.Subscribed.Task.WaitAsync(WaitLimit);
        await session.Changes.Writer.WriteAsync("focus-mode");
        await WaitFor(() => vm.ProfileLabel == "FOCUS-MODE", timeout.Token);
        await session.Changes.Writer.WriteAsync("plan");
        await WaitFor(() => vm.ProfileLabel == "PLAN", timeout.Token);
        Assert.Equal("Leave plan mode", vm.PlanMenuLabel);
        Assert.Equal(0, session.Calls);
    }

    [Fact]
    public async Task ViewerModeNeverCallsTheProfileSession()
    {
        var viewer = new ViewerFake();
        var vm = new WorkspaceViewModel();
        await vm.WatchAsync(viewer, CancellationToken.None);
        await vm.SetProfileAsync("plan");
        Assert.Equal("Not sent. Plan mode needs your own chat.", vm.Status);
        Assert.Equal("", vm.ProfileLabel);
        // WatchAsync legitimately reads the viewer's replies, so only the
        // profile surface must stay untouched.
        Assert.Equal(0, viewer.Reads);
        Assert.Equal(0, viewer.Sets);
    }

    [Fact]
    public async Task DoubleCallWhilePendingIsOneCall()
    {
        using var session = new ProfileFake
        {
            ReadProfile = "",
            Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        using var timeout = new CancellationTokenSource(WaitLimit);
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await vm.HistoryLoaded;
        await WaitFor(() => session.Subscribed.Task.IsCompleted, timeout.Token);
        var first = vm.SetProfileAsync("plan");
        var second = vm.SetProfileAsync("plan"); // ignored while the first is pending
        Assert.Equal(1, session.Sets);
        session.Gate!.TrySetResult();
        await Task.WhenAll(first, second).WaitAsync(WaitLimit);
        Assert.Equal(1, session.Sets);
        Assert.Equal("plan", session.LastSet);
        await WaitFor(() => vm.ProfileLabel == "PLAN", timeout.Token);
        Assert.Equal(0, session.Calls);
    }

    [Fact]
    public async Task SessionFailureNeverReachesTheStatus()
    {
        using var session = new ProfileFake { ReadProfile = "", SetError = "secret-detail" };
        using var timeout = new CancellationTokenSource(WaitLimit);
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await vm.HistoryLoaded;
        await WaitFor(() => session.Subscribed.Task.IsCompleted, timeout.Token);
        vm.Draft = "/plan";
        await vm.Send();
        Assert.Equal("Profile change not confirmed.", vm.Status);
        Assert.DoesNotContain("secret-detail", vm.Status);
        // The failure triggers exactly one quiet re-read.
        await WaitFor(() => session.Reads == 2, timeout.Token);
        Assert.Equal("", vm.Draft);
        Assert.Equal(0, session.Calls);
    }

    // Standalone scripted session: an own pinned chat ("mine"), a profile read
    // result, a set result, and a change channel the tests can push into.
    private class ProfileFake : IAgentSession, ITurnSession, ISessionProfileSession
    {
        public string? PinnedConversation { get; init; } = "mine";
        public string ReadProfile { get; init; } = "";
        public bool SetResult { get; init; } = true;
        public string? SetError { get; init; }
        public TaskCompletionSource? Gate { get; init; }
        public TaskCompletionSource Subscribed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Channel<string> Changes { get; } = Channel.CreateUnbounded<string>();
        public int Calls { get; private set; }
        public int Reads { get; private set; }
        public int Sets { get; private set; }
        public string? LastSet { get; private set; }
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

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            CancellationToken token)
        {
            Calls++;
            throw new InvalidOperationException("A slash command must never send a turn.");
        }

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            IReadOnlyList<Agent.InlineImage> images, CancellationToken token) => SendAsync(id, text, token);

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            IReadOnlyList<Agent.InlineImage> images, string devWorkDir, CancellationToken token) =>
            SendAsync(id, text, token);

        public Task<SessionProfileState> ReadProfileAsync(string chat, CancellationToken token)
        {
            Reads++;
            Requests.Add(chat);
            return Task.FromResult(new SessionProfileState(ReadProfile, ["default", "plan"]));
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) =>
            throw new NotSupportedException();
        public async Task<bool> SetProfileAsync(string chat, string name, CancellationToken token)
        {
            Sets++;
            LastSet = name;
            if (Gate != null) await Gate.Task;
            if (SetError != null) throw new InvalidOperationException(SetError);
            return SetResult;
        }

        public async IAsyncEnumerable<string> ProfileChanges(string chat,
            [EnumeratorCancellation] CancellationToken token)
        {
            Subscribed.TrySetResult();
            while (true)
            {
                bool more;
                try
                {
                    more = await Changes.Reader.WaitToReadAsync(token);
                }
                catch (OperationCanceledException)
                {
                    Cancelled = true;
                    yield break;
                }
                if (!more) yield break;
                while (Changes.Reader.TryRead(out var change))
                    yield return change;
            }
        }

        public void Dispose() { }
    }

    // A viewer reply session: nothing is owned, nothing is readable.
    private sealed class ViewerFake : IAgentSession, IReplyViewer, ISessionProfileSession
    {
        public int Calls { get; private set; }
        public int Reads { get; private set; }
        public int Sets { get; private set; }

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
        public Task<SessionProfileState> ReadProfileAsync(string chat, CancellationToken token)
        {
            Reads++;
            throw new InvalidOperationException("Read-only viewer.");
        }
        public Task<bool> SetProfileAsync(string chat, string name, CancellationToken token)
        {
            Sets++;
            throw new InvalidOperationException("Read-only viewer.");
        }
        public async IAsyncEnumerable<string> ProfileChanges(string chat,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.CompletedTask;
            yield break;
        }
        public IAsyncEnumerable<Agent.StreamProcessResponse> Replies(CancellationToken token)
        {
            Calls++;
            return EmptyReplies();
        }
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
