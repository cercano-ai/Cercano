using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

public sealed class AutonomousPauseTests
{
    // Exact shapes from the agent: summarizeResult caps the result at 80 runes and
    // summarizeArgs caps each argument at 200 runes.
    private const string Recorded = "Autonomous run paused: blocker recorded (the run stays active). The host will no…";
    private const string BudgetYield = "A child budget review is pending. End this turn so the authenticated parent can …";
    private static readonly string LongReason = "Need the staging credential. " + string.Join(' ', Enumerable.Repeat("Please provide it.", 20)) + " END";

    [Fact]
    public async Task RecordedBlockerShowsFullReasonAndKeepsAttentionThroughTurnEnd()
    {
        using var session = new Scripted { Detail = Saved(LongReason) };
        var vm = await Open(session);
        var (chat, turn) = Send(vm, "go");
        Blocker(session.Turn(chat), LongReason, Recorded);
        await Until(() => vm.NeedsInput(chat) && PauseRow(vm)?.Text.Contains(LongReason) == true);
        Assert.Equal(1, Count(vm.Transcript, TranscriptKind.Error));
        Assert.Contains("Next step:", PauseRow(vm)!.Text);
        var tool = Assert.Single(Rows(vm.Transcript), r => r.Kind == TranscriptKind.Tool);
        Assert.False(tool.DetailIsError);
        Assert.Equal("blocker", tool.ToolUseId);

        Finish(session.Turn(chat));
        await turn.WaitAsync(Limit);
        Assert.True(vm.NeedsInput(chat));
    }

    [Theory]
    [InlineData("report_autonomous_blocker", Recorded, true)] // failed
    [InlineData("report_autonomous_blocker", "user denied execution", true)]
    [InlineData("report_autonomous_blocker", BudgetYield, false)] // succeeded, but recorded nothing
    [InlineData("read", Recorded, false)] // another tool's output
    public async Task OtherOutcomesNeverPause(string name, string summary, bool error)
    {
        using var session = new Scripted { Detail = Saved(LongReason) };
        var vm = await Open(session);
        var (chat, turn) = Send(vm, "go");
        Tool(session.Turn(chat), "call", name, "{\"reason\":\"x\"}", summary, error);
        Finish(session.Turn(chat));
        await turn.WaitAsync(Limit);
        Assert.False(vm.HasPendingInput);
        Assert.Null(PauseRow(vm));
        Assert.Empty(session.Reads);
    }

    [Fact]
    public async Task OnlyAnAcceptedReplyResumes()
    {
        using var session = new Scripted();
        var vm = await Open(session);
        var chat = await Pause(vm, session, "Which region?");
        var (_, failed) = Send(vm, "lost");
        Assert.True(vm.NeedsInput(chat)); // sent, not yet accepted
        session.Turn(chat).TryComplete(new IOException());
        await failed.WaitAsync(Limit);
        Assert.True(vm.NeedsInput(chat));

        await vm.CheckHistory().WaitAsync(Limit);
        Assert.Contains("Which region?", PauseRow(vm)!.Text);
        var (_, turn) = Send(vm, "west");
        session.Turn(chat).TryWrite(new() { RouteSelected = new() { Model = "m" } });
        await Until(() => !vm.NeedsInput(chat));
        Assert.Contains("Which region?", PauseRow(vm)!.Text);
        Assert.DoesNotContain("Next step:", PauseRow(vm)!.Text);
        Finish(session.Turn(chat));
        await turn.WaitAsync(Limit);
        Assert.False(vm.HasPendingInput);
    }

    [Theory]
    [InlineData("auto_exit", false)]
    [InlineData("request_autonomous_exit", false)]
    [InlineData("auto_exit", true)]
    public async Task RunEndClearsButADeniedExitDoesNot(string tool, bool denied)
    {
        using var session = new Scripted();
        var vm = await Open(session);
        var (chat, turn) = Send(vm, "go");
        Blocker(session.Turn(chat), "Need a decision.", Recorded);
        await Until(() => vm.NeedsInput(chat));
        Tool(session.Turn(chat), "exit", tool, "{}", "Exited autonomous mode.", denied);
        Finish(session.Turn(chat));
        await turn.WaitAsync(Limit);
        Assert.Equal(denied, vm.NeedsInput(chat));
    }

