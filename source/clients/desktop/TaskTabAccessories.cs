using System.ComponentModel;

namespace Cercano.Desktop;

// Terminal parity (cli/internal/ui/chat_tabs.go chatTabItems, working_agent_tabs.go):
// the tab strip shows "Task N" plus one trailing accessory glyph instead of a
// visible status word. The status stays available as the tab's accessible name
// and tooltip (TaskTab.Label).
internal enum TaskTabAccessory { None, Failed, Working, BudgetReview, Queued, Idle }

internal static class TaskTabAccessories
{
    // Same frames and cadence as the terminal working-agent spinner.
    internal static readonly string[] Frames = ["⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏"];
    internal static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(80);

    internal static int FrameAt(DateTimeOffset time) =>
        (int)(time.ToUnixTimeMilliseconds() / (long)FrameInterval.TotalMilliseconds % Frames.Length);

    // Priority mirrors chatTabItems: failure, then the working spinner (only with a
    // verified live feed), then the static non-terminal markers; finished tabs are bare.
    // live=false covers a lost/absent feed and saved tabs not yet confirmed by a live
    // snapshot: their liveness is unverified, so they never spin. An empty status is
    // unknown, not running.
    internal static TaskTabAccessory Classify(string status, bool live)
    {
        if (status == "failed") return TaskTabAccessory.Failed;
        if (WorkspaceViewModel.TerminalTaskStatus(status)) return TaskTabAccessory.None;
        return status switch
        {
            "safe_paused" => TaskTabAccessory.BudgetReview,
            "accepted" => TaskTabAccessory.Queued,
            "" => TaskTabAccessory.Idle,
            _ => live ? TaskTabAccessory.Working : TaskTabAccessory.Idle,
        };
    }

    internal static string Glyph(TaskTabAccessory kind, int frame) => kind switch
    {
        TaskTabAccessory.Failed => "!",
        TaskTabAccessory.Working => Frames[(frame % Frames.Length + Frames.Length) % Frames.Length],
        TaskTabAccessory.BudgetReview => "⌛",
        TaskTabAccessory.Queued => "○",
        TaskTabAccessory.Idle => "•",
        _ => "",
    };
}

public sealed partial class TaskTab
{
    // Visible tab text; the status word lives in Label (accessible name / tooltip).
    public string Title => HasTask ? $"Task {Number}" : $"Sub-agent {Number}";
    // Confirmed by the current live feed (a snapshot for this task arrived on it).
    internal bool Live { get; set; }
    internal TaskTabAccessory AccessoryKind { get; private set; }
    private string accessory = "";
    public string Accessory => accessory;
    public bool HasAccessory => accessory.Length != 0;
    public bool AccessoryFailed => AccessoryKind == TaskTabAccessory.Failed;
    public bool AccessoryReview => AccessoryKind == TaskTabAccessory.BudgetReview;

    internal void SetAccessory(TaskTabAccessory kind, int frame)
    {
        if (AccessoryKind != kind)
        {
            var failed = AccessoryFailed;
            var review = AccessoryReview;
            AccessoryKind = kind;
            if (failed != AccessoryFailed) Notify(nameof(AccessoryFailed));
            if (review != AccessoryReview) Notify(nameof(AccessoryReview));
        }
        var glyph = TaskTabAccessories.Glyph(kind, frame);
        if (glyph == accessory) return;
        var had = HasAccessory;
        accessory = glyph;
        Notify(nameof(Accessory));
        if (had != HasAccessory) Notify(nameof(HasAccessory));
    }
}

public sealed partial class WorkspaceViewModel
{
    private int taskTabFrame;
    internal int TaskTabFrame => taskTabFrame;

    // Drives the window's 80ms timer: true only while a visible tab is spinning.
    public bool HasWorkingTaskTabs =>
        selected != null && TaskTabs.Any(t => t.AccessoryKind == TaskTabAccessory.Working);

