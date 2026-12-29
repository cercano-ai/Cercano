using System.Runtime.CompilerServices;
using System.Text.Json;
using Xunit;
using Xunit.Abstractions;

namespace Cercano.Desktop.Tests;

public sealed class WorkspaceConcurrentChatTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static readonly ChatSummary A = new("chat-a", "Chat A", "", "");
    private static readonly ChatSummary B = new("chat-b", "Chat B", "", "");
    private const string PromptA = "prompt for A";
    private const string PromptB = "prompt for B";

    [Fact]
    public async Task IdleOwnerSurvivesOpeningAnotherChat()
    {
        using var a = new DelayedSession(A.Id, [A]);
        using var b = new DelayedSession(B.Id, [A, B]);
        IAgentSession adopted = a;
        var resumeRequests = new List<string>();
        var vm = new WorkspaceViewModel
        {
            AcquireChat = _ => Task.FromResult<IAgentSession>(b),
            ResumeOwner = (id, _) => { resumeRequests.Add(id); throw new InvalidOperationException(); },
            AdoptChat = session => adopted = session
        };
        await vm.LoadAsync(a, "test", default);
        await vm.HistoryLoaded.WaitAsync(Timeout);
        Assert.True(await vm.StartChat().WaitAsync(Timeout));
        Assert.False(a.Disposed);
        Assert.Same(a, Assert.Single(vm.RetainedSessions));
        Assert.Same(b, adopted);

        vm.Selected = A;
        await vm.HistoryLoaded.WaitAsync(Timeout);
        Assert.Same(a, adopted);
        Assert.Null(vm.ComposerAccessStatus);
        Assert.False(vm.CanResumeChat);
        a.Finish.SetResult();
        vm.Draft = PromptA;
        await vm.Submit().WaitAsync(Timeout);
        Assert.Equal((A.Id, PromptA), (Assert.Single(a.Requests).Chat, a.Requests[0].Prompt));
        Assert.Empty(b.Requests);
        Assert.Empty(resumeRequests);

        Assert.Same(b, Assert.Single(vm.RetainedSessions));
        vm.DisposeRetainedSessions();
        Assert.True(b.Disposed);
        Assert.False(a.Disposed); // The window disposes its foreground session separately.
        Assert.Empty(vm.RetainedSessions);
    }

    [Fact]
    public Task NewChatCanSendWhileChatAStreams() => SendWhileAStreams(create: true);

    [Fact]
    public Task ExistingChatResumesOnSubmitWhileChatAStreams() => SendWhileAStreams(create: false);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BackgroundQueueAndApprovalStayWithOwner(bool drainInBackground)
    {
        using var a = new DelayedSession(A.Id, [A]) { Ask = true };
        using var b = new DelayedSession(B.Id, [A, B]);
        var vm = new WorkspaceViewModel
        {
            AcquireChat = _ => Task.FromResult<IAgentSession>(b),
            AdoptChat = _ => { }
        };
        await vm.LoadAsync(a, "test", default);
        await vm.HistoryLoaded.WaitAsync(Timeout);
        vm.Draft = PromptA;
        var sendA = vm.Submit();
        var rowsA = vm.Transcript;
        var approval = Assert.IsType<ToolPrompt>(vm.CurrentPrompt);
        vm.Draft = "follow up";
        await vm.Submit().WaitAsync(Timeout);
        Assert.Single(vm.QueuedPrompts);
        Assert.True(await vm.StartChat());
        await vm.HistoryLoaded.WaitAsync(Timeout);
        vm.Draft = PromptB;
        var sendB = vm.Submit();
        var rowsB = vm.Transcript;
        Assert.True(vm.NeedsInput(A.Id));
        Assert.Null(vm.CurrentPrompt);
        await approval.AllowOnce();
        Assert.Empty(a.Decisions);
        Assert.Empty(vm.QueuedPrompts);
        if (drainInBackground)
        {
            a.Finish.SetResult();
            await sendA.WaitAsync(Timeout);
            Assert.Equal(new[] { PromptA, "follow up" }, a.Requests.Select(r => r.Prompt));
            Assert.False(a.Disposed);
            Assert.Same(a, Assert.Single(vm.RetainedSessions));
            Assert.Same(rowsB, vm.Transcript);
            Assert.Equal("partial chat-b", rowsB[1].Text);
            Assert.False(vm.HasPendingInput);
            Assert.False(sendB.IsCompleted);
            vm.Selected = A;
            await vm.HistoryLoaded.WaitAsync(Timeout);
            Assert.Null(vm.ComposerAccessStatus);
            vm.Draft = "after background completion";
            await vm.Submit().WaitAsync(Timeout);
            Assert.Equal((A.Id, "after background completion"), (a.Requests.Last().Chat, a.Requests.Last().Prompt));
            Assert.False(Assert.Single(b.Requests).Token.IsCancellationRequested);
            vm.Selected = B;
            Assert.Same(rowsB, vm.Transcript);
            vm.Stop();
        }
        else
        {
            vm.Selected = A;
            Assert.Same(rowsA, vm.Transcript);
            Assert.Same(approval, vm.CurrentPrompt);
            await approval.AllowOnce();
            Assert.Equal(A.Id, Assert.Single(a.Decisions));
            Assert.Empty(b.Decisions);
            vm.Stop(); // Steer A to its queued prompt, never stop B.
            a.Finish.SetResult();
            await sendA.WaitAsync(Timeout);
            Assert.True(a.Requests[0].Token.IsCancellationRequested);
            Assert.Equal(2, a.Requests.Count);
            Assert.False(Assert.Single(b.Requests).Token.IsCancellationRequested);
            b.Finish.SetCanceled();
        }
        await sendB.WaitAsync(Timeout);
        var background = drainInBackground ? a : b;
        Assert.Same(background, Assert.Single(vm.RetainedSessions));
        Assert.False(background.Disposed);
        if (!drainInBackground)
        {
            // Cancellation still requires the saved-history check, but not a resume.
            vm.Selected = B;
            await vm.HistoryLoaded.WaitAsync(Timeout);
            Assert.Null(vm.ComposerAccessStatus);
            Assert.False(vm.CanResumeChat);
            vm.Selected = A;
        }
        vm.DisposeRetainedSessions();
        Assert.True(background.Disposed);
        Assert.False((drainInBackground ? b : a).Disposed);
        Assert.Empty(vm.RetainedSessions);
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("wrong pin")]
    [InlineData("selection changed")]
    [InlineData("draft edited")]
    [InlineData("history failed")]
    [InlineData("dispatch failed")]
    public async Task FailedOrStaleResumeNeverConsumesDraft(string scenario)
    {
        using var a = new DelayedSession(A.Id, [A, B]);
        using var b = new DelayedSession(scenario == "wrong pin" ? "other" : B.Id, [A, B])
            { FailHistory = scenario == "history failed", FailDispatch = scenario == "dispatch failed" };
        var acquisition = new TaskCompletionSource<IAgentSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = new WorkspaceViewModel { ResumeOwner = (_, _) => acquisition.Task, AdoptChat = _ => { } };
        await vm.LoadAsync(a, "test", default);
        await vm.HistoryLoaded.WaitAsync(Timeout);
        a.BHistory.SetResult();
        vm.Selected = B;
        await vm.HistoryLoaded.WaitAsync(Timeout);
        var draft = PromptB + vm.RegisterImages([new SavedBlock("", "image/png", [1, 2, 3])]);
        vm.Draft = draft;
        var image = Assert.Single(vm.Thumbnails);
        Assert.True(vm.CanSubmit);
        var pending = vm.Submit();
        if (scenario == "selection changed") { vm.Selected = A; vm.Selected = B; }
        if (scenario == "draft edited")
        {
            draft += " edited";
            vm.Draft = draft;
        }
        if (scenario == "refused") acquisition.SetException(new IOException("private"));
        else acquisition.SetResult(b);
        await pending.WaitAsync(Timeout);
        Assert.Empty(a.Requests);
        if (scenario == "dispatch failed") Assert.Equal((B.Id, draft), (Assert.Single(b.Requests).Chat, b.Requests[0].Prompt));
        else Assert.Empty(b.Requests);
        Assert.Equal(draft, vm.Draft);
        Assert.Same(image, Assert.Single(vm.Thumbnails));
        if (scenario == "selection changed" || scenario == "wrong pin") Assert.True(b.Disposed);
        if (scenario is "history failed" or "dispatch failed")
        {
            Assert.False(vm.CanSubmit);
            Assert.Equal("Read-only · check saved messages first", vm.ComposerAccessStatus);
        }
    }

    private async Task SendWhileAStreams(bool create)
    {
        using var a = new DelayedSession(A.Id, create ? [A] : [A, B]);
        using var b = new DelayedSession(B.Id, [A, B]);
        var acquisition = new TaskCompletionSource<IAgentSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var root = Directory.CreateTempSubdirectory("concurrent-chat-tests-");
        var diagnostics = new InteractionDiagnostics(() => root.FullName);
        IAgentSession adopted = a;
        var acquireCalls = 0;
        var resumeRequests = new List<string>();
        var vm = new WorkspaceViewModel
        {
            Diagnostics = diagnostics,
            AcquireChat = token => { acquireCalls++; return acquisition.Task.WaitAsync(token); },
            ResumeOwner = (id, token) => { resumeRequests.Add(id); return acquisition.Task.WaitAsync(token); },
            AdoptChat = session => adopted = session
        };
        Task sendA = Task.CompletedTask, sendB = Task.CompletedTask;
        try
        {
            await vm.LoadAsync(a, "test", default);
            await vm.HistoryLoaded.WaitAsync(Timeout);
            vm.Draft = PromptA;
            Assert.True(vm.CanSend);
            sendA = vm.Submit();
            var rowsA = vm.Transcript;
            var requestA = Assert.Single(a.Requests);
            Assert.Equal((A.Id, PromptA), (requestA.Chat, requestA.Prompt));
            Assert.True(vm.CanStop);
            Assert.True(rowsA[1].IsStreaming);
            Assert.Equal("partial chat-a", rowsA[1].Text);
            Assert.False(sendA.IsCompleted);

            var canStart = vm.CanStartSidebarChat;
            bool? created = null;
            if (create)
            {
                var start = vm.StartChat(); // Same guarded action as the sidebar button.
                acquisition.SetResult(b);
                created = await start.WaitAsync(Timeout);
                Assert.True(created);
            }
            else
            {
                vm.Sidebar.Single(entry => entry.Chat?.Id == B.Id && !entry.HasProjectCopy).Open();
                a.BHistory.SetResult();
                await vm.HistoryLoaded.WaitAsync(Timeout);
                Assert.True(vm.CanResumeChat);
                Assert.Empty(resumeRequests);
            }

            await vm.HistoryLoaded.WaitAsync(Timeout);
            vm.Draft = PromptB;
            Assert.True(vm.CanSubmit);
            var selectedAtSubmit = vm.Selected?.Id;
            var beforeSubmit = Probe();
            sendB = vm.Submit();
            if (!create)
            {
                Assert.False(vm.CanSubmit);
                Assert.Equal("Resuming chat…", vm.ComposerAccessStatus);
                await vm.Submit().WaitAsync(Timeout);
                Assert.Empty(b.Requests);
                acquisition.SetResult(b);
                await b.Streaming.Task.WaitAsync(Timeout);
            }
            Assert.Same(b, adopted);
            var afterSubmit = Probe();

            var rowsB = vm.Transcript;
            Assert.False(sendB.IsCompleted);
            Assert.False(sendA.IsCompleted);
            Assert.True(rowsB[1].IsStreaming);
            vm.Selected = vm.Chats.Single(chat => chat.Id == A.Id);
            await vm.HistoryLoaded.WaitAsync(Timeout);
            Assert.Same(a, adopted);
            Assert.Same(rowsA, vm.Transcript);
            Assert.True(vm.CanStop);
            Assert.False(vm.CanResumeChat);
            Assert.False(b.Disposed);
            vm.Selected = vm.Chats.Single(chat => chat.Id == B.Id);
            await vm.HistoryLoaded.WaitAsync(Timeout);
            Assert.Same(b, adopted);
            Assert.Same(rowsB, vm.Transcript);
            Assert.Equal(create ? 1 : 0, acquireCalls);
            Assert.Equal(create ? Array.Empty<string>() : [B.Id], resumeRequests);
            b.Finish.SetResult();
            await sendB.WaitAsync(Timeout);

            // Reopen A while its transport is still held and B's submit has ended.
            vm.Selected = vm.Chats.Single(chat => chat.Id == A.Id);
            Assert.Same(a, adopted);
            Assert.False(b.Disposed);
            Assert.Same(b, Assert.Single(vm.RetainedSessions));
            var aStillRunning = vm.CanStop && !sendA.IsCompleted && !requestA.Token.IsCancellationRequested && !a.Disposed;
            var queueA = vm.QueuedPrompts.ToArray();

            await diagnostics.CompleteAsync().WaitAsync(Timeout);
            var records = File.ReadLines(Path.Combine(root.FullName, "Cercano", "Diagnostics", InteractionDiagnostics.FileName))
                .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
            var submit = records.Last(record => record.GetProperty("event").GetString() == "submit");
            var selection = submit.GetProperty("scope").GetProperty("selection").GetGuid();
            var lastComposer = records.Last(record => record.GetProperty("event").GetString() == "composerState" &&
                record.GetProperty("scope").GetProperty("selection").GetGuid() == selection);
            output.WriteLine($"CanStartSidebarChat={canStart}; StartChat result={created?.ToString() ?? "n/a"}; " +
                $"acquire calls={acquireCalls}; resume requests=[{string.Join(", ", resumeRequests)}]");
            output.WriteLine($"Before submit: {beforeSubmit}\nAfter submit: {afterSubmit}");
            output.WriteLine($"Submit diagnostic: {submit.GetProperty("outcome").GetString()} {submit.GetProperty("state")}");
            output.WriteLine($"Last composer state for submit selection: {lastComposer.GetProperty("state")}");
            output.WriteLine($"A after B submit: running={aStillRunning}; cancelled={requestA.Token.IsCancellationRequested}; " +
                $"disposed={a.Disposed}; same transcript={ReferenceEquals(rowsA, vm.Transcript)}; queue=[{string.Join(", ", queueA)}]");

            Assert.True(aStillRunning, "A must keep running after the B submit.");
            Assert.Same(rowsA, vm.Transcript);
            Assert.True(rowsA[1].IsStreaming);
            Assert.Equal("partial chat-a", rowsA[1].Text);
            Assert.Multiple(
                () => Assert.Equal(B.Id, selectedAtSubmit),
                () => Assert.Equal(new[] { (B.Id, PromptB) }, b.Requests.Select(request => (request.Chat, request.Prompt))),
                () => Assert.Equal(new[] { (A.Id, PromptA) }, a.Requests.Select(request => (request.Chat, request.Prompt))),
                () => Assert.Empty(queueA),
                () => Assert.NotSame(rowsA, rowsB));
            Assert.Contains(Enumerable.Range(0, rowsB.Count).Select(i => rowsB[i]),
                row => row.Kind == TranscriptKind.Assistant && row.Text == "partial chat-b done" && !row.IsStreaming);
        }
        finally
        {
            acquisition.TrySetResult(b);
            a.BHistory.TrySetResult();
            a.Finish.TrySetResult();
            b.Finish.TrySetResult();
            try { await Task.WhenAll(sendA, sendB, vm.HistoryLoaded, diagnostics.CompleteAsync()).WaitAsync(Timeout); }
            finally { vm.DisposeRetainedSessions(); root.Delete(recursive: true); }
        }

        string Probe() => $"selected={vm.Selected?.Id}; pinned transport={(adopted as ITurnSession)?.PinnedConversation}; " +
            $"ChangingChat={vm.ChangingChat}; history complete={vm.HistoryLoaded.IsCompleted}; CanResumeChat={vm.CanResumeChat}; " +
            $"CanSend={vm.CanSend}; CanSubmit={vm.CanSubmit}; CanStop={vm.CanStop}; " +
            $"draft='{vm.Draft}'; queue=[{string.Join(", ", vm.QueuedPrompts)}]; " +
            $"requests A=[{Describe(a)}], B=[{Describe(b)}]";
    }

    private static string Describe(DelayedSession session) =>
        string.Join(", ", session.Requests.Select(request => $"{request.Chat}: {request.Prompt}"));

    private sealed class DelayedSession(string pinned, IReadOnlyList<ChatSummary> chats) : IAgentSession, IImageTurnSession, IPromptSession
    {
        public bool FailDispatch { get; init; }
        public bool FailHistory { get; init; }
        public TaskCompletionSource Streaming { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            IReadOnlyList<Agent.InlineImage> images, CancellationToken token) => SendAsync(id, text, token);
        public bool Ask { get; init; }
        public List<string> Decisions { get; } = [];
        public Task<bool> DecideAsync(string chat, string tool, string prompt, bool allow,
            Google.Protobuf.ByteString proof, CancellationToken token)
        {
            Decisions.Add(chat);
            return Task.FromResult(true);
        }

        public string PinnedConversation => pinned;
        public TaskCompletionSource BHistory { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<(string Chat, string Prompt, CancellationToken Token)> Requests { get; } = [];
        public bool Disposed { get; private set; }

        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            Requests.Add((id, text, token));
            if (FailDispatch) throw new IOException();
            if (id != pinned) throw new InvalidOperationException("Wrong pinned conversation.");
            yield return new() { TokenDelta = new() { Content = $"partial {pinned}" } };
            if (Ask && Requests.Count == 1)
                yield return new() { PermissionRequired = new() { ToolName = "test", ToolUseId = "tool",
                    InputRequestId = "request", SupportsExactDecision = true } };
            Streaming.TrySetResult();
            await Finish.Task.WaitAsync(token);
            yield return new() { FinalResponse = new() { Output = $"partial {pinned} done" } };
        }

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            if (FailHistory) throw new IOException();
            if (pinned == A.Id && id == B.Id) await BHistory.Task.WaitAsync(token);
            yield break;
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult(chats);
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose()
        {
            Disposed = true;
            if (Requests.Count > 0) Finish.TrySetException(new IOException("Transport detached."));
        }
    }
}
