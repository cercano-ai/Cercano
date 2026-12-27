using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Xunit;

namespace Cercano.Desktop.Tests;

/// <summary>Tab accessory glyphs — terminal parity with cli/internal/ui/chat_tabs.go
/// chatTabItems and working_agent_tabs.go.</summary>
public sealed class TaskTabAccessoryTests
{
    [Theory]
    [InlineData("failed", true, "Failed")]
    [InlineData("failed", false, "Failed")]
    [InlineData("running", true, "Working")]
    [InlineData("running", false, "Idle")]      // lost/unverified feed never spins
    [InlineData("safe_paused", true, "BudgetReview")]
    [InlineData("safe_paused", false, "BudgetReview")]
    [InlineData("accepted", true, "Queued")]
    [InlineData("", true, "Idle")]               // unknown status is not running
    [InlineData("mystery", false, "Idle")]
    [InlineData("completed", true, "None")]
    [InlineData("stopped", true, "None")]
    [InlineData("interrupted", false, "None")]
    public void ClassifyFollowsTerminalPriority(string status, bool live, string expected) =>
        Assert.Equal(expected, TaskTabAccessories.Classify(status, live).ToString());

    [Fact]
    public void GlyphsMatchTerminal()
    {
        Assert.Equal("!", TaskTabAccessories.Glyph(TaskTabAccessory.Failed, 0));
        Assert.Equal("⌛", TaskTabAccessories.Glyph(TaskTabAccessory.BudgetReview, 0));
        Assert.Equal("○", TaskTabAccessories.Glyph(TaskTabAccessory.Queued, 0));
        Assert.Equal("•", TaskTabAccessories.Glyph(TaskTabAccessory.Idle, 0));
        Assert.Equal("", TaskTabAccessories.Glyph(TaskTabAccessory.None, 0));
        Assert.Equal("⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏", string.Concat(TaskTabAccessories.Frames));
        Assert.Equal(TimeSpan.FromMilliseconds(80), TaskTabAccessories.FrameInterval);
        Assert.Equal("⠋", TaskTabAccessories.Glyph(TaskTabAccessory.Working, 10));
    }

    [Fact]
    public void FrameIsWallClockEighty()
    {
        var t = DateTimeOffset.FromUnixTimeMilliseconds(80 * 13);
        Assert.Equal(3, TaskTabAccessories.FrameAt(t));
        Assert.Equal(3, TaskTabAccessories.FrameAt(t.AddMilliseconds(79)));
        Assert.Equal(4, TaskTabAccessories.FrameAt(t.AddMilliseconds(80)));
    }

    [Fact]
    public async Task LiveFeedDrivesAccessoryAndLabelKeepsStatus()
    {
        using var session = new Session();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await Until(() => session.Following);

        await session.Publish(Snap("t1", "running"), new() { SnapshotComplete = true });
        await Until(() => vm.TaskTabs.Length == 1 && vm.HasWorkingTaskTabs);
        var tab = vm.TaskTabs[0];
        Assert.Equal("Task 1", tab.Title);
        Assert.Equal("Task 1 · running", tab.Label); // accessible status unchanged
        Assert.Contains(tab.Accessory, TaskTabAccessories.Frames);

        // Frames advance only through the tick and only for working tabs.
        vm.AdvanceTaskTabFrame(DateTimeOffset.FromUnixTimeMilliseconds(80 * 5));
        Assert.Equal("⠴", tab.Accessory);

        await session.Publish(Snap("t1", "safe_paused"));
        await Until(() => tab.Accessory == "⌛");
        Assert.False(vm.HasWorkingTaskTabs);
        Assert.True(tab.AccessoryReview);
        vm.AdvanceTaskTabFrame(DateTimeOffset.FromUnixTimeMilliseconds(80 * 7));
        Assert.Equal("⌛", tab.Accessory);

        await session.Publish(Snap("t1", "running"));
        await Until(() => vm.HasWorkingTaskTabs);

        // Feed loss: liveness unverified, no spinner, static dot.
        session.Fail();
        await Until(() => vm.TaskFeedLost);
        Assert.False(vm.HasWorkingTaskTabs);
        Assert.Equal("•", tab.Accessory);
        Assert.Equal("Task 1 · running", tab.Label);
    }

    private static Agent.TaskSubscriptionEvent Snap(string id, string status) => new()
    {
        Task = new() { TaskId = id, ChildId = "child-" + id, ParentId = "parent", Status = status, Task = "work" }
    };

    private static async Task Until(Func<bool> done)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        while (!done() && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.True(done());
    }

    private sealed class Session : IAgentSession, ITurnSession, ITaskFeed
    {
        private readonly Channel<Agent.TaskSubscriptionEvent> events = Channel.CreateUnbounded<Agent.TaskSubscriptionEvent>();
        private volatile bool following;
        public bool Following => following;
        public string? PinnedConversation => "parent";

        public async Task Publish(params Agent.TaskSubscriptionEvent[] items)
        {
            foreach (var item in items) await events.Writer.WriteAsync(item);
        }
        public void Fail() => events.Writer.TryComplete(new IOException("feed lost"));

        public async IAsyncEnumerable<Agent.TaskSubscriptionEvent> FollowTasksAsync(string parent,
            IReadOnlyDictionary<string, long> cursors, [EnumeratorCancellation] CancellationToken token)
        {
            following = true;
            await foreach (var item in events.Reader.ReadAllAsync(token)) yield return item;
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("parent", "Parent", "", "")]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) =>
            AsyncEnumerable.Empty<HistoryPage>();
        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) =>
            throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