    [Fact]
    public async Task BackgroundChatPausesAloneAndRestoresItsBlockWhenReopened()
    {
        using var session = new Scripted();
        var vm = await Open(session);
        var (first, firstTurn) = Send(vm, "one");
        var firstChat = vm.Selected!;
        vm.NewChat();
        var (second, secondTurn) = Send(vm, "two");
        Blocker(session.Turn(first), "Need a key.", Recorded);
        await Until(() => vm.NeedsInput(first));
        Assert.False(vm.NeedsInput(second));
        Assert.Null(PauseRow(vm));
        Finish(session.Turn(first));
        await firstTurn.WaitAsync(Limit);

        // Another chat's approval and replies do not touch the pause, or the reverse.
        session.Turn(second).TryWrite(new() { PermissionRequired = new()
        {
            ToolName = "Write", ToolUseId = "w", InputRequestId = "p", SupportsExactDecision = true,
            DecisionProof = Google.Protobuf.ByteString.CopyFrom(new byte[32])
        } });
        await Until(() => vm.NeedsInput(second));
        vm.Selected = firstChat;
        await vm.HistoryLoaded.WaitAsync(Limit);
        Assert.Contains("Need a key.", PauseRow(vm)!.Text);
        var (_, resumed) = Send(vm, "key ready");
        Finish(session.Turn(first));
        await resumed.WaitAsync(Limit);
        Assert.False(vm.NeedsInput(first));
        Assert.True(vm.NeedsInput(second));
        Finish(session.Turn(second));
        await secondTurn.WaitAsync(Limit);
        Assert.False(vm.HasPendingInput);
    }

    [Fact]
    public async Task SavedBlockerCallsDoNotPause()
    {
        using var session = new Scripted();
        session.History.Add(new() { Id = "a", Role = "assistant", Content = "", ContentJson =
            """[{"type":"tool_use","id":"old","name":"report_autonomous_blocker","input":{"reason":"old"}}]""" });
        session.History.Add(new() { Id = "b", Role = "tool", Content = Recorded, ContentJson =
            JsonSerializer.Serialize(new[] { new { type = "tool_result", tool_use_ref = "old", content = Recorded } }) });
        session.Chats.Add(new("saved", "Saved", "", ""));
        var vm = await Open(session);
        vm.Selected = vm.Chats.Single();
        await vm.HistoryLoaded.WaitAsync(Limit);
        Assert.NotEqual(0, vm.Transcript.Count);
        Assert.False(vm.HasPendingInput);
        Assert.Null(PauseRow(vm));
    }

    [Fact]
    public async Task PauseNeedsInputAfterDesktopRestart()
    {
        using var before = new Scripted();
        var chat = await Pause(await Open(before), before, "Which region?");

        // A new view model and session: nothing survives but what the agent reports.
        using var after = new Scripted();
        after.Chats.Add(new(chat, "Paused", "", "", Paused: true));
        after.Chats.Add(new("other", "Other", "", ""));
        var restarted = await Open(after);
        Assert.False(restarted.NeedsInput("other"));
        Assert.True(restarted.NeedsInput(chat));
        Assert.Null(restarted.Selected); // neither chat was opened
        Assert.Equal(0, restarted.Transcript.Count);
    }

