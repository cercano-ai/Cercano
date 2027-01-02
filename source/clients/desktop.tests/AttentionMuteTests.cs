using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Google.Protobuf;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

// Muting hides a waiting chat's notifications until that chat runs again. It never touches the request.
public sealed class AttentionMuteTests
{
    private const string Recorded = "Autonomous run paused: blocker recorded (the run stays active). The host will no…";

    [Fact]
    public async Task MutingOneApprovalKeepsItAnswerableAndOtherChatsWaiting()
    {
        using var session = new Scripted();
        using var alerts = new AlertCount();
        var vm = await Open(session);
        vm.Alerts = alerts.Alerts;
        var (first, firstTurn) = Send(vm, "one");
        var firstChat = vm.Selected!;
        vm.NewChat();
        var (second, secondTurn) = Send(vm, "two");
        var secondChat = vm.Selected!;
        Approve(session.Turn(first), "p1");
        await Until(() => session.Delivered(first) == 1); // one at a time: there is no UI thread here
        Approve(session.Turn(second), "p2");
        await Until(() => session.Delivered(second) == 1);
        Assert.True(vm.NeedsInput(first) && vm.NeedsInput(second));
        Assert.Equal(2, alerts.Count);

        vm.MuteAttention(first);
        Assert.False(vm.HasHiddenApproval); // the footer's Review approval is a notification too
        Assert.False(vm.NeedsInput(first));
        Assert.True(vm.NeedsInput(second));
        Assert.True(vm.HasPendingInput);
        Assert.Equal([second], vm.WaitingChats.Select(e => e.Chat!.Id));
        Assert.Contains(vm.Sidebar, e => e.Chat?.Id == first);
        Assert.Equal(second, vm.Selected?.Id);
        Assert.True(vm.CanStop);
        Assert.Empty(session.Decisions);

        // Neither opening the chat, reading the list again, nor more output from the blocked turn ends it.
        vm.Selected = firstChat;
        await vm.HistoryLoaded;
        await vm.RefreshMetadataAsync();
        session.Turn(first).TryWrite(new() { TokenDelta = new() { Content = "still here" } });
        Approve(session.Turn(first), "p1b"); // a parallel request in a chat that is still blocked
        await Until(() => session.Delivered(first) == 3);
        Assert.False(vm.NeedsInput(first));
        Assert.Equal(2, alerts.Count);

        vm.MuteAttention(second);
        Assert.False(vm.HasPendingInput);
        Assert.Empty(vm.WaitingChats);

        // Answering resumes the first chat only, so only its next request notifies again.
        Assert.NotNull(vm.CurrentPrompt);
        await vm.CurrentPrompt!.AllowOnce();
        Assert.Equal(("p1b", true), Assert.Single(session.Decisions));
        Approve(session.Turn(first), "p3");
        await Until(() => session.Delivered(first) == 4);
        Assert.True(vm.NeedsInput(first));
        Assert.False(vm.NeedsInput(second));
        Assert.Equal(3, alerts.Count);
        vm.Selected = secondChat;
        await vm.HistoryLoaded;
        Assert.NotNull(vm.CurrentPrompt);

        Finish(session.Turn(first));
        await firstTurn.WaitAsync(Limit);
        Finish(session.Turn(second));
        await secondTurn.WaitAsync(Limit);
    }

    [Fact]
    public async Task APauseStaysMutedUntilAReplyIsAccepted()
    {
        using var session = new Scripted();
        using var alerts = new AlertCount();
        var vm = await Open(session);
        vm.Alerts = alerts.Alerts;
        var chat = await Pause(vm, session);
        vm.MuteAttention(chat);
        Assert.False(vm.HasPendingInput);
        await vm.RefreshMetadataAsync();
        Assert.False(vm.NeedsInput(chat));

        // A send the agent never received did not start the chat.
        var (_, lost) = Send(vm, "lost");
        session.Turn(chat).TryComplete(new IOException());
        await lost.WaitAsync(Limit);
        Assert.False(vm.NeedsInput(chat));
        await vm.CheckHistory().WaitAsync(Limit);
        Assert.False(vm.NeedsInput(chat));

        // The first thing the new turn sends can already be a request.
        var (_, turn) = Send(vm, "west");
        Approve(session.Turn(chat), "p1");
        await Until(() => session.Delivered(chat) == 1);
        Assert.True(vm.NeedsInput(chat));
        Assert.Equal(1, alerts.Count);
        Finish(session.Turn(chat));
        await turn.WaitAsync(Limit);
        Assert.False(vm.HasPendingInput);

        await Pause(vm, session); // and a later pause is announced as usual
    }

