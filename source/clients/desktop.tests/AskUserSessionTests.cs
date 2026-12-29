using System.Text.Json;
using System.Threading.Channels;
using Google.Protobuf;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

[Collection("Credential environment")]
public sealed class AskUserSessionTests : IAsyncLifetime
{
    private const string Chat = "fixture-chat";
    private const string Id = "setup-question";
    private const string Tail = "Should the desktop keep the default or switch?";
    private const string Question = "Before I edit the setup wizard:\n\n" +
        "| Setting | Current | Proposed |\n| --- | --- | --- |\n| Build | Wait for compilation | Run tests in parallel |\n\n" + Tail;

    private readonly AgentSessionTests.CredentialEnvironment environment = new("1");
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
    private readonly string root = Directory.CreateTempSubdirectory("askuser-fixture-").FullName;
    private LoopbackAgent agent = null!;
    private AgentSession session = null!;
    private string selection = null!;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await timeout.CancelAsync();
        session?.Dispose();
        if (agent != null) await agent.DisposeAsync();
        environment.Dispose();
        timeout.Dispose();
        Directory.Delete(root, true);
    }

    private static Wire.InputRequest Prose(string id = Id, string question = Question) => new()
    { Id = id, Question = question, Kind = "prose", Source = "Task z: Setup wizard" };

    private static Wire.InputRequestState State(bool snapshot, params Wire.InputRequest[] open) => new()
    { ConversationId = Chat, Snapshot = snapshot, Opened = { open } };

    private async Task StartAsync(LoopbackAgent.InputScript script)
    {
        agent = await LoopbackAgent.StartAsync(timeout.Token, true, viewer: new(new()
            { HostInstance = "requester", Contract = "contract", SchemaVersion = 1 }), inputs: script);
        var identity = new Wire.LifecycleIdentity
        { Host = "requester", Contract = "contract", Schema = 1, Build = "a", Store = Path.Combine(root, "store") };
        var tokenFile = Path.Combine(root, "token");
        File.WriteAllText(tokenFile, new string('a', 64));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tokenFile, UnixFileMode.UserRead);
        selection = Path.Combine(root, "owner.json");
        File.WriteAllText(selection, JsonSerializer.Serialize(new { Identity = identity, Endpoint = agent.Address,
            TokenFile = tokenFile, Conversation = Chat, Epoch = "current" }));
        session = await AgentSession.AttachPinnedAsync(selection, timeout.Token);
    }

    private async Task<WorkspaceViewModel> LoadAsync()
    {
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, agent.Address, timeout.Token);
        await vm.HistoryLoaded;
        Assert.Equal(Chat, vm.Selected?.Id);
        return vm;
    }

    private async Task UntilAsync(Func<bool> predicate)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        wait.CancelAfter(TimeSpan.FromSeconds(5));
        while (!predicate()) await Task.Delay(10, wait.Token);
    }

    [Fact]
    public async Task InputAttentionFollowsStructuredMembershipOffSelectionAndClearsOnDetach()
    {
        var changes = Channel.CreateUnbounded<Wire.InputRequestState>();
        await StartAsync(new(State(false, new Wire.InputRequest { Id = "before-snapshot" }),
            State(true, new Wire.InputRequest { Id = "auth", Kind = "authentication", Question = "Sign in" },
                new Wire.InputRequest { Id = "future", Kind = "future-kind", Question = "More input" })) { Changes = changes });
        var vm = await LoadAsync();
        await UntilAsync(() => vm.HasPendingInput);
        Assert.Equal(0, vm.Transcript.Count);
        vm.Selected = vm.Chats.Single(c => c.Id == "other-chat");
        await vm.HistoryLoaded;
        Assert.True(vm.NeedsInput(Chat));
        Assert.False(vm.NeedsInput("other-chat"));
        await changes.Writer.WriteAsync(new() { ConversationId = Chat, ClosedId = "auth" }, timeout.Token);
        await UntilAsync(() => session.InputQuestions().RequestIds.SequenceEqual(new[] { "future" }));
        Assert.True(vm.NeedsInput(Chat));
        await changes.Writer.WriteAsync(new() { ConversationId = Chat, ClosedId = "future" }, timeout.Token);
        await UntilAsync(() => !vm.HasPendingInput);
        await changes.Writer.WriteAsync(State(false, new Wire.InputRequest
            { Id = "background", Kind = "permission", Question = "Allow Write?", Permission = new() { BackgroundTurn = true } }), timeout.Token);
        await UntilAsync(() => vm.HasPendingInput);
        agent.Revoke.SetResult();
        await UntilAsync(() => !vm.HasPendingInput);
        Assert.False(vm.NeedsInput(Chat));
        Assert.Equal(0, vm.Transcript.Count);
    }

    [Fact]
    public async Task SnapshotReceivedBeforeWorkspaceLoadRendersOnceAndOnlyInOwnerChat()
    {
        var bogus = State(true, Prose("foreign", "Foreign question"));
        bogus.ConversationId = "other-chat";
        await StartAsync(new(State(true, Prose()), State(false, Prose(),
            new() { Id = "approval", Question = "Approval prose", Kind = "permission" }), bogus));
        await UntilAsync(() => session.InputQuestions().Open.Length != 0);
        Assert.True(Assert.Single(agent.AttachRequests).ObserveInputRequests);
        Assert.Equal(Question, Assert.Single(session.InputQuestions().Open).Question);
        var vm = await LoadAsync();
        var row = Assert.IsType<TranscriptRow>(vm.Transcript.Find("q:" + Id));
        Assert.Equal(Question + "\n\n— Task z: Setup wizard", row.Text);
        Assert.Contains(TranscriptDisplay.Blocks(row)!, block => block is MarkdownTable);
        Assert.Equal(1, vm.Transcript.Count);
        Assert.Null(vm.CurrentPrompt);

        vm.Selected = vm.Chats.Single(c => c.Id == "other-chat");
        await vm.HistoryLoaded;
        Assert.Equal(0, vm.Transcript.Count);
        vm.Selected = vm.Chats.Single(c => c.Id == Chat);
        await vm.HistoryLoaded;
        Assert.Equal(1, vm.Transcript.Count);
        Assert.Contains(Tail, vm.Transcript[0].Text);
    }

    [Fact]
    public async Task LiveQuestionUsesNormalReplyAndLeavesExactApprovalGateIntact()
    {
        var changes = Channel.CreateUnbounded<Wire.InputRequestState>();
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proof = ByteString.CopyFrom(new byte[32]);
        await StartAsync(new(State(true)) { Changes = changes, Turn = async (response, send, token) =>
        {
            if (send.Input == "Review setup")
            {
                await changes.Writer.WriteAsync(State(false, new Wire.InputRequest
                {
                    Id = "approval", Kind = "permission", Question = "Allow Write?",
                    Permission = new() { ToolName = "Write", ToolUseId = "tool", InputRequestId = "approval" }
                }), token);
                await LoopbackAgent.WriteMessageAsync(response, new Wire.StreamProcessResponse
                {
                    PermissionRequired = new() { ToolName = "Write", ToolUseId = "tool", InputRequestId = "approval",
                        SupportsExactDecision = true, DecisionProof = proof }
                }, token);
                await response.Body.FlushAsync(token);
                await finish.Task.WaitAsync(token);
            }
            else await changes.Writer.WriteAsync(new() { ConversationId = Chat, ClosedId = Id }, token);
            await LoopbackAgent.WriteMessageAsync(response, new Wire.StreamProcessResponse { FinalResponse = new() { Output = "Done" } }, token);
        } });
        var vm = await LoadAsync();
        vm.Draft = "Review setup";
        var turn = vm.Send();
        await UntilAsync(() => vm.CurrentPrompt != null);
        var approval = vm.CurrentPrompt!;
        await UntilAsync(() => vm.NeedsInput(Chat));
        await changes.Writer.WriteAsync(State(false, Prose(), Prose()), timeout.Token);
        await UntilAsync(() => vm.Transcript.Find("q:" + Id) != null);
        var row = vm.Transcript.Find("q:" + Id)!;
        Assert.Contains(Tail, row.Text);
        Assert.True(vm.CanStop);
        Assert.Same(approval, vm.CurrentPrompt);
        Assert.Empty(agent.Decisions);
        await approval.AllowOnce();
        Assert.Null(vm.CurrentPrompt);
        var decision = Assert.Single(agent.Decisions);
        Assert.Equal((Chat, "tool", "approval", true, proof),
            (decision.ConversationId, decision.ToolUseId, decision.InputRequestId, decision.Allow, decision.DecisionProof));
        Assert.True(vm.NeedsInput(Chat));
        Assert.Contains("approval", session.InputQuestions().RequestIds); // The decision RPC is not a close frame.
        await changes.Writer.WriteAsync(new() { ConversationId = Chat, ClosedId = "approval" }, timeout.Token);
        finish.SetResult();
        await turn.WaitAsync(timeout.Token);
        vm.Draft = "Keep the default";
        Assert.True(vm.CanSend);
        await vm.Send().WaitAsync(timeout.Token);
        await UntilAsync(() => row.Text.Contains("Question no longer pending", StringComparison.Ordinal));
        Assert.False(vm.HasPendingInput);
        Assert.Same(row, vm.Transcript.Find("q:" + Id));
        Assert.Contains(Tail, row.Text);
        Assert.Equal(new[] { "Review setup", "Keep the default" }, agent.OwnerSendRequests.Select(r => r.Input));
        Assert.All(agent.OwnerSendRequests, r => Assert.Equal(Chat, r.ConversationId));
        Assert.Single(agent.Decisions);
    }

    [Fact]
    public async Task InputAttentionIgnoresTurnApprovalArrivingAfterAttachmentClose()
    {
        const string approval = "permission-1-fixture";
        var changes = Channel.CreateUnbounded<Wire.InputRequestState>();
        var sendPrompt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await StartAsync(new(State(true, new Wire.InputRequest
        {
            Id = approval, Kind = "permission", Question = "Allow Write?",
            Permission = new() { ToolName = "Write", ToolUseId = "tool", InputRequestId = approval }
        })) { Changes = changes, Turn = async (response, _, token) =>
        {
            await sendPrompt.Task.WaitAsync(token);
            await LoopbackAgent.WriteMessageAsync(response, new Wire.StreamProcessResponse
            {
                PermissionRequired = new() { ToolName = "Write", ToolUseId = "tool", InputRequestId = approval,
                    SupportsExactDecision = true }
            }, token);
            await response.Body.FlushAsync(token);
            await finish.Task.WaitAsync(token);
            await LoopbackAgent.WriteMessageAsync(response, new Wire.StreamProcessResponse { FinalResponse = new() }, token);
        } });
        var vm = await LoadAsync();
        await UntilAsync(() => vm.NeedsInput(Chat));
        vm.Draft = "Review setup";
        var turn = vm.Send();
        await changes.Writer.WriteAsync(new() { ConversationId = Chat, ClosedId = approval }, timeout.Token);
        await UntilAsync(() => !vm.HasPendingInput);
        sendPrompt.SetResult();
        try
        {
            // The existing prompt path is unchanged. Only attention must ignore the late copy.
            await UntilAsync(() => vm.CurrentPrompt != null);
            Assert.False(vm.NeedsInput(Chat));
            Assert.False(vm.HasPendingInput);
        }
        finally
        {
            finish.SetResult();
            await turn.WaitAsync(timeout.Token);
        }
    }

    [Fact]
    public async Task ReplacementTransportReconcilesSnapshotWithoutResending()
    {
        await StartAsync(new(State(true, Prose(), Prose("withdrawn", "Old question")))
        { ReattachFrames = [State(true, Prose())] });
        var vm = await LoadAsync();
        await UntilAsync(() => vm.Transcript.Find("q:withdrawn") != null);
        Assert.True(vm.NeedsInput(Chat));
        var original = vm.Transcript.Find("q:" + Id);
        vm.Draft = "Keep the default";
        await vm.Send().WaitAsync(timeout.Token); // fixture returns UNAVAILABLE; recovery reattaches
        await UntilAsync(() => vm.Transcript.Find("q:withdrawn")!.Text.Contains("no longer pending"));
        Assert.Same(original, vm.Transcript.Find("q:" + Id));
        Assert.DoesNotContain("Question status unavailable", original!.Text);
        Assert.Equal(Question, Assert.Single(session.InputQuestions().Open).Question);
        Assert.Equal(2, agent.AttachRequests.Count);
        Assert.All(agent.AttachRequests, request => Assert.True(request.ObserveInputRequests));
        Assert.Single(agent.OwnerSendRequests);
    }

    [Fact]
    public async Task InputAttentionClearsWhenReplacementSnapshotIsEmpty()
    {
        await StartAsync(new(State(true, new Wire.InputRequest
        {
            Id = "auth", Kind = "authentication", Question = "Sign in"
        })) { ReattachFrames = [State(true)] });
        var vm = await LoadAsync();
        await UntilAsync(() => vm.NeedsInput(Chat));
        vm.Draft = "Continue";
        await vm.Send().WaitAsync(timeout.Token); // fixture drops the send and reattaches
        await UntilAsync(() => session.InputQuestions() is { HasSnapshot: true, RequestIds.Length: 0 } && !vm.HasPendingInput);
        Assert.False(vm.NeedsInput(Chat));
        Assert.Equal(2, agent.AttachRequests.Count);
        Assert.Single(agent.OwnerSendRequests);
    }

    [Fact]
    public async Task FreshOwnerAttachmentRehydratesOnlyPendingQuestions()
    {
        await StartAsync(new(State(true, Prose("old", "Old question")))
        { ReattachFrames = [State(true, Prose())] });
        var vm = await LoadAsync();
        await UntilAsync(() => vm.Transcript.Find("q:old") != null);
        Assert.True(vm.NeedsInput(Chat));
        session.Dispose();
        await UntilAsync(() => !vm.HasPendingInput);
        session = await AgentSession.AttachPinnedAsync(selection, timeout.Token);
        var resumed = await LoadAsync();
        await UntilAsync(() => resumed.Transcript.Find("q:" + Id) != null);
        Assert.True(resumed.NeedsInput(Chat));
        Assert.Equal(2, agent.AttachRequests.Count);
        Assert.Equal(1, resumed.Transcript.Count);
        Assert.Contains(Tail, resumed.Transcript[0].Text);
    }
}
