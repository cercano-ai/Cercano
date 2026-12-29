using System.Runtime.CompilerServices;
using Grpc.Core;
using Xunit;

namespace Cercano.Desktop.Tests;

// The model control stays available while its own chat replies. The agent reads the
// override once when a turn starts, so a change lands on the next main turn only.
public sealed class WorkspaceActiveModelTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangeDuringATurnReachesOnlyTheQueuedTurn(bool clear)
    {
        using var agent = new TurnModels { Route = clear ? "small" : null };
        var (vm, running) = await BusyAsync(agent);
        Assert.True(vm.CanStop);
        Assert.True(vm.CanPickSessionModel);
        vm.Draft = "two";
        await vm.Submit();

        await vm.PickSessionModelAsync((offer, _) => Pick(offer, clear));

        Assert.Equal(1, agent.Writes);
        Assert.Contains("next message", vm.Status);
        Assert.False(agent.Tokens[0].IsCancellationRequested);
        Assert.Single(agent.Turns);
        Assert.Equal(["two"], vm.QueuedPrompts);
        Assert.True(vm.CanStop);
        Assert.True(vm.CanPickSessionModel);

        agent.Finish(0);
        await Eventually(() => agent.Turns.Count == 2);
        Assert.Equal([("one", clear ? "small" : null), ("two", clear ? null : "small")], agent.Turns);
        agent.Finish(1);
        await running.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(vm.CanPickSessionModel);
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("stop")]
    [InlineData("steer")]
    public async Task QueuedTurnWaitsForAConfirmedChoiceStillBeingSaved(string ending)
    {
        using var agent = new TurnModels { WriteGate = Gate() };
        var (vm, running) = await BusyAsync(agent);
        vm.Draft = "two";
        await vm.Submit();
        var picker = vm.PickSessionModelAsync((offer, _) => Pick(offer, false));
        await Eventually(() => agent.Writes == 1);

        if (ending == "complete") agent.Finish(0);
        else if (ending == "stop") vm.Stop();
        else await vm.Submit();
        await Eventually(() => agent.Ended == 1);
        await Task.Delay(50);
        Assert.Single(agent.Turns);
        Assert.Equal(["two"], vm.QueuedPrompts);

        agent.WriteGate.SetResult();
        await picker;
        await Eventually(() => agent.Turns.Count == 2);
        Assert.Equal(("two", "small"), agent.Turns[1]);
        agent.Finish(1);
        await running.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task FailedChangeDoesNotStrandTheQueue()
    {
        using var agent = new TurnModels { WriteGate = Gate(), FailWrite = true };
        var (vm, running) = await BusyAsync(agent);
        vm.Draft = "two";
        await vm.Submit();
        var picker = vm.PickSessionModelAsync((offer, _) => Pick(offer, false));
        await Eventually(() => agent.Writes == 1);
        agent.Finish(0);
        agent.WriteGate.SetResult();
        await picker;
        Assert.Contains("not confirmed", vm.Status);
        await Eventually(() => agent.Turns.Count == 2);
        Assert.Equal(("two", null), agent.Turns[1]);
        agent.Finish(1);
        await running.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task OpenPickerNeitherHoldsTheQueueNorClosesWhenTheNextTurnStarts()
    {
        using var agent = new TurnModels();
        var (vm, running) = await BusyAsync(agent);
        vm.Draft = "two";
        await vm.Submit();
        var choose = Gate();
        CancellationToken dialog = default;
        var picker = vm.PickSessionModelAsync(async (offer, token) =>
        {
            dialog = token;
            await choose.Task;
            return await Pick(offer, false);
        });
        agent.Finish(0);
        await Eventually(() => agent.Turns.Count == 2);
        Assert.False(dialog.IsCancellationRequested);
        choose.SetResult();
        await picker;
        Assert.Equal(1, agent.Writes);
        Assert.Equal(("two", null), agent.Turns[1]); // Already running: unchanged.
        agent.Finish(1);
        await running.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task StoppingTheTurnDoesNotCancelASubmittedChange()
    {
        using var agent = new TurnModels { WriteGate = Gate() };
        var (vm, running) = await BusyAsync(agent);
        var picker = vm.PickSessionModelAsync((offer, _) => Pick(offer, false));
        await Eventually(() => agent.Writes == 1);
        vm.Stop();
        await running.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(agent.WriteToken.IsCancellationRequested);
        agent.WriteGate.SetResult();
        await picker;
        Assert.Equal("small", agent.Route);
        Assert.Contains("next message", vm.Status);
        Assert.False(vm.CanPickSessionModel); // History recovery still comes first.
    }

    [Fact]
    public async Task LeavingTheWorkingChatCancelsThePickerAndNeverChangesAnotherChat()
    {
        using var agent = new TurnModels();
        var (vm, running) = await BusyAsync(agent);
        var choose = Gate();
        var picker = vm.PickSessionModelAsync(async (offer, _) => { await choose.Task; return await Pick(offer, false); });
        vm.Selected = vm.Chats.Single(c => c.Id == "other");
        await vm.HistoryLoaded;
        choose.SetResult();
        await picker;
        Assert.Equal(0, agent.Writes);
        Assert.False(vm.CanPickSessionModel);
        Assert.False(agent.Tokens[0].IsCancellationRequested);
        agent.Finish(0);
        await running.WaitAsync(TimeSpan.FromSeconds(3));
    }

    private static Task<SessionModelChoice?> Pick(SessionModelOffer offer, bool clear) =>
        Task.FromResult<SessionModelChoice?>(offer.Choices.Single(c => c.Tier == null == clear));

    private static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }

    private static async Task<(WorkspaceViewModel Vm, Task Running)> BusyAsync(TurnModels agent)
    {
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(agent, "test", default);
        await vm.HistoryLoaded;
        Assert.True(vm.CanPickSessionModel);
        vm.Draft = "one";
        var running = vm.Submit();
        await Eventually(() => agent.Turns.Count == 1);
        return (vm, running);
    }

    // Like the agent, records the saved route once when each turn starts.
    private sealed class TurnModels : IAgentSession, ITurnSession, ISessionModelSession
    {
        private readonly List<TaskCompletionSource> finishes = [Gate(), Gate(), Gate()];
        public string? PinnedConversation => "mine";
        public string? Route { get; set; }
        public TaskCompletionSource? WriteGate { get; init; }
        public bool FailWrite { get; init; }
        public int Writes { get; private set; }
        public int Ended { get; private set; }
        public CancellationToken WriteToken { get; private set; }
        public List<(string Text, string? Route)> Turns { get; } = [];
        public List<CancellationToken> Tokens { get; } = [];
        public void Finish(int turn) => finishes[turn].SetResult();

        public Task<SessionModelOffer> ReadSessionModelAsync(string id, string workDir, CancellationToken token)
        {
            Assert.Equal("mine", id);
            SessionModelStatus Status() => new(new("profile", Route ?? "normal"),
                Route == null ? null : new("profile", Route), [new("economy", "small")]);
            return Task.FromResult(new SessionModelOffer(Status(), true, async (choice, change) =>
            {
                Writes++;
                WriteToken = change;
                if (WriteGate != null) await WriteGate.Task;
                if (FailWrite) throw new RpcException(new(StatusCode.Unavailable, "private"));
                Route = choice.Tier == null ? null : "small";
                return Status();
            }));
        }

        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            var turn = Turns.Count;
            Tokens.Add(token);
            Turns.Add((text, Route));
            try { await finishes[turn].Task.WaitAsync(token); }
            finally { Ended++; }
            yield return new() { FinalResponse = new() { Output = "done" } };
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>(
            [new("mine", "Owner", "/owner/project", ""), new("other", "Other", "/other/project", "")]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) =>
            AsyncEnumerable.Empty<HistoryPage>();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