    [Fact]
    public async Task AListedPauseStaysMutedAcrossRefreshesUntilTheAgentReportsItOver()
    {
        using var session = new Scripted();
        session.Chats.AddRange([new("a", "A", "", "", Paused: true), new("b", "B", "", "", Paused: true), new("c", "C", "", "", Paused: true)]);
        var vm = await Open(session);
        Assert.Equal(["a", "b", "c"], vm.WaitingChats.Select(e => e.Chat!.Id));
        vm.MuteAttention("a");
        vm.Selected = vm.Chats.Single(c => c.Id == "a");
        await vm.HistoryLoaded;
        await vm.RefreshMetadataAsync();
        await vm.LoadAsync(session, "fixture", default); // a full reload
        Assert.Equal(["b", "c"], vm.WaitingChats.Select(e => e.Chat!.Id));
        Assert.Equal("a", vm.Selected?.Id);

        session.Chats[0] = session.Chats[0] with { Paused = false }; // answered in another client
        await vm.RefreshMetadataAsync();
        Assert.False(vm.NeedsInput("a"));
        session.Chats[0] = session.Chats[0] with { Paused = true };
        await vm.RefreshMetadataAsync();
        Assert.Equal(["b", "c", "a"], vm.WaitingChats.Select(e => e.Chat!.Id)); // a new arrival, so last
    }

    [Fact]
    public async Task AMutedChatTheListOmitsKeepsItsRow()
    {
        using var session = new ExecutionReopenReplayTests.Saved();
        var vm = await Watch(session);
        await session.Child.Writer.WriteAsync(ExecutionReopenReplayTests.Probed("run")[0]);
        await Until(() => vm.NeedsInput("run"));
        vm.MuteAttention("run");
        vm.Selected = vm.Chats.Single(c => c.Id == "mine");
        await vm.HistoryLoaded;
        session.Listed = [new("mine", "Mine", "", "")];
        await vm.RefreshMetadataAsync();
        Assert.Contains(vm.Chats, c => c.Id == "run"); // the question can still be reached
    }

    // Reconnecting lists the open requests again; until then the client knows of none.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconnectingEndsAMuteOnlyIfTheRequestWasAnswered(bool answered)
    {
        using var session = new ExecutionReopenReplayTests.Saved();
        var vm = await Watch(session);
        vm.MetadataDelay = (_, _) => Task.CompletedTask;
        await session.Child.Writer.WriteAsync(Requests("q1"));
        await Until(() => vm.NeedsInput("run"));
        vm.MuteAttention("run");
        session.Reconnect();
        await session.Child.Writer.WriteAsync(answered ? Requests("q2") : Requests("q1", "q2"));
        await Until(() => session.Child.Reader.Count == 0 && vm.CurrentExecution?.Status == "Waiting for your reply");
        await Task.Delay(50);
        Assert.Equal(answered, vm.NeedsInput("run"));

        static Wire.StreamProcessResponse Requests(params string[] ids) => new() { InputRequests = new()
        {
            ConversationId = "run", Snapshot = true,
            Opened = { ids.Select(id => new Wire.InputRequest { Id = id, Kind = "prose", Question = "Which?" }) }
        } };
    }

    [Fact]
    public async Task OnlyAWaitingChatCanBeMuted()
    {
        using var session = new Scripted();
        session.Chats.Add(new("a", "A", "", ""));
        var vm = await Open(session);
        vm.MuteAttention("a");
        vm.MuteAttention(null);
        session.Chats[0] = session.Chats[0] with { Paused = true };
        await vm.RefreshMetadataAsync();
        Assert.True(vm.NeedsInput("a"));
    }

