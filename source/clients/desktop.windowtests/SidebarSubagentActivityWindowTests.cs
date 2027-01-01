using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.WindowTests;

// The sidebar working glyph follows the parent's task lifecycle as well as its
// main turn. An idle parent with a live running sub-agent still shows as working.
// Unverified liveness (restored, lost feed, or a parent that is no longer followed)
// never shows as working.
public sealed class SidebarSubagentActivityWindowTests
{
    [AvaloniaFact]
    public async Task IdleParentWithLiveSubagentStaysWorkingUntilLastTaskEnds()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var session = new Fixture();
        var now = DateTimeOffset.UtcNow;
        var model = new WorkspaceViewModel { TurnClock = () => now };
        await model.LoadAsync(session, "test", deadline.Token);
        var window = new MainWindow { Width = 1200, Height = 800, DataContext = model };
        window.Show();
        Task turn = Task.CompletedTask;
        try
        {
            model.NewChat();
            model.Draft = "Parent chat";
            turn = model.Send();
            var a = model.Selected!.Id;
            await Until(window, () => session.Follows(a) == 1, deadline.Token);
            AssertWorking(window, a, true); // main turn only
            AssertWorking(window, "other", false);

            // Main and child overlap.
            await session.PublishAsync(a, Snapshot(a, "t1"));
            await session.PublishAsync(a, new() { SnapshotComplete = true });
            AssertWorking(window, a, true);

            // The main turn ends; the running sub-agent keeps the parent working.
            session.Complete(a);
            await turn.WaitAsync(deadline.Token);
            Settle(window);
            Assert.False(model.CanStop); // the Stop guard stays main-turn only
            AssertWorking(window, a, true);
            AssertWorking(window, "other", false);

            // A locally closed tab is still a running task.
            Assert.True(model.HasWorkingTaskTabs);
            Assert.Single(model.TaskTabs).Close();
            Settle(window);
            Assert.Empty(model.TaskTabs);
            Assert.False(model.HasWorkingTaskTabs);
            AssertWorking(window, a, true);

            // Last task completes / fails / is stopped: activity ends with it.
            await session.PublishAsync(a, Snapshot(a, "t2"));
            await session.PublishAsync(a, Snapshot(a, "t1", "completed"));
            AssertWorking(window, a, true);
            await session.PublishAsync(a, Snapshot(a, "t2", "completed"));
            AssertWorking(window, a, false);
            await session.PublishAsync(a, Snapshot(a, "t3"));
            AssertWorking(window, a, true);
            await session.PublishAsync(a, Snapshot(a, "t3", "failed"));
            AssertWorking(window, a, false);
            await session.PublishAsync(a, Snapshot(a, "t4"));
            AssertWorking(window, a, true);
            await session.PublishAsync(a, Snapshot(a, "t4", "stopped"));
            AssertWorking(window, a, false);
            // Non-running lifecycle states are not working.
            await session.PublishAsync(a, Snapshot(a, "t5", "safe_paused"));
            await session.PublishAsync(a, Snapshot(a, "t6", "accepted"));
            AssertWorking(window, a, false);
            await session.PublishAsync(a, Snapshot(a, "t5"));
            AssertWorking(window, a, true);

            // Switching parents: the background parent keeps its verified running sub-agent,
            // observed on one bounded subscription of its own.
            model.Selected = model.Chats.Single(c => c.Id == "other");
            await Until(window, () => session.Follows("other") == 1 && session.Follows(a) == 2 &&
                session.Open(a) == 1, deadline.Token);
            Assert.Equal(1, model.BackgroundActivityCount);
            Assert.False(model.CanStop);
            AssertWorking(window, a, true);
            AssertWorking(window, "other", false);
            // The background feed's real data drives it: overlap, then the last task fails.
            await session.PublishAsync(a, Snapshot(a, "t5"));
            await session.PublishAsync(a, new() { SnapshotComplete = true });
            AssertWorking(window, a, true);
            await session.PublishAsync(a, Snapshot(a, "t7"));
            await session.PublishAsync(a, Snapshot(a, "t5", "completed"));
            AssertWorking(window, a, true);
            await session.PublishAsync(a, Snapshot(a, "t7", "failed"));
            AssertWorking(window, a, false);
            await Until(window, () => session.Open(a) == 0, deadline.Token); // subscription released
            Assert.Equal(0, model.BackgroundActivityCount);
            await session.PublishAsync("other", Snapshot("other", "o1"));
            AssertWorking(window, "other", true);
            AssertWorking(window, a, false);

            // Back to the parent: a restored running child is unverified until a live snapshot.
            // "other" was not started by this unpinned client, so it is not owned: leaving it
            // drops its activity and opens no background subscription.
            session.Children[a] = [new() { Id = "child-t5", ParentId = a, TaskId = "t5", TaskStatus = "running" }];
            model.Selected = model.Chats.Single(c => c.Id == a);
            await Until(window, () => session.Follows(a) == 3 && model.TaskTabs.Length == 1 &&
                session.Open("other") == 0, deadline.Token);
            Assert.Equal(1, session.Follows("other"));
            Assert.Equal(0, model.BackgroundActivityCount);
            AssertWorking(window, "other", false);
            AssertWorking(window, a, false);
            await session.PublishAsync(a, Snapshot(a, "t5"));
            AssertWorking(window, a, true);

            // A lost background feed: liveness unknown, so it stops and unsubscribes.
            model.Selected = model.Chats.Single(c => c.Id == "other");
            await Until(window, () => session.Follows(a) == 4 && session.Open(a) == 1 &&
                session.Follows("other") == 2, deadline.Token);
            AssertWorking(window, a, true);
            session.Fail(a);
            await Until(window, () => session.Open(a) == 0 && model.BackgroundActivityCount == 0, deadline.Token);
            AssertWorking(window, a, false);

            // An absent task in the authoritative snapshot (gone/dismissed) is not running.
            model.Selected = model.Chats.Single(c => c.Id == a);
            await Until(window, () => session.Follows(a) == 5 && model.TaskTabs.Length == 1, deadline.Token);
            await session.PublishAsync(a, Snapshot(a, "t5"));
            AssertWorking(window, a, true);
            model.Selected = model.Chats.Single(c => c.Id == "other");
            await Until(window, () => session.Follows(a) == 6 && session.Open(a) == 1, deadline.Token);
            AssertWorking(window, a, true);
            await session.PublishAsync(a, new() { SnapshotComplete = true });
            AssertWorking(window, a, false);
            await Until(window, () => session.Open(a) == 0 && model.BackgroundActivityCount == 0, deadline.Token);

            // A stopped last task ends it; reselecting hands back to the foreground feed
            // without a duplicate subscription.
            model.Selected = model.Chats.Single(c => c.Id == a);
            await Until(window, () => session.Follows(a) == 7 && model.TaskTabs.Length == 1, deadline.Token);
            await session.PublishAsync(a, Snapshot(a, "t5"));
            model.Selected = model.Chats.Single(c => c.Id == "other");
            await Until(window, () => session.Follows(a) == 8 && session.Open(a) == 1 &&
                model.BackgroundActivityCount == 1, deadline.Token);
            model.Selected = model.Chats.Single(c => c.Id == a);
            await Until(window, () => session.Follows(a) == 9 && session.Open(a) == 1 &&
                model.BackgroundActivityCount == 0, deadline.Token);
            await session.PublishAsync(a, Snapshot(a, "t5"));
            AssertWorking(window, a, true);
            model.Selected = model.Chats.Single(c => c.Id == "other");
            await Until(window, () => session.Follows(a) == 10 && session.Open(a) == 1 &&
                model.BackgroundActivityCount == 1, deadline.Token);
            await session.PublishAsync(a, Snapshot(a, "t5", "stopped"));
            AssertWorking(window, a, false);
            await session.PublishAsync(a, new() { SnapshotComplete = true });
            await Until(window, () => session.Open(a) == 0 && model.BackgroundActivityCount == 0, deadline.Token);

            // Ownership lost: another session replaces this one, so the background parent's
            // activity ends and its subscription is released.
            model.Selected = model.Chats.Single(c => c.Id == a);
            await Until(window, () => session.Follows(a) == 11 && model.TaskTabs.Length == 1, deadline.Token);
            await session.PublishAsync(a, Snapshot(a, "t5"));
            model.Selected = model.Chats.Single(c => c.Id == "other");
            await Until(window, () => session.Follows(a) == 12 && session.Open(a) == 1, deadline.Token);
            AssertWorking(window, a, true);
            using var replacement = new Fixture();
            await model.LoadAsync(replacement, "test", deadline.Token);
            await Until(window, () => session.Open(a) == 0 && model.BackgroundActivityCount == 0, deadline.Token);
            Assert.False(model.IsChatWorking(a));

            // Lost foreground feed: liveness unknown, so no stale indicator.
            model.Selected = model.Chats.Single(c => c.Id == "other");
            await Until(window, () => replacement.Follows("other") >= 1, deadline.Token);
            await replacement.PublishAsync("other", Snapshot("other", "o3"));
            AssertWorking(window, "other", true);
            replacement.Fail("other");
            await Until(window, () => model.TaskFeedLost, deadline.Token);
            AssertWorking(window, "other", false);
        }
        finally
        {
            await deadline.CancelAsync();
            try { await turn.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (OperationCanceledException) { }
            finally { window.Close(); }
        }
    }