    [Fact]
    public async Task RefreshFollowsEveryListedPauseAndKeepsOtherAttention()
    {
        using var session = new Scripted();
        session.Chats.AddRange([new("a", "A", "", "", Paused: true), new("b", "B", "", "")]);
        var vm = await Open(session);
        var published = 0;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.HasPendingInput)) published++; };
        await vm.RefreshMetadataAsync();
        Assert.Equal(0, published); // the same state is not announced again

        var (live, turn) = Send(vm, "approve");
        session.Turn(live).TryWrite(new() { PermissionRequired = new()
        {
            ToolName = "Write", ToolUseId = "w", InputRequestId = "p", SupportsExactDecision = true,
            DecisionProof = Google.Protobuf.ByteString.CopyFrom(new byte[32])
        } });
        await Until(() => vm.NeedsInput(live));

        // Answered in another client, while another chat pauses.
        session.Chats.Clear();
        session.Chats.AddRange([new("a", "A", "", ""), new("b", "B", "", "", Paused: true), new("new", "New", "", "", Paused: true)]);
        await vm.RefreshMetadataAsync();
        Assert.False(vm.NeedsInput("a"));
        Assert.True(vm.NeedsInput("b"));
        Assert.True(vm.NeedsInput("new"));
        Assert.True(vm.NeedsInput(live));
        Assert.Equal(2, published);

        session.Chats.Clear();
        session.Chats.Add(new("a", "A", "", "")); // the others completed or are gone
        await vm.RefreshMetadataAsync();
        Assert.False(vm.NeedsInput("b"));
        Assert.False(vm.NeedsInput("new"));
        Assert.True(vm.NeedsInput(live));
        Finish(session.Turn(live));
        await turn.WaitAsync(Limit);
        Assert.False(vm.HasPendingInput);
    }

    [Theory]
    [InlineData(false)] // the user replied
    [InlineData(true)] // the run exited during the turn
    public async Task AnOlderListCannotRestoreAnEndedPause(bool exit)
    {
        using var session = new Scripted();
        var vm = await Open(session);
        var chat = await Pause(vm, session, "Which region?");
        session.Chats.AddRange([new(chat, "Paused", "", "", Paused: true), new("other", "Other", "", "", Paused: true)]);
        await vm.RefreshMetadataAsync();
        Assert.True(vm.NeedsInput(chat));

        var (_, turn) = Send(vm, "west");
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task refresh;
        if (exit)
        {
            Blocker(session.Turn(chat), "Which zone?", Recorded);
            await Until(() => PauseRow(vm)?.Text.Contains("Which zone?") == true);
            session.ListGate = gate.Task;
            refresh = vm.RefreshMetadataAsync();
            Tool(session.Turn(chat), "exit", "auto_exit", "{}", "Exited autonomous mode.");
        }
        else
        {
            session.ListGate = gate.Task;
            refresh = vm.RefreshMetadataAsync();
            session.Turn(chat).TryWrite(new() { RouteSelected = new() { Model = "m" } });
        }
        await Until(() => !vm.NeedsInput(chat));
        var revived = false;
        vm.PropertyChanged += (_, _) => revived |= vm.NeedsInput(chat);
        gate.SetResult(); // the list was read while the chat was still paused
        await refresh.WaitAsync(Limit);
        Assert.False(revived || vm.NeedsInput(chat));
        Assert.True(vm.NeedsInput("other"));
        Finish(session.Turn(chat));
        await turn.WaitAsync(Limit);
        Assert.False(vm.NeedsInput(chat));

        // A newer list is current again: the run paused once more.
        await vm.RefreshMetadataAsync().WaitAsync(Limit);
        Assert.True(vm.NeedsInput(chat));
    }

    [Fact]
    public async Task AnAcceptedReplyClearsARestoredPause()
    {
        using var session = new Scripted();
        var vm = await Open(session);
        var (chat, first) = Send(vm, "go"); // makes the chat writable here
        Finish(session.Turn(chat));
        await first.WaitAsync(Limit);
        session.Chats.Add(new(chat, "Paused", "", "", Paused: true));
        await vm.RefreshMetadataAsync();
        Assert.True(vm.NeedsInput(chat));
        Assert.Null(PauseRow(vm)); // the list has no reason to show
        var (_, turn) = Send(vm, "west");
        Assert.True(vm.NeedsInput(chat));
        Finish(session.Turn(chat));
        await turn.WaitAsync(Limit);
        Assert.False(vm.HasPendingInput);
    }

    [Fact]
    public async Task AnAgentWithoutListedPausesKeepsTheLivePause()
    {
        using var session = new Scripted();
        var vm = await Open(session);
        var chat = await Pause(vm, session, "Which region?");
        session.Chats.Add(new(chat, "Paused", "", "")); // an older agent never sets the field
        await vm.RefreshMetadataAsync();
        Assert.True(vm.NeedsInput(chat));
    }

    private static async Task<string> Pause(WorkspaceViewModel vm, Scripted session, string reason)
    {
        var (chat, turn) = Send(vm, "go");
        Blocker(session.Turn(chat), reason, Recorded);
        Finish(session.Turn(chat));
        await turn.WaitAsync(Limit);
        Assert.True(vm.NeedsInput(chat));
        return chat;
    }

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    private static TranscriptRow? PauseRow(WorkspaceViewModel vm) =>
        Rows(vm.Transcript).LastOrDefault(r => r.Kind == TranscriptKind.Error);

    private static IEnumerable<TranscriptRow> Rows(TranscriptRows rows) => Enumerable.Range(0, rows.Count).Select(i => rows[i]);
    private static int Count(TranscriptRows rows, TranscriptKind kind) => Rows(rows).Count(r => r.Kind == kind);

    private static ToolCallDetail Saved(string reason) =>
        new("report_autonomous_blocker", JsonSerializer.Serialize(new { reason }), "Autonomous run paused: blocker recorded", false, 0);

    private static async Task<WorkspaceViewModel> Open(Scripted session, CancellationToken lifetime = default)
    {
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "fixture", lifetime);
        return vm;
    }

    private static (string Chat, Task Turn) Send(WorkspaceViewModel vm, string text)
    {
        vm.Draft = text;
        var turn = vm.Send();
        return (vm.Selected!.Id, turn);
    }

    private static void Blocker(ChannelWriter<Wire.StreamProcessResponse> turn, string reason, string summary, bool error = false)
    {
        var shown = reason.Length > 200 ? reason[..200] + "…" : reason;
        Tool(turn, "blocker", "report_autonomous_blocker", JsonSerializer.Serialize(new { reason = shown }), summary, error);
    }

    private static void Tool(ChannelWriter<Wire.StreamProcessResponse> turn, string id, string name, string args, string summary, bool error = false)
    {
        turn.TryWrite(new() { ToolUseStart = new() { ToolUseId = id, ToolName = name } });
        turn.TryWrite(new() { ToolUseStop = new() { ToolUseId = id, ArgsSummary = args } });
        turn.TryWrite(new() { ToolExecStart = new() { ToolUseId = id } });
        turn.TryWrite(new() { ToolExecComplete = new() { ToolUseId = id, Summary = summary, IsError = error } });
    }

    private static void Finish(ChannelWriter<Wire.StreamProcessResponse> turn, string text = "done")
    {
        turn.TryWrite(new() { FinalResponse = new() { Output = text } });
        turn.TryComplete();
    }

    private static async Task Until(Func<bool> ready)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!ready())
        {
            Assert.True(clock.Elapsed < Limit, "The expected state was not reached.");
            await Task.Delay(10);
        }
    }

    private sealed class Scripted : IAgentSession, ITurnSession, IToolDetailSession, IPromptSession
    {
        private readonly Dictionary<string, Channel<Wire.StreamProcessResponse>> turns = new();
        public ToolCallDetail? Detail { get; set; }
        public List<(string Chat, string Tool)> Reads { get; } = [];
        public string? PinnedConversation => null;
        public ChannelWriter<Wire.StreamProcessResponse> Turn(string chat) => turns[chat].Writer;

        public async IAsyncEnumerable<Wire.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            var turn = turns[id] = Channel.CreateUnbounded<Wire.StreamProcessResponse>();
            await foreach (var message in turn.Reader.ReadAllAsync(token)) yield return message;
        }

        public Task<ToolCallDetail?> ReadToolCallAsync(string chat, string toolUseId, CancellationToken token)
        {
            Reads.Add((chat, toolUseId));
            return Task.FromResult(Detail);
        }

        public Task ListGate { get; set; } = Task.CompletedTask;
        public async Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token)
        {
            var listed = Chats.ToArray();
            await ListGate;
            return listed;
        }
        public List<ChatSummary> Chats { get; } = [];
        public Task<bool> DecideAsync(string chat, string tool, string prompt, bool allow, Google.Protobuf.ByteString proof, CancellationToken token) => Task.FromResult(true);
        public List<Wire.PersistedTurn> History { get; } = [];
        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield return new HistoryPage(false, History);
        }
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
