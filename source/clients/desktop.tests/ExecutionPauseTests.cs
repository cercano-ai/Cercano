using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Google.Protobuf;
using Xunit;
using Wire = global::Agent;
using Kind = global::Agent.NewChatDestinationKind;

namespace Cercano.Desktop.Tests;

// A plan running in its own chat is only watched here, yet the chat list reports its pauses too.
public sealed class ExecutionPauseTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ObservedResumeOrExitClearsAListedPause(bool exit, bool staleList)
    {
        using var session = new Watched();
        var vm = new WorkspaceViewModel { LateTitleDelays = [] };
        await vm.LoadAsync(session, "fixture", default);
        await vm.HistoryLoaded;
        vm.Draft = "go";
        var turn = vm.Send();
        await vm.CurrentPrompt!.ExecuteInNewChat();
        await Tool(session, "pause", "report_autonomous_blocker", "Autonomous run paused: blocker recorded");
        await Until(() => vm.NeedsInput("child"));
        session.Paused = true;
        await vm.RefreshMetadataAsync();
        Assert.True(vm.NeedsInput("child"));

        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = Task.CompletedTask;
        if (staleList)
        {
            session.ListGate = gate.Task;
            refresh = vm.RefreshMetadataAsync();
        }
        // Answered in another client; this window only sees the run continue.
        await session.Child.Writer.WriteAsync(new() { RouteSelected = new() { Model = "m" } });
        if (exit)
        {
            await Tool(session, "exit", "request_autonomous_exit", "Exited autonomous mode.");
            await session.Child.Writer.WriteAsync(new() { FinalResponse = new() });
        }
        await Until(() => vm.CurrentExecution!.Status == (exit ? "Autonomous run ended" : "Working"));
        gate.SetResult();
        await refresh;
        Assert.False(vm.NeedsInput("child"));

        // A newer list is current again.
        await vm.RefreshMetadataAsync();
        Assert.True(vm.NeedsInput("child"));
        session.End.SetResult();
        await turn;
    }

    private static async Task Tool(Watched session, string id, string name, string result)
    {
        await session.Child.Writer.WriteAsync(new() { ToolUseStart = new() { ToolUseId = id, ToolName = name } });
        await session.Child.Writer.WriteAsync(new() { ToolExecComplete = new() { ToolUseId = id, Summary = result } });
    }

    private static async Task Until(Func<bool> ready)
    {
        for (var deadline = DateTime.UtcNow.AddSeconds(5); !ready(); await Task.Delay(5))
            Assert.True(DateTime.UtcNow < deadline, "Timed out");
    }

    private sealed class Watched : IAgentSession, ITurnSession, IPromptSession, INewChatSession
    {
        private static Wire.ExecuteInNewChatOffer Offer => new()
        {
            Destination = Kind.ManagedWorktree, Title = "Plan", WorkDir = Path.GetFullPath("/work/plan"), Branch = "feat/plan",
            Commit = new string('a', 40), PlanPath = "efforts/plan/plan.md", SpecPath = "efforts/plan/spec.md"
        };
        public Channel<Wire.StreamProcessResponse> Child { get; private init; } = Channel.CreateUnbounded<Wire.StreamProcessResponse>();
        public TaskCompletionSource End { get; } = new();
        public Task ListGate { get; set; } = Task.CompletedTask;
        public bool Paused { get; set; }
        public string? PinnedConversation { get; init; } = "pinned";

        public async IAsyncEnumerable<Wire.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            yield return new() { PermissionRequired = new()
            {
                ToolName = "request_autonomous_execution", ToolUseId = "tool", InputRequestId = "prompt", ArgsJson = """{"effort":"plan","goal":"Ship it"}""",
                SupportsExactDecision = true, DecisionProof = ByteString.CopyFrom(new byte[32]), NewChatOffer = Offer
            } };
            await End.Task.WaitAsync(token);
            yield return new() { FinalResponse = new() };
        }

        public Task<bool> DecideAsync(string chat, string tool, string prompt, bool allow, ByteString proof, CancellationToken token) =>
            throw new NotSupportedException();
        public Task<Wire.ExecuteInNewChatResponse> ExecuteInNewChatAsync(string chat, string tool, string prompt,
            ByteString proof, Kind destination, CancellationToken token) =>
            Task.FromResult(new Wire.ExecuteInNewChatResponse { Ok = true, NewConversationId = "child", Destination = Offer });
        public Task<IAgentSession> OpenStartedChatAsync(string chat, CancellationToken token) =>
            Task.FromResult<IAgentSession>(new Watched { PinnedConversation = chat, Child = Child });
        public IAsyncEnumerable<Wire.StreamProcessResponse> WatchChatAsync(string chat, Wire.StreamProcessResponse? after,
            CancellationToken token) => Child.Reader.ReadAllAsync(token);
        public async Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token)
        {
            ChatSummary[] listed = Paused ? [new("child", "Plan", "", "", Paused: true)] : [];
            await ListGate;
            return listed;
        }
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => AsyncEnumerable.Empty<HistoryPage>();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() => Child.Writer.TryComplete();
    }
}
