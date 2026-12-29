using System.Runtime.CompilerServices;
using Grpc.Core;
using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class WorkspaceSessionModelTests
{
    [Theory]
    [InlineData(true, true, 1)]
    [InlineData(true, false, 0)]
    [InlineData(false, true, 0)]
    public async Task RequiresConfirmationAndCapabilityWithoutChangingWorkspace(bool supported, bool confirm, int writes)
    {
        using var agent = new ModelSession { Supported = supported };
        var vm = await LoadAsync(agent);
        vm.Draft = "keep this draft";
        var rows = vm.Transcript;
        var selected = vm.Selected;
        await vm.PickSessionModelAsync((offer, _) =>
        {
            Assert.Equal(supported, offer.SupportsOwnedChange);
            Assert.False(vm.CanPickSessionModel);
            return Task.FromResult(confirm ? offer.Choices[0] : null);
        });
        Assert.Equal(writes, agent.Writes);
        Assert.Equal(("mine", "/owner/project"), Assert.Single(agent.Reads));
        Assert.Same(rows, vm.Transcript);
        Assert.Same(selected, vm.Selected);
        Assert.Equal("keep this draft", vm.Draft);
        Assert.True(vm.CanPickSessionModel);
    }

    [Fact]
    public async Task OnlyHydratedPinnedOwnerCanPick()
    {
        var hydrate = Gate();
        using var agent = new ModelSession { Hydrate = hydrate };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(agent, "test", default);
        Assert.False(vm.CanPickSessionModel);
        await vm.PickSessionModelAsync((_, _) => throw new InvalidOperationException());
        Assert.Empty(agent.Reads);
        hydrate.SetResult();
        await vm.HistoryLoaded;
        Assert.True(vm.CanPickSessionModel);
        vm.Selected = vm.Chats.Single(c => c.Id == "other");
        await vm.HistoryLoaded;
        Assert.False(vm.CanPickSessionModel);
        vm.NewChat();
        await vm.HistoryLoaded;
        vm.Draft = "hello";
        var send = vm.Send();
        Assert.True(vm.CanPickSessionModel); // A change made now reaches the next turn.
        vm.Stop();
        await send;
        Assert.False(vm.CanPickSessionModel); // An interrupted turn requires history recovery.
        using var unpinned = new ModelSession { PinnedConversation = null };
        vm = await LoadAsync(unpinned);
        vm.Selected = vm.Chats.First();
        await vm.HistoryLoaded;
        Assert.False(vm.CanPickSessionModel);
    }

    [Theory]
    [InlineData("status")]
    [InlineData("confirmation")]
    [InlineData("write")]
    [InlineData("lifetime")]
    public async Task CancelsStaleWorkWithoutPublishingResults(string stage)
    {
        var gate = Gate();
        using var lifetime = new CancellationTokenSource();
        using var agent = new ModelSession { ReadGate = stage == "status" ? gate : null, WriteGate = stage == "write" ? gate : null };
        var vm = await LoadAsync(agent, lifetime.Token);
        var confirmations = 0;
        var picker = vm.PickSessionModelAsync(async (offer, _) =>
        {
            confirmations++;
            if (stage is "confirmation" or "lifetime") await gate.Task; // Ignore cancellation to exercise stale-result checks.
            return offer.Choices[0];
        });
        if (stage == "lifetime") lifetime.Cancel();
        else
        {
            vm.Selected = vm.Chats.Single(c => c.Id == "other");
            await vm.HistoryLoaded;
            vm.NewChat();
            await vm.HistoryLoaded; // Returning to the original chat must not revive the old request.
        }
        var status = vm.Status;
        Assert.True(agent.ReadToken.IsCancellationRequested);
        gate.SetResult();
        await picker;
        Assert.Equal(stage == "status" ? 0 : 1, confirmations);
        Assert.Equal(stage == "write" ? 1 : 0, agent.Writes);
        Assert.Equal(status, vm.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SuppressesRawAgentErrors(bool duringWrite)
    {
        using var agent = new ModelSession { FailRead = !duringWrite, FailWrite = duringWrite };
        var vm = await LoadAsync(agent);
        await vm.PickSessionModelAsync((offer, _) => Task.FromResult<SessionModelChoice?>(offer.Choices[0]));
        Assert.DoesNotContain("private-agent-detail", vm.Status);
        Assert.Contains(duringWrite ? "not confirmed" : "Could not read", vm.Status);
        Assert.Equal(duringWrite ? 1 : 0, agent.Writes);
        Assert.True(vm.CanPickSessionModel);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)] // Once submitted, dismissing does not abandon the change.
    public async Task DismissalAbandonsOnlyAnUnsubmittedChoice(bool submitted, int writes)
    {
        var gate = Gate();
        using var dismissed = new CancellationTokenSource();
        using var agent = new ModelSession { WriteGate = submitted ? gate : null };
        var vm = await LoadAsync(agent);
        var picker = vm.PickSessionModelAsync(async (offer, _) =>
        {
            if (!submitted) await gate.Task;
            return offer.Choices[0];
        }, dismissed.Token);
        dismissed.Cancel();
        gate.SetResult();
        var outcome = await picker;
        Assert.Equal(writes, agent.Writes);
        Assert.Null(outcome.Error);
        Assert.Equal(submitted, outcome.Saved != null);
        Assert.Equal(submitted, vm.HasSessionModelOverride);
        Assert.True(vm.CanPickSessionModel);
    }

    [Fact]
    public async Task OverrideIsShownOnlyWhileKnownAndOnlyInItsChat()
    {
        using var agent = new ModelSession { ModelTool = true };
        var vm = await LoadAsync(agent);
        Assert.Equal("Main chat model", vm.SessionModelTip);
        await vm.PickSessionModelAsync((offer, _) => Task.FromResult<SessionModelChoice?>(offer.Choices[0]));
        Assert.True(vm.HasSessionModelOverride);
        Assert.Equal("Main chat model: profile / new (set for this chat)", vm.SessionModelTip);
        vm.Selected = vm.Chats.Single(c => c.Id == "other");
        await vm.HistoryLoaded;
        Assert.False(vm.HasSessionModelOverride);
        Assert.Equal("Main chat model", vm.SessionModelTip);
        vm.NewChat();
        await vm.HistoryLoaded;
        Assert.True(vm.HasSessionModelOverride);
        // The agent's own session_model tool can change it, so the last read no longer counts.
        vm.Draft = "switch model";
        var send = vm.Send();
        Assert.False(vm.HasSessionModelOverride);
        Assert.Equal("Main chat model", vm.SessionModelTip);
        vm.Stop();
        await send;
    }

    [Theory]
    [InlineData("picker", "Close the chat model picker before starting a new chat.")]
    [InlineData("repo", "Wait for the development checkout to be found before starting a new chat.")]
    public async Task TransientBlockersOnlyDisableNewChatAndNameTheirOwnReason(string blocker, string reason)
    {
        using var agent = new ModelSession();
        var acquisitions = 0;
        var vm = new WorkspaceViewModel
        {
            AcquireChat = _ => { acquisitions++; return Task.FromException<IAgentSession>(new IOException()); },
            AdoptChat = _ => { }
        };
        await vm.LoadAsync(agent, "test", default);
        await vm.HistoryLoaded;
        var connected = vm.Status;
        var release = Gate();
        Task? picker = null;
        var repo = typeof(WorkspaceViewModel).GetField("resolvingRepo",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var update = typeof(WorkspaceViewModel).GetMethod("UpdateActions",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        if (blocker == "picker") picker = vm.PickSessionModelAsync(async (_, _) => { await release.Task; return null; });
        else { repo.SetValue(vm, true); update.Invoke(vm, null); }

        Assert.False(vm.CanStartSidebarChat);
        Assert.Null(vm.SidebarNewChatFeedback); // Nothing unsolicited in the sidebar.
        Assert.Equal(reason, vm.SidebarNewChatHelp);
        Assert.Equal(connected, vm.Status);
        Assert.False(await vm.StartChat());
        Assert.Equal(reason, vm.Status); // Direct attempt: specific reason only.
        Assert.Null(vm.SidebarNewChatFeedback);
        Assert.Equal(0, acquisitions);

        if (picker != null) { release.SetResult(); await picker; }
        else { repo.SetValue(vm, false); update.Invoke(vm, null); }
        Assert.True(vm.CanStartSidebarChat);
        Assert.Null(vm.SidebarNewChatFeedback);
        Assert.Null(vm.SidebarNewChatHelp);
        Assert.Equal(connected, vm.Status); // The stale refusal is cleared on dismissal.

        // A real failed start still reports in the sidebar.
        Assert.False(await vm.StartChat());
        Assert.Equal(1, acquisitions);
        Assert.Equal("Could not confirm a new chat. Check the agent before trying again.", vm.SidebarNewChatFeedback);
    }

    private static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task<WorkspaceViewModel> LoadAsync(ModelSession agent, CancellationToken token = default)
    {
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(agent, "test", token);
        await vm.HistoryLoaded;
        return vm;
    }

    private sealed class ModelSession : IAgentSession, ITurnSession, ISessionModelSession
    {
        public string? PinnedConversation { get; init; } = "mine";
        public bool Supported { get; init; } = true;
        public TaskCompletionSource? Hydrate { get; init; }
        public TaskCompletionSource? ReadGate { get; init; }
        public TaskCompletionSource? WriteGate { get; init; }
        public bool ModelTool { get; init; }
        public bool FailRead { get; init; }
        public bool FailWrite { get; init; }
        public int Writes { get; private set; }
        public CancellationToken ReadToken { get; private set; }
        public List<(string, string)> Reads { get; } = [];
        public async Task<SessionModelOffer> ReadSessionModelAsync(string id, string workDir, CancellationToken token)
        {
            Reads.Add((id, workDir));
            ReadToken = token;
            if (ReadGate != null) await ReadGate.Task;
            if (FailRead) throw new RpcException(new(StatusCode.PermissionDenied, "private-agent-detail"));
            return new(new(new("profile", "old"), null, [new("economy", "new")]), Supported, async (_, _) =>
            {
                Writes++;
                if (WriteGate != null) await WriteGate.Task;
                if (FailWrite) throw new RpcException(new(StatusCode.Unavailable, "private-agent-detail"));
                return new(new("profile", "new"), new("profile", "new"), null);
            });
        }
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>(
            [new("mine", "Owner", "/owner/project", ""), new("other", "Other", "/other/project", "")]);
        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            if (Hydrate != null) await Hydrate.Task.WaitAsync(token);
            yield break;
        }
        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            if (ModelTool) yield return new() { ToolUseStart = new() { ToolUseId = "t", ToolName = "session_model" } };
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            yield break;
        }
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
