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

    // Exact agent shapes: the ID is "question-" plus 64 hex digits, and summarizeResult caps the
    // ask_user result at 80 runes, which cuts that ID after 50 digits.
    private static string AskedId(char digit) => "question-" + new string(digit, 64);
    private const string Instructions = "Rotate the key, then confirm. **Do not paste the key here.**\n\n" +
        "```sh\ncercano keys rotate --staging\n```\n\nSteps: [runbook](docs/runbook.md)";
    private const string PauseReason = "The staging key was rejected.";

    private static async Task ToolAsync(Microsoft.AspNetCore.Http.HttpResponse response, string id, string name,
        string args, string summary, CancellationToken token)
    {
        summary = summary.Length > 80 ? summary[..80] + "…" : summary;
        foreach (var message in new Wire.StreamProcessResponse[]
        {
            new() { ToolUseStart = new() { ToolUseId = id, ToolName = name } },
            new() { ToolUseStop = new() { ToolUseId = id, ArgsSummary = args } },
            new() { ToolExecStart = new() { ToolUseId = id } },
            new() { ToolExecComplete = new() { ToolUseId = id, Summary = summary } }
        }) await LoopbackAgent.WriteMessageAsync(response, message, token);
        await response.Body.FlushAsync(token);
    }

    private static Task AskAsync(Microsoft.AspNetCore.Http.HttpResponse response, char digit, CancellationToken token) =>
        ToolAsync(response, "ask-" + digit, "ask_user", "{\"question\":\"q\"}",
            $"Question recorded as {AskedId(digit)}. Continue without waiting for the answer.", token);

    private static Task BlockAsync(Microsoft.AspNetCore.Http.HttpResponse response, CancellationToken token) =>
        ToolAsync(response, "block", "report_autonomous_blocker", JsonSerializer.Serialize(new { reason = PauseReason }),
            "Autonomous run paused: blocker recorded (the run stays active). The host will not run further turns on its own", token);

    private static async Task DoneAsync(Microsoft.AspNetCore.Http.HttpResponse response, CancellationToken token)
    {
        await LoopbackAgent.WriteMessageAsync(response, new Wire.StreamProcessResponse { FinalResponse = new() { Output = "Done" } }, token);
        await response.Body.FlushAsync(token);
    }

    private static Wire.InputRequest Asked(char digit, string question) => new() { Id = AskedId(digit), Question = question, Kind = "prose" };

    private static TranscriptRow[] Notices(WorkspaceViewModel vm) => Enumerable.Range(0, vm.Transcript.Display.Count)
        .Select(i => vm.Transcript.Display[i]).Where(r => r.Kind is TranscriptKind.Error or TranscriptKind.Info).ToArray();

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public Task PausedRunAndItsQuestionShowOneAlertInAnyOrder(bool askFirst, bool questionBeforeTurnEnds) =>
        UiThread.Run(() => PausedRunAndItsQuestion(askFirst, questionBeforeTurnEnds));

    // The question watcher rebuilds the transcript; as in the app, it shares one thread with the reads.
    private sealed class UiThread : SynchronizationContext
    {
        private readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback, object?)> work = [];
        private UiThread() => new Thread(() =>
        {
            SetSynchronizationContext(this);
            foreach (var (call, state) in work.GetConsumingEnumerable()) call(state);
        }) { IsBackground = true }.Start();
        public override void Post(SendOrPostCallback call, object? state)
        {
            try { work.Add((call, state)); } catch (InvalidOperationException) { } // finished
        }
        public static async Task Run(Func<Task> body)
        {
            var ui = new UiThread();
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ui.Post(async _ =>
            {
                try { await body(); done.SetResult(); }
                catch (Exception e) { done.SetException(e); }
            }, null);
            try { await done.Task; }
            finally { ui.work.CompleteAdding(); }
        }
    }

    private async Task PausedRunAndItsQuestion(bool askFirst, bool questionBeforeTurnEnds)
    {
        var changes = Channel.CreateUnbounded<Wire.InputRequestState>();
        await StartAsync(new(State(true)) { Changes = changes, Turn = async (response, send, token) =>
        {
            if (send.Input == "go")
            {
                if (!askFirst) await BlockAsync(response, token);
                if (questionBeforeTurnEnds) await changes.Writer.WriteAsync(State(false, Asked('a', Instructions)), token);
                await AskAsync(response, 'a', token);
                if (askFirst) await BlockAsync(response, token);
            }
            await DoneAsync(response, token);
        } });
        var vm = await LoadAsync();
        vm.Draft = "go";
        await vm.Send().WaitAsync(timeout.Token);
        if (!questionBeforeTurnEnds) await changes.Writer.WriteAsync(State(false, Asked('a', Instructions)), timeout.Token);
        await UntilAsync(() => vm.Transcript.Find("q:" + AskedId('a')) != null);

        var alert = Assert.Single(Notices(vm));
        Assert.Equal(TranscriptKind.Error, alert.Kind);
        Assert.StartsWith(Instructions, alert.Text);
        Assert.True(alert.Text.IndexOf(PauseReason, StringComparison.Ordinal) > Instructions.Length);
        Assert.EndsWith("Reply in this chat to resume the run.", alert.Text);
        Assert.DoesNotContain("Next step:", alert.Text);
        Assert.True(vm.NeedsInput(Chat));

        // Reopening rebuilds the same single alert.
        vm.Selected = vm.Chats.Single(c => c.Id == "other-chat");
        await vm.HistoryLoaded;
        Assert.Empty(Notices(vm));
        vm.Selected = vm.Chats.Single(c => c.Id == Chat);
        await vm.HistoryLoaded;
        Assert.StartsWith(Instructions, Assert.Single(Notices(vm)).Text);

        // A reply resumes the run; the question closes only when the agent closes it.
        vm.Draft = "rotated";
        await vm.Send().WaitAsync(timeout.Token);
        alert = Assert.Single(Notices(vm));
        Assert.Contains("You replied.", alert.Text);
        Assert.DoesNotContain("no longer pending", alert.Text);
        Assert.True(vm.NeedsInput(Chat));
        await changes.Writer.WriteAsync(new() { ConversationId = Chat, ClosedId = AskedId('a') }, timeout.Token);
        await UntilAsync(() => alert.Text.Contains("*Question no longer pending.*", StringComparison.Ordinal));
        Assert.StartsWith(Instructions, alert.Text);
        Assert.Contains(PauseReason, alert.Text);
        await UntilAsync(() => !vm.NeedsInput(Chat));
        Assert.Same(alert, Assert.Single(Notices(vm)));
    }

    [Theory]
    [InlineData("older turn")]
    [InlineData("chained turn")]
    [InlineData("later turn")]
    [InlineData("other source")]
    [InlineData("two questions")]
    [InlineData("withdrawn question")]
    public async Task PauseStaysSeparateFromQuestionsItCannotBeTiedTo(string scenario)
    {
        var changes = Channel.CreateUnbounded<Wire.InputRequestState>();
        await StartAsync(new(State(true)) { Changes = changes, Turn = async (response, send, token) =>
        {
            if (send.Input == "before") await AskAsync(response, 'a', token);
            else if (scenario == "later turn")
            {
                await BlockAsync(response, token);
                await DoneAsync(response, token);
                await AskAsync(response, 'a', token);
            }
            else
            {
                if (scenario is "chained turn" or "two questions" or "withdrawn question") await AskAsync(response, 'a', token);
                if (scenario == "chained turn") await DoneAsync(response, token);
                await BlockAsync(response, token);
                if (scenario == "two questions") await AskAsync(response, 'b', token);
            }
            await DoneAsync(response, token);
        } });
        var vm = await LoadAsync();
        await changes.Writer.WriteAsync(scenario == "two questions"
            ? State(false, Asked('a', "First?"), Asked('b', "Second?")) : State(false, Asked('a', "First?")), timeout.Token);
        if (scenario == "older turn")
        {
            vm.Draft = "before";
            await vm.Send().WaitAsync(timeout.Token);
        }
        vm.Draft = "go";
        await vm.Send().WaitAsync(timeout.Token);
        await UntilAsync(() => vm.Transcript.Find("q:" + AskedId('a')) != null);
        if (scenario == "withdrawn question")
        {
            await changes.Writer.WriteAsync(new() { ConversationId = Chat, ClosedId = AskedId('a') }, timeout.Token);
            await UntilAsync(() => vm.Transcript.Find("q:" + AskedId('a'))!.Text.Contains("no longer pending"));
        }
        var notices = Notices(vm);
        var pause = Assert.Single(notices, r => r.Kind == TranscriptKind.Error);
        Assert.StartsWith(PauseReason, pause.Text);
        Assert.Contains("Next step:", pause.Text);
        Assert.DoesNotContain("First?", pause.Text);
        Assert.Equal(scenario == "two questions" ? new[] { "First?", "Second?" }
            : scenario == "withdrawn question" ? ["First?\n\n*Question no longer pending.*"] : ["First?"],
            notices.Where(r => r.Kind == TranscriptKind.Info).Select(r => r.Text).Order());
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