    // The followed parent while any of its tasks (closed tabs included) is verified
    // working on the current live feed; never a parent that is no longer followed.
    private string? subagentWorkingParent;
    // What verified that: the owning feed, every task cursor, and the running task ids.
    private ITaskFeed? subagentWorkingFeed;
    private Dictionary<string, long> subagentWorkingCursors = new();
    private HashSet<string> subagentWorkingTasks = new();

    // A parent that is no longer selected but still has verified running sub-agents.
    // One bounded subscription per such parent, on the session that owns it; it ends
    // with the parent's last running task, a lost/failed feed, ownership change or
    // revocation, the session lifetime, or the parent being selected again (the
    // foreground feed then re-verifies). Sidebar activity only: no tabs, no guards.
    private sealed class BackgroundActivity(ITaskFeed feed, CancellationTokenSource stop,
        Dictionary<string, long> cursors, HashSet<string> running)
    {
        public ITaskFeed Feed => feed;
        public CancellationTokenSource Stop => stop;
        public Dictionary<string, long> Cursors => cursors;
        public HashSet<string> Running => running;
    }
    private readonly Dictionary<string, BackgroundActivity> backgroundActivity = new();
    internal int BackgroundActivityCount => backgroundActivity.Count;

    private static bool WorkingStatus(string status) =>
        TaskTabAccessories.Classify(status, live: true) == TaskTabAccessory.Working;

    private void RefreshTaskTabAccessories()
    {
        var live = taskRead != null && !TaskFeedLost;
        foreach (var tab in tasks.Values)
            tab.SetAccessory(TaskTabAccessories.Classify(tab.Status, live && tab.Live), taskTabFrame);
        Changed(nameof(HasWorkingTaskTabs));
        // The foreground feed owns the selected parent; stale background owners end.
        foreach (var (parent, watch) in backgroundActivity.ToArray())
            if (parent == selected?.Id || !OwnsBackground(parent, watch.Feed)) EndBackgroundActivity(parent, watch);
        var working = live && selected != null && tasks.Values.Any(t => t.AccessoryKind == TaskTabAccessory.Working)
            ? selected.Id : null;
        if (working != null)
        {
            subagentWorkingFeed = agent as ITaskFeed;
            subagentWorkingCursors = tasks.Where(pair => pair.Value.HasTask)
                .ToDictionary(pair => pair.Key, pair => pair.Value.Sequence);
            subagentWorkingTasks = tasks.Where(pair => pair.Value.HasTask && pair.Value.AccessoryKind == TaskTabAccessory.Working)
                .Select(pair => pair.Key).ToHashSet();
        }
        if (working == subagentWorkingParent) return;
        var previous = subagentWorkingParent;
        subagentWorkingParent = working;
        // Switched away while verified working: keep observing it in the background.
        if (previous != null && previous != selected?.Id && subagentWorkingFeed is { } feed)
            StartBackgroundActivity(previous, feed, subagentWorkingCursors, subagentWorkingTasks);
        if (working == null)
        {
            subagentWorkingFeed = null;
            subagentWorkingCursors = new();
            subagentWorkingTasks = new();
        }
        if (previous != null) WorkingChatChanged?.Invoke(previous);
        if (working != null) WorkingChatChanged?.Invoke(working);
    }

    private bool OwnsBackground(string parent, ITaskFeed feed) =>
        !lifetime.IsCancellationRequested && !Viewing && feed is IAgentSession session && IsLiveOwner(session) &&
        ((feed as ITurnSession)?.PinnedConversation is { } pin
            ? pin == parent && (ReferenceEquals(agent, feed) || ReferenceEquals(retained.GetValueOrDefault(parent), feed))
            : ReferenceEquals(agent, feed) && startedHere.Contains(parent)); // unpinned: owned only if started here