    private static Wire.TaskSubscriptionEvent Snapshot(string parent, string id, string status = "running") => new()
    {
        Task = new() { ParentId = parent, TaskId = id, ChildId = "child-" + id, Status = status, Task = "work " + id }
    };

    private static Border Row(MainWindow window, string id) => Assert.Single(window.GetVisualDescendants().OfType<Border>(),
        b => b.IsEffectivelyVisible && b.Classes.Contains("chat-row") && b.DataContext is SidebarEntry e && e.Chat?.Id == id);

    private static void AssertWorking(MainWindow window, string id, bool working)
    {
        Settle(window);
        var row = Row(window, id);
        var glyph = Assert.Single(row.GetVisualDescendants().OfType<SidebarWorkingGlyph>());
        Assert.Equal(working, glyph.IsEffectivelyVisible);
        Assert.Equal(working, glyph.TickerRunning);
        if (!working) Assert.Null(glyph.LastFrame);
        var button = Assert.Single(row.GetVisualDescendants().OfType<Button>(), b => b.Name == "ChatOpen");
        Assert.Equal(((SidebarEntry)row.DataContext!).Label, AutomationProperties.GetName(button));
        Assert.Equal(working ? "Working" : "", AutomationProperties.GetItemStatus(button) ?? "");
    }

