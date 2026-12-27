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

    private void RefreshTaskTabAccessories()
    {
        var live = taskRead != null && !TaskFeedLost;
        foreach (var tab in tasks.Values)
            tab.SetAccessory(TaskTabAccessories.Classify(tab.Status, live && tab.Live), taskTabFrame);
        Changed(nameof(HasWorkingTaskTabs));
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