    // Opening a saved run attaches to it, and the agent repeats the events of its last reply.
    [Fact]
    public async Task AttachingToAMutedRunReplaysItsLastTurnWithoutUnmutingIt()
    {
        using var session = new ExecutionReopenReplayTests.Saved();
        var vm = await Watch(session);
        var frames = ExecutionReopenReplayTests.Probed("run");
        await session.Child.Writer.WriteAsync(frames[0]); // the open question, before the replay
        await Until(() => vm.NeedsInput("run"));
        vm.MuteAttention("run");
        foreach (var frame in frames.Skip(1)) await session.Child.Writer.WriteAsync(frame);
        await Until(() => vm.CurrentExecution?.Status == "Waiting for your reply" && session.Child.Reader.Count == 0);
        await Task.Delay(50);
        Assert.False(vm.NeedsInput("run"));

        await session.Child.Writer.WriteAsync(Turn(2, 9, new() { RouteSelected = new() }));
        await Until(() => vm.NeedsInput("run")); // started again with the question still open
    }

    [Fact]
    public async Task AWatchedPauseIsAnnouncedAgainOnlyAfterTheRunResumes()
    {
        using var session = new ExecutionReopenReplayTests.Saved();
        var vm = await Watch(session);
        await Blocker(1, 1);
        await Until(() => vm.NeedsInput("run"));
        vm.MuteAttention("run");
        await session.Child.Writer.WriteAsync(Turn(1, 3, new() { TokenDelta = new() { Content = "Waiting." } }));
        await session.Child.Writer.WriteAsync(Turn(1, 4, new() { FinalResponse = new() }));
        await Until(() => session.Child.Reader.Count == 0);
        await Task.Delay(50);
        Assert.False(vm.NeedsInput("run"));

        await session.Child.Writer.WriteAsync(Turn(2, 5, new() { RouteSelected = new() }));
        await Until(() => vm.CurrentExecution?.Status == "Working");
        Assert.False(vm.NeedsInput("run"));
        await Blocker(2, 6);
        await Until(() => vm.NeedsInput("run"));

        async Task Blocker(ulong turn, ulong at)
        {
            await session.Child.Writer.WriteAsync(Turn(turn, at, new() { ToolUseStart = new() { ToolUseId = $"b{turn}", ToolName = "report_autonomous_blocker" } }));
            await session.Child.Writer.WriteAsync(Turn(turn, at + 1, new() { ToolExecComplete = new() { ToolUseId = $"b{turn}", Summary = Recorded } }));
        }
    }