    // An empty `running` seed shows nothing until a live snapshot verifies a running task.
    private void StartBackgroundActivity(string parent, ITaskFeed feed, Dictionary<string, long> cursors,
        HashSet<string> running)
    {
        if (parent == selected?.Id || backgroundActivity.ContainsKey(parent) || !OwnsBackground(parent, feed)) return;
        // Linked to the session's own close too: a disposed/forgotten owner ends the watch.
        var stop = feed is AgentSession closing
            ? CancellationTokenSource.CreateLinkedTokenSource(lifetime, closing.Closing)
            : CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var watch = new BackgroundActivity(feed, stop, new(cursors), new(running));
        backgroundActivity.Add(parent, watch);
        if (watch.Running.Count != 0) WorkingChatChanged?.Invoke(parent);
        if (feed is AgentSession session) _ = EndOnControlLost(parent, session, watch);
        _ = WatchBackgroundActivity(parent, watch);
    }

    private void EndBackgroundActivity(string parent, BackgroundActivity watch)
    {
        if (!ReferenceEquals(backgroundActivity.GetValueOrDefault(parent), watch)) return;
        backgroundActivity.Remove(parent);
        watch.Stop.Cancel();
        WorkingChatChanged?.Invoke(parent);
    }

    private async Task EndOnControlLost(string parent, AgentSession session, BackgroundActivity watch)
    {
        // Bounded by the watch: ending it cancels this wait, so nothing is left subscribed.
        try { await session.ControlLost.WaitAsync(watch.Stop.Token); }
        catch (OperationCanceledException) { return; }
        catch (ObjectDisposedException) { return; }
        EndBackgroundActivity(parent, watch);
    }

    private async Task WatchBackgroundActivity(string parent, BackgroundActivity watch)
    {
        var token = watch.Stop.Token;
        var seen = new HashSet<string>();
        var complete = false;
        try
        {
            await foreach (var item in watch.Feed.FollowTasksAsync(parent, watch.Cursors, token))
            {
                if (token.IsCancellationRequested || !Current()) return;
                if (item.Task is { } snapshot)
                {
                    if (string.IsNullOrWhiteSpace(snapshot.TaskId)) return;
                    seen.Add(snapshot.TaskId);
                    var was = watch.Running.Count != 0;
                    if (WorkingStatus(snapshot.Status)) watch.Running.Add(snapshot.TaskId);
                    else watch.Running.Remove(snapshot.TaskId);
                    if (was != (watch.Running.Count != 0)) WorkingChatChanged?.Invoke(parent);
                }
                else if (item.SnapshotComplete)
                {
                    // Tasks absent from the authoritative snapshot (gone or dismissed) are not running.
                    complete = true;
                    var was = watch.Running.Count != 0;
                    watch.Running.IntersectWith(seen);
                    if (was != (watch.Running.Count != 0)) WorkingChatChanged?.Invoke(parent);
                }
                else if (item.Progress == null) return; // unknown payload: liveness unverified
                if (complete && watch.Running.Count == 0) return; // the last running task ended
            }
        }
        catch (Exception ex) when (ex is Grpc.Core.RpcException or IOException or InvalidDataException or
            OperationCanceledException or InvalidOperationException or NotSupportedException or
            NotImplementedException or ObjectDisposedException) { }
        finally
        {
            EndBackgroundActivity(parent, watch);
            watch.Stop.Dispose();
        }
        bool Current() => ReferenceEquals(backgroundActivity.GetValueOrDefault(parent), watch) &&
            parent != selected?.Id && OwnsBackground(parent, watch.Feed);
    }

    // Tick-owned frame (terminal: progressAnimTickMsg). Only spinning tabs repaint.
    internal void AdvanceTaskTabFrame(DateTimeOffset now)
    {
        var frame = TaskTabAccessories.FrameAt(now);
        if (frame == taskTabFrame) return;
        taskTabFrame = frame;
        foreach (var tab in tasks.Values)
            if (tab.AccessoryKind == TaskTabAccessory.Working) tab.SetAccessory(TaskTabAccessory.Working, frame);
    }
}
