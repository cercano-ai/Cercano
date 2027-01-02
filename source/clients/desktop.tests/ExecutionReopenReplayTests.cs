using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Google.Protobuf;
using Xunit;
using Wire = global::Agent;
using Kind = global::Agent.NewChatDestinationKind;

namespace Cercano.Desktop.Tests;

// Frames a real host sends on reopening a saved chat (captured from AttachConversation)
// whose last reply asked a question (ask_user) and then said more.
public sealed class ExecutionReopenReplayTests
{
    private const string Epoch = "E";
    private static Wire.StreamProcessResponse At(ulong seq, Wire.StreamProcessResponse r)
    {
        r.TurnEpoch = Epoch; r.TurnGeneration = 1; r.EventSequence = seq; return r;
    }

    internal static Wire.StreamProcessResponse[] Probed(string chat) =>
    [
        new() { InputRequests = new() { ConversationId = chat, Snapshot = true, Opened = { new Wire.InputRequest { Id = "question-1", Kind = "prose", Question = "Which window?" } } } },
        At(1, new() { RouteSelected = new() { IsCloud = true } }),
        At(2, new() { TokenDelta = new() { Content = "Let me ask." } }),
        At(3, new() { ToolUseStart = new() { ToolUseId = "ask1", ToolName = "ask_user" } }),
        At(4, new() { ToolUseStop = new() { ToolUseId = "ask1", ArgsSummary = "{}" } }),
        At(5, new() { Progress = new() { Message = "running ask_user", Kind = Wire.ProgressKind.ToolActivity } }),
        At(6, new() { ToolExecStart = new() { ToolUseId = "ask1" } }),
        At(7, new() { ToolExecComplete = new() { ToolUseId = "ask1", Summary = "Question recorded as question-1" } }),
        At(8, new() { TokenDelta = new() { Content = "Waiting for your answer." } }),
    ];

    internal static Wire.PersistedTurn[] SavedTurns =>
    [
        new() { Id = "u1", Role = "user", Content = "Plan the deploy", ContentJson = """[{"type":"text","text":"Plan the deploy"}]""" },
        new() { Id = "a1", Role = "assistant", Content = "Let me ask.", ContentJson = """[{"type":"text","text":"Let me ask."},{"type":"tool_use","id":"ask1","name":"ask_user","input":{}}]""" },
        new() { Id = "r1", Role = "user", Content = "", ContentJson = """[{"type":"tool_result","tool_use_id":"ask1","content":"Question recorded as question-1"}]""" },
        new() { Id = "a2", Role = "assistant", Content = "Waiting for your answer.", ContentJson = """[{"type":"text","text":"Waiting for your answer."}]""" },
    ];

    [Fact]
    public async Task ReopeningAWaitingRunShowsEachSavedMessageOnce()
    {
        using var session = new Saved();
        var vm = new WorkspaceViewModel { LateTitleDelays = [] };
        await vm.LoadAsync(session, "fixture", default);
        await vm.HistoryLoaded;
        vm.Selected = vm.Chats.Single(c => c.Id == "run");
        await vm.HistoryLoaded;
        await session.Watched.Task.WaitAsync(TimeSpan.FromSeconds(5));
        foreach (var frame in Probed("run")) await session.Child.Writer.WriteAsync(frame);
        await Until(() => session.Child.Reader.Count == 0);
        await Task.Delay(200);
        var texts = Enumerable.Range(0, vm.Transcript.Count).Select(i => vm.Transcript[i].Text).ToArray();
        Assert.Equal(1, texts.Count(t => t.Contains("Waiting for your answer.")));
        Assert.Equal(1, texts.Count(t => t.Contains("Let me ask.")));
    }

    [Fact]
    public async Task ALaterTurnSayingTheSameThingIsStillShown()
    {
        using var session = new Saved();
        var vm = new WorkspaceViewModel { LateTitleDelays = [] };
        await vm.LoadAsync(session, "fixture", default);
        await vm.HistoryLoaded;
        vm.Selected = vm.Chats.Single(c => c.Id == "run");
        await vm.HistoryLoaded;
        await session.Watched.Task.WaitAsync(TimeSpan.FromSeconds(5));
        foreach (var frame in Probed("run")) await session.Child.Writer.WriteAsync(frame);
        await session.Child.Writer.WriteAsync(At(9, new() { RouteSelected = new() { IsCloud = true } }));
        await session.Child.Writer.WriteAsync(At(10, new() { TokenDelta = new() { Content = "Waiting for your answer." } }));
        await Until(() => Count(vm, "Waiting for your answer.") == 2);
        await Task.Delay(200);
        Assert.Equal(2, Count(vm, "Waiting for your answer."));
        Assert.Equal(1, Count(vm, "Let me ask."));
    }

    private static int Count(WorkspaceViewModel vm, string text) =>
        Enumerable.Range(0, vm.Transcript.Count).Count(i => vm.Transcript[i].Text.Contains(text));

    private static async Task Until(Func<bool> ready)
    {
        for (var deadline = DateTime.UtcNow.AddSeconds(5); !ready(); await Task.Delay(5))
            Assert.True(DateTime.UtcNow < deadline, "Timed out");
    }

    internal sealed class Saved : IAgentSession, ITurnSession, INewChatSession, ISessionProfileSession
    {
        public Channel<Wire.StreamProcessResponse> Child { get; private set; } = Channel.CreateUnbounded<Wire.StreamProcessResponse>();
        /// Ends the current attachment; the next one reads a new stream.
        public void Reconnect()
        {
            var ended = Child;
            Child = Channel.CreateUnbounded<Wire.StreamProcessResponse>();
            ended.Writer.TryComplete();
        }
        public TaskCompletionSource Watched { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? PinnedConversation => null;
        public IAsyncEnumerable<Wire.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) =>
            throw new NotSupportedException();
        public Task<Wire.ExecuteInNewChatResponse> ExecuteInNewChatAsync(string chat, string tool, string prompt,
            ByteString proof, Kind destination, CancellationToken token) => throw new NotSupportedException();
        public IAsyncEnumerable<Wire.StreamProcessResponse> WatchChatAsync(string chat, Wire.StreamProcessResponse? after,
            CancellationToken token)
        {
            Watched.TrySetResult();
            return Child.Reader.ReadAllAsync(token);
        }
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult(Listed);
        public IReadOnlyList<ChatSummary> Listed { get; set; } = [new("mine", "Mine", "", ""), new("run", "Run", "", "")];
        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            if (id == "run") yield return new HistoryPage(false, SavedTurns);
        }
        public Task<SessionProfileState> ReadProfileAsync(string chat, CancellationToken token) =>
            Task.FromResult(new SessionProfileState(chat == "run" ? "autonomous" : "", ["default"]));
        public Task<bool> SetProfileAsync(string chat, string name, CancellationToken token) => throw new NotSupportedException();
        public async IAsyncEnumerable<string> ProfileChanges(string chat, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token).ContinueWith(_ => { });
            yield break;
        }
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() => Child.Writer.TryComplete();
    }
}