    // Restarts: a mute is saved beside the navigation preferences, per agent, with chat IDs only.
    [Fact]
    public async Task AMuteSurvivesARestartUntilTheChatResumes()
    {
        var root = Directory.CreateTempSubdirectory("desktop-mute-restart-");
        try
        {
            var nav = Path.Combine(root.FullName, "prefs", "chat-navigation.json"); // a fresh workspace: no folder yet
            using var session = new Scripted();
            session.Chats.AddRange([new("a", "Secret title A", "", "", Paused: true), new("b", "B", "", "", Paused: true)]);
            var first = await Open(session, "agent", nav);
            Assert.False(Directory.Exists(Path.GetDirectoryName(nav)));
            first.MuteAttention("a");
            var saved = File.ReadAllText(Path.Combine(root.FullName, "prefs", "attention-mutes.json"));
            Assert.Contains("\"a\"", saved);
            Assert.DoesNotContain("Secret", saved);
            Assert.DoesNotContain("agent", saved); // the scope is hashed like the navigation file's

            // The mute is in place before the first list, so the restarted window never announces it.
            using var alerts = new AlertCount();
            var restarted = new WorkspaceViewModel { LateTitleDelays = [], Alerts = alerts.Alerts };
            await restarted.ConfigureNavigationAsync("agent", new ChatNavigation(nav));
            Assert.True(restarted.IsMuted("a"));
            await restarted.LoadAsync(session, "fixture", default);
            Assert.Equal(["b"], restarted.WaitingChats.Select(e => e.Chat!.Id));
            restarted.Query = "secret"; // project groups start folded; search shows the row
            Assert.True(Assert.Single(restarted.Sidebar, e => e.Chat?.Id == "a").Muted);
            restarted.Query = "";
            await restarted.RefreshMetadataAsync(); // and a refresh keeps it
            Assert.False(restarted.NeedsInput("a"));

            // Another agent's chats are not muted by it.
            var other = await Open(session, "other agent", nav);
            Assert.Equal(["a", "b"], other.WaitingChats.Select(e => e.Chat!.Id));

            // Answered elsewhere while closed: the list reports the pause over, which ends the saved mute.
            session.Chats[0] = session.Chats[0] with { Paused = false };
            var resumed = await Open(session, "agent", nav);
            Assert.False(resumed.IsMuted("a"));
            session.Chats[0] = session.Chats[0] with { Paused = true };
            var paused = await Open(session, "agent", nav);
            Assert.Equal(["a", "b"], paused.WaitingChats.Select(e => e.Chat!.Id)); // a new pause, announced
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task UnmutingRestoresAPendingRequestAtOnceAndForgetsTheSavedMute()
    {
        var root = Directory.CreateTempSubdirectory("desktop-mute-unmute-");
        try
        {
            var nav = Path.Combine(root.FullName, "chat-navigation.json");
            using var session = new Scripted();
            session.Chats.AddRange([new("mine", "Mine", "", ""), new("a", "A", "", "", Paused: true)]);
            var vm = await Open(session, "agent", nav);
            vm.Selected = vm.Chats.Single(c => c.Id == "mine");
            await vm.HistoryLoaded;
            vm.MuteAttention("a");
            Assert.True(Assert.Single(vm.Sidebar, e => e.Chat?.Id == "a").Muted);
            Assert.False(Assert.Single(vm.Sidebar, e => e.Chat?.Id == "mine").Muted);

            vm.UnmuteAttention("a");
            Assert.True(vm.NeedsInput("a"));
            Assert.Equal(["a"], vm.WaitingChats.Select(e => e.Chat!.Id));
            Assert.Equal("mine", vm.Selected?.Id);
            Assert.Empty(session.Decisions);
            vm.UnmuteAttention("a");
            vm.UnmuteAttention(null);

            var restarted = await Open(session, "agent", nav);
            Assert.Equal(["a"], restarted.WaitingChats.Select(e => e.Chat!.Id));
        }
        finally { root.Delete(recursive: true); }
    }

    // A reply in this window ends the mute, and the restarted window announces the next request.
    [Fact]
    public async Task AResumedChatIsNotMutedAfterARestart()
    {
        var root = Directory.CreateTempSubdirectory("desktop-mute-reset-");
        try
        {
            var nav = Path.Combine(root.FullName, "chat-navigation.json");
            using var session = new Scripted();
            var vm = await Open(session, "agent", nav);
            var chat = await Pause(vm, session);
            vm.MuteAttention(chat);
            Assert.True((await Open(session, "agent", nav)).IsMuted(chat));
            var (_, turn) = Send(vm, "west");
            Finish(session.Turn(chat));
            await turn.WaitAsync(Limit);
            Assert.False(vm.IsMuted(chat));
            Assert.False((await Open(session, "agent", nav)).IsMuted(chat));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task AnUnreadableMuteFileMutesNothing()
    {
        var root = Directory.CreateTempSubdirectory("desktop-mute-corrupt-");
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "attention-mutes.json"), "{not json");
            using var session = new Scripted();
            session.Chats.Add(new("a", "A", "", "", Paused: true));
            var vm = await Open(session, "agent", Path.Combine(root.FullName, "chat-navigation.json"));
            Assert.True(vm.NeedsInput("a"));
            vm.MuteAttention("a");
            Assert.True((await Open(session, "agent", Path.Combine(root.FullName, "chat-navigation.json"))).IsMuted("a"));
            Assert.Empty(root.GetFiles("*.tmp").Concat(root.GetFiles(".*.tmp")));
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task<WorkspaceViewModel> Open(Scripted session, string identity, string navigation)
    {
        var vm = new WorkspaceViewModel { LateTitleDelays = [] };
        await vm.ConfigureNavigationAsync(identity, new ChatNavigation(navigation));
        await vm.LoadAsync(session, "fixture", default);
        return vm;
    }

    private static Wire.StreamProcessResponse Turn(ulong turn, ulong at, Wire.StreamProcessResponse update)
    {
        (update.TurnEpoch, update.TurnGeneration, update.EventSequence) = ("E", turn, at);
        return update;
    }

    private static async Task<WorkspaceViewModel> Watch(ExecutionReopenReplayTests.Saved session)
    {
        var vm = new WorkspaceViewModel { LateTitleDelays = [] };
        await vm.LoadAsync(session, "fixture", default);
        await vm.HistoryLoaded;
        vm.Selected = vm.Chats.Single(c => c.Id == "run");
        await vm.HistoryLoaded;
        await session.Watched.Task.WaitAsync(Limit);
        return vm;
    }

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    private static async Task<WorkspaceViewModel> Open(Scripted session)
    {
        var vm = new WorkspaceViewModel { LateTitleDelays = [] };
        await vm.LoadAsync(session, "fixture", default);
        return vm;
    }

    private static (string Chat, Task Turn) Send(WorkspaceViewModel vm, string text)
    {
        vm.Draft = text;
        var turn = vm.Send();
        return (vm.Selected!.Id, turn);
    }

    private static async Task<string> Pause(WorkspaceViewModel vm, Scripted session)
    {
        var (chat, turn) = Send(vm, "go");
        var stream = session.Turn(chat);
        stream.TryWrite(new() { ToolUseStart = new() { ToolUseId = "b", ToolName = "report_autonomous_blocker" } });
        stream.TryWrite(new() { ToolUseStop = new() { ToolUseId = "b", ArgsSummary = """{"reason":"Which region?"}""" } });
        stream.TryWrite(new() { ToolExecComplete = new() { ToolUseId = "b", Summary = Recorded } });
        Finish(stream);
        await turn.WaitAsync(Limit);
        Assert.True(vm.NeedsInput(chat));
        return chat;
    }

    private static void Approve(ChannelWriter<Wire.StreamProcessResponse> turn, string id) => turn.TryWrite(new()
    {
        PermissionRequired = new()
        {
            ToolName = "Write", ToolUseId = "tool-" + id, InputRequestId = id, SupportsExactDecision = true,
            DecisionProof = ByteString.CopyFrom(new byte[32])
        }
    });

    private static void Finish(ChannelWriter<Wire.StreamProcessResponse> turn)
    {
        turn.TryWrite(new() { FinalResponse = new() { Output = "done" } });
        turn.TryComplete();
    }

    private static async Task Until(Func<bool> ready)
    {
        for (var deadline = DateTime.UtcNow + Limit; !ready(); await Task.Delay(5))
            Assert.True(DateTime.UtcNow < deadline, "The expected state was not reached.");
    }

    private sealed class AlertCount : IDisposable
    {
        private readonly string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        public int Count { get; private set; }
        public ApprovalAlerts Alerts { get; }
        public AlertCount()
        {
            File.WriteAllText(path, "");
            Alerts = new(path, () => Task.FromResult(true), () => Count++, () => true);
        }
        public void Dispose() => File.Delete(path);
    }

    private sealed class Scripted : IAgentSession, ITurnSession, IPromptSession
    {
        private readonly Dictionary<string, Channel<Wire.StreamProcessResponse>> turns = new();
        private readonly Dictionary<string, int> delivered = new();
        public List<ChatSummary> Chats { get; } = [];
        public List<(string Prompt, bool Allow)> Decisions { get; } = [];
        public string? PinnedConversation => null;
        public ChannelWriter<Wire.StreamProcessResponse> Turn(string chat) => turns[chat].Writer;
        /// Messages the workspace has finished handling.
        public int Delivered(string chat) => delivered.GetValueOrDefault(chat);

        public async IAsyncEnumerable<Wire.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            delivered[id] = 0;
            var turn = turns[id] = Channel.CreateUnbounded<Wire.StreamProcessResponse>();
            await foreach (var message in turn.Reader.ReadAllAsync(token))
            {
                yield return message;
                delivered[id] = delivered.GetValueOrDefault(id) + 1;
            }
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>(Chats.ToArray());
        public Task<bool> DecideAsync(string chat, string tool, string prompt, bool allow, ByteString proof, CancellationToken token)
        {
            Decisions.Add((prompt, allow));
            return Task.FromResult(true);
        }
        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield return new HistoryPage(false, []);
        }
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