    private static async Task Until(MainWindow window, Func<bool> condition, CancellationToken token)
    {
        for (var attempt = 0; attempt < 150 && !condition(); attempt++)
        {
            Settle(window);
            await Task.Delay(20, token);
        }
        Settle(window);
        Assert.True(condition());
    }

    private static void Settle(MainWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private sealed class Fixture : IAgentSession, ITurnSession, ITaskFeed, ISubagentVisibilitySession
    {
        private readonly Dictionary<string, Channel<Wire.StreamProcessResponse>> streams = new();
        private readonly Dictionary<string, Channel<(Wire.TaskSubscriptionEvent, TaskCompletionSource)>> feeds = new();
        private readonly Dictionary<string, int> follows = new();
        public Dictionary<string, Wire.SubAgentConversation[]> Children { get; } = new();
        public string? PinnedConversation => null;
        private readonly Dictionary<string, int> open = new();
        public int Follows(string parent) => follows.GetValueOrDefault(parent);
        public int Open(string parent) => open.GetValueOrDefault(parent);
        public void Complete(string id) => streams[id].Writer.Complete();
        public void Fail(string parent) => feeds[parent].Writer.TryComplete(new IOException("feed lost"));

        public async Task PublishAsync(string parent, Wire.TaskSubscriptionEvent item)
        {
            var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await feeds[parent].Writer.WriteAsync((item, seen));
            for (var i = 0; i < 150 && !seen.Task.IsCompleted; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(20);
            }
            Dispatcher.UIThread.RunJobs();
            Assert.True(seen.Task.IsCompleted);
        }

        public async IAsyncEnumerable<Wire.TaskSubscriptionEvent> FollowTasksAsync(string parent,
            IReadOnlyDictionary<string, long> cursors, [EnumeratorCancellation] CancellationToken token)
        {
            var feed = Channel.CreateUnbounded<(Wire.TaskSubscriptionEvent, TaskCompletionSource)>();
            feeds[parent] = feed;
            follows[parent] = Follows(parent) + 1;
            open[parent] = Open(parent) + 1;
            try
            {
                await Task.Yield();
                await foreach (var (item, seen) in feed.Reader.ReadAllAsync(token))
                {
                    // Also signalled when the consumer stops right after this item.
                    try { yield return item; }
                    finally { seen.TrySetResult(); }
                }
            }
            finally { open[parent]--; }
        }

        public Task<IReadOnlyList<Wire.SubAgentConversation>> ListAsync(string parent, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<Wire.SubAgentConversation>>(Children.GetValueOrDefault(parent) ?? []);
        public Task<bool> DismissAsync(string conversation, CancellationToken token) => Task.FromResult(true);
        public Task<bool> ReopenAsync(string conversation, CancellationToken token) => Task.FromResult(true);

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("other", "Other chat", "", "", DateTimeOffset.UtcNow)]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield break;
        }

        public async IAsyncEnumerable<Wire.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            var stream = Channel.CreateUnbounded<Wire.StreamProcessResponse>();
            streams[id] = stream;
            await foreach (var message in stream.Reader.ReadAllAsync(token)) yield return message;
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) =>
            throw new NotSupportedException();
        public void Dispose() { }
    }
}
