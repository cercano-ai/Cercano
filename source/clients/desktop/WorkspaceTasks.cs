using System.ComponentModel;
using Grpc.Core;

namespace Cercano.Desktop;

public sealed partial class TaskTab(int number, string id, string child, TranscriptRows rows, Action open, Action close)
    : INotifyPropertyChanged
{
    public int Number => number;
    public string Id => id;
    public string Child => child;
    public TranscriptRows Rows => rows;
    // Main-chat style projection of this task's durable progress (TaskTranscript.cs).
    internal TaskTranscript Projection { get; } = new(rows);
    public string Label { get; internal set; } = "";
    internal string? StopParent { get; set; }
    public long Sequence { get; internal set; }
    // Authoritative host task status (terminal parity: chatTab.taskStatus).
    internal string Status { get; set; } = "";
    // Explicitly reopened by the user (chatTab.restored): never auto-retired.
    internal bool Restored { get; set; }
    // A failure the user was watching (chatTab.postMortem): explicit close only.
    internal bool PostMortem { get; set; }
    // False for a restored non-task child (keyed by child id): it has no task
    // feed entry, cursor, or saved task messages.
    internal bool HasTask { get; init; } = true;
    // Restored from the saved child list on resume: kept when absent from a
    // live snapshot (the saved transcript stays readable), but never stoppable.
    internal bool Saved { get; set; }
    internal bool Done => WorkspaceViewModel.TerminalTaskStatus(Status);
    // True while this tab is the visible one; the study marks the active tab
    // with a gold label and an orange underline.
    private bool isActive;
    public bool IsActive
    {
        get => isActive;
        internal set { if (isActive == value) return; isActive = value; Notify(nameof(IsActive)); }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Notify(string name) => PropertyChanged?.Invoke(this, new(name));
    public void Open() => open();
    public void Close() => close();
}

public sealed partial class WorkspaceViewModel
{
    private readonly Dictionary<string, TaskTab> tasks = new();
    private readonly HashSet<(string Parent, string Task)> closedTabs = new();
    private int nextTask;
    private int taskFollowEpoch;
    private CancellationTokenSource? taskRead;
    // Task transcripts reuse the main grouping, but never the selected chat's preview pane.
    internal static TranscriptRows NewTaskRows() => new() { Previewable = false };
    public TaskTab? ActiveTask { get; private set; }
    public bool MainVisible => ActiveTask == null;
    public bool ShowComposer => !Viewing && MainVisible;
    public bool TaskFeedLost { get; private set; }
    public Task TaskReader { get; private set; } = Task.CompletedTask;
    public TaskTab[] TaskTabs => tasks.Values.Where(t => !closedTabs.Contains((selected!.Id,t.Id))).ToArray();
    public bool HasClosedTabs => tasks.Count != TaskTabs.Length;
    public void ReopenTabs()
    {
        if (selected == null) return;
        // The tab always reopens locally; reopens persist separately, fire-and-forget.
        var parent = selected.Id;
        var feedToken = taskRead?.Token ?? CancellationToken.None;
        var reopened = new List<(TaskTab Tab, bool WasRestored)>();
        foreach (var key in closedTabs.Where(key => key.Parent == parent).ToArray())
        {
            closedTabs.Remove(key);
            if (!tasks.TryGetValue(key.Task, out var tab)) continue;
            var wasRestored = tab.Restored;
            // Terminal parity (reopenSubAgentTabCmd): an explicitly reopened tab is
            // restored and never auto-retired again.
            tab.Restored = true;
            if (agent is ISubagentVisibilitySession &&
                !string.IsNullOrWhiteSpace(tab.Child) && tab.Child != parent) reopened.Add((tab, wasRestored));
        }
        RefreshTabs();
        if (agent is ISubagentVisibilitySession visibility)
            foreach (var (tab, wasRestored) in reopened)
                _ = PersistTabVisibilityAsync(visibility, parent, tab.Child, hide: false, feedToken, () =>
                {
                    // Rejected (tab_visibility.go): nothing was saved, so the
                    // local reopen is undone, unless the tab already changed.
                    if (tasks.GetValueOrDefault(tab.Id) != tab || closedTabs.Contains((parent, tab.Id))) return;
                    closedTabs.Add((parent, tab.Id));
                    tab.Restored = wasRestored;
                    if (ActiveTask == tab) ShowMain();
                    RefreshTabs();
                });
    }
    public void ShowMain() => SwitchTab(null);
    private void SwitchTab(TaskTab? tab)
    {
        if (ActiveTask is { } previous) previous.IsActive = false;
        ActiveTask = tab;
        if (tab != null) tab.IsActive = true;
        RefreshTaskStop();
        ShowProgress();
        Changed(nameof(ActiveTask)); Changed(nameof(MainVisible)); Changed(nameof(ShowComposer));
        UpdateActions();
    }
    private void RefreshTabs()
    {
        RefreshTaskStop();
        RefreshTaskTabAccessories();
        Changed(nameof(TaskTabs)); Changed(nameof(HasClosedTabs)); Changed(nameof(TaskFeedLost));
    }
    private void ResetTasks()
    {
        taskRead?.Cancel();
        taskRead = null;
        liveTaskFeed = null;
        tasks.Clear();
        nextTask = 0;
        TaskFeedLost = false;
        ShowMain();
        RefreshTabs();
        StartFeed();
    }
    public void RetryTasks()
    {
        if (TaskFeedLost && taskRead == null) StartFeed();
    }
    private void StartFeed()
    {
        if (Viewing || selected == null || lifetime.IsCancellationRequested || agent is not ITaskFeed feed ||
            OwnerId is { } pin && pin != selected.Id) return;
        taskRead = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        TaskReader = Follow(feed, selected.Id, taskRead);
    }

    private TaskTab CreateTaskTab(string parent, string id, string child, TranscriptRows rows, bool hasTask)
    {
        TaskTab? tab = null;
        tab = new(++nextTask, id, child, rows, () => Toggle(false), () => Toggle(true)) { HasTask = hasTask };
        tasks.Add(id, tab);
        return tab;
        void Toggle(bool close)
        {
            if (selected?.Id != parent || tasks.GetValueOrDefault(id) != tab) return;
            // Local close stays purely local: the feed keeps running, the
            // task is never stopped, and the dismissal persists separately.
            if (close) HideTaskTab(parent, tab!);
            else if (!closedTabs.Contains((parent, id))) SwitchTab(tab);
        }
    }
    internal static bool TerminalTaskStatus(string status) =>
        status is "completed" or "failed" or "interrupted" or "stopped";

    // Hides a task tab without deleting it: rows, cursor, and identity stay so the
    // tab can be reopened and inspected. Never stops the task or the feed. Focus
    // falls back to the previous visible tab, ending at main (closeSubAgentTab).
    private void HideTaskTab(string parent, TaskTab tab)
    {
        if (selected?.Id != parent || tasks.GetValueOrDefault(tab.Id) != tab) return;
        var visible = TaskTabs;
        var index = Array.IndexOf(visible, tab);
        var firstClose = closedTabs.Add((parent, tab.Id));
        if (ActiveTask == tab) SwitchTab(index > 0 ? visible[index - 1] : null);
        RefreshTabs();
        // Cross-client dismissal is enforced by the server task snapshot (it already
        // excludes dismissed children), so only the persisted write is needed here.
        if (firstClose && agent is ISubagentVisibilitySession visibility &&
            !string.IsNullOrWhiteSpace(tab.Child) && tab.Child != parent)
            _ = PersistTabVisibilityAsync(visibility, parent, tab.Child, hide: true,
                taskRead?.Token ?? CancellationToken.None, () =>
                {
                    // Rejected (tab_visibility.go): nothing was saved, so the tab
                    // comes back unless it was reopened or replaced meanwhile.
                    if (tasks.GetValueOrDefault(tab.Id) == tab && closedTabs.Remove((parent, tab.Id))) RefreshTabs();
                });
    }

    // Auto-retirement (retireFinishedSubAgentTab): restored tabs are spared.
    private void RetireTaskTab(string parent, TaskTab tab)
    {
        if (!tab.Restored) HideTaskTab(parent, tab);
    }

    // Terminal parity (cleanupFinishedSubAgentTabs at turn start and turn end):
    // finished tabs leave the strip unless restored, kept for post-mortem, or
    // currently being read. Only the selected chat's own tabs are touched.
    private void SweepFinishedTaskTabs(string parent)
    {
        if (selected?.Id != parent) return;
        foreach (var tab in TaskTabs)
            if (tab.Done && !tab.Restored && !tab.PostMortem && tab != ActiveTask)
                HideTaskTab(parent, tab);
    }

    private async Task Follow(ITaskFeed feed, string parent, CancellationTokenSource request)
    {
        try
        {
            // Saved child tabs come back before the subscription opens, so the live
            // feed only ever updates them (no duplicate tabs, no stale overwrite).
            if (feed is ISubagentVisibilitySession visibility && tasks.Count == 0)
            {
                await RestoreChildTabsAsync(visibility, parent, request);
                if (request.IsCancellationRequested || request != taskRead) return;
            }
            var epoch = ++taskFollowEpoch; // live tool durations only within one follow
            var replaying = true;
            var seen = new HashSet<string>();
            // Terminal tasks this client never had a tab for: replay must not open them.
            var skipped = new HashSet<string>();
            var cursors = tasks.Where(pair => pair.Value.HasTask)
                .ToDictionary(pair => pair.Key, pair => pair.Value.Sequence);
            await foreach (var item in feed.FollowTasksAsync(parent, cursors, request.Token))
            {
                if (request.IsCancellationRequested || request != taskRead) return;
                if (item.Task is { } snapshot)
                {
                    var id = snapshot.TaskId;
                    if (string.IsNullOrWhiteSpace(id)) throw new InvalidDataException();
                    seen.Add(id);
                    if (!tasks.TryGetValue(id, out var tab))
                    {
                        // Terminal parity (applyTaskSubscription): an automatic replay —
                        // resume, reconnect, or a fresh subscription — never opens a tab
                        // for a terminal task this client has not seen, failed included.
                        // History stays server-side; its progress is ignored too.
                        if (TerminalTaskStatus(snapshot.Status))
                        {
                            skipped.Add(id);
                            continue;
                        }
                        skipped.Remove(id);
                        tab = CreateTaskTab(parent, id, snapshot.ChildId, NewTaskRows(), hasTask: true);
                    }
                    else if (!tab.HasTask) throw new InvalidDataException();
                    if (tab.Child != snapshot.ChildId) throw new InvalidDataException();
                    // One kickoff card (assignment; dispatch_start adds route/model/tier/tools).
                    // A restored tab already holding saved messages gets it from dispatch_start.
                    tab.Projection.Assign(snapshot.Task);
                    if (TerminalTaskStatus(snapshot.Status)) tab.Projection.Settle();
                    var previous = tab.Status;
                    tab.Status = snapshot.Status;
                    tab.Live = true; // confirmed by this live feed; spinner-eligible.
                    if (!TerminalTaskStatus(snapshot.Status)) tab.PostMortem = false;
                    tab.StopParent = snapshot.SupportsOwnedStop && snapshot.Status == "running" &&
                        snapshot.ParentId == parent && tab.Child != parent && !string.IsNullOrWhiteSpace(tab.Child)
                        ? parent : null;
                    tab.Label = $"Task {tab.Number} · {snapshot.Status}";
                    if (snapshot.Status != previous && !string.IsNullOrEmpty(snapshot.Error) &&
                        TerminalTaskStatus(snapshot.Status))
                        tab.Rows.Append(new($"status:{tab.Rows.Count}", TranscriptKind.Info,
                            $"Task {snapshot.Status}: {snapshot.Error}"));
                    // Terminal parity (applyTaskSubscription). A budget-denied child closes
                    // through the normal dismissal; a completion retires immediately even
                    // when selected; a failure retires off screen but lingers for
                    // post-mortem when watched. Restored tabs are spared. Stopped and
                    // interrupted tabs wait for the turn-boundary sweep. Tabs the user
                    // already closed stay closed.
                    if (!closedTabs.Contains((parent, id)) && !tab.Restored)
                    {
                        if (snapshot.Status == "failed" && snapshot.BudgetDenied) HideTaskTab(parent, tab);
                        else if (snapshot.Status == "completed" && previous != "completed") RetireTaskTab(parent, tab);
                        else if (snapshot.Status == "failed")
                        {
                            if (ActiveTask == tab) tab.PostMortem = true;
                            else RetireTaskTab(parent, tab);
                        }
                    }
                    RefreshTabs();
                }
                else if (item.Progress is { } progress)
                {
                    if (skipped.Contains(progress.TaskId)) continue;
                    if (!seen.Contains(progress.TaskId) || !tasks.TryGetValue(progress.TaskId, out var tab) ||
                        progress.ChildId != tab.Child) throw new InvalidDataException();
                    if (progress.Sequence <= tab.Sequence) continue;
                    tab.Projection.Apply(progress, replaying ? 0 : epoch);
                    if (tab.Done) tab.Projection.Settle(); // a finished task answers no further calls
                    tab.Sequence = progress.Sequence;
                }
                else if (item.SnapshotComplete)
                {
                    foreach (var id in tasks.Where(pair => pair.Value.HasTask).Select(pair => pair.Key).Except(seen).ToArray())
                    {
                        // A saved restored tab absent from the live snapshot stays as
                        // history, but loses any stop grant from an earlier snapshot.
                        if (tasks[id] is { Saved: true } kept) { kept.StopParent = null; continue; }
                        if (tasks.Remove(id, out var removed) && removed == ActiveTask) ShowMain();
                    }
                    liveTaskFeed = feed;
                    replaying = false;
                    TaskFeedLost = false;
                    RefreshTabs();
                }
                else throw new InvalidDataException();
            }
        }
        catch (Exception ex) when (ex is RpcException or IOException or InvalidDataException or OperationCanceledException or InvalidOperationException) { }
        finally
        {
            if (request == taskRead)
            {
                taskRead = null;
                liveTaskFeed = null;
                foreach (var tab in tasks.Values) tab.Live = false; // liveness now unverified.
                TaskFeedLost = !request.IsCancellationRequested;
                RefreshTabs();
            }
            request.Dispose();
        }
    }
    private async Task PersistTabVisibilityAsync(ISubagentVisibilitySession visibility, string parent,
        string child, bool hide, CancellationToken feedToken, Action? rejected = null)
    {
        // Fire-and-forget: never rethrow, never block the UI (terminal parity: the CLI
        // persists on close/reopen and, when the write outcome is uncertain, reconciles
        // once with a list read).
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime, feedToken);
        var token = linked.Token;
        var confirmed = false;
        // Continuations stay on the caller's (UI) context: a rejection edits tab state.
        try
        {
            confirmed = hide ? await visibility.DismissAsync(child, token)
                             : await visibility.ReopenAsync(child, token);
        }
        catch (Exception ex) when (ex is OperationCanceledException) { return; }
        catch (SubagentVisibilityRejectedException)
        {
            // Definitive refusal: no reconcile; the local change is undone.
            if (token.IsCancellationRequested || lifetime.IsCancellationRequested || agent != visibility ||
                selected?.Id != parent) return;
            rejected?.Invoke();
            Status = hide ? "Tab close was rejected." : "Tab reopen was rejected.";
            return;
        }
        catch (Exception) { /* Uncertain outcome: reconcile exactly once below. */ }
        if (!confirmed && !token.IsCancellationRequested)
        {
            try { confirmed = await MatchesPersistedVisibilityAsync(visibility, parent, child, open: !hide, token); }
            catch (Exception ex) when (ex is OperationCanceledException) { return; }
            catch (Exception) { }
        }
        if (!confirmed && !token.IsCancellationRequested) ReportTabVisibilityFailure(hide, visibility, parent);
    }
    private async Task<bool> MatchesPersistedVisibilityAsync(ISubagentVisibilitySession visibility,
        string parent, string child, bool open, CancellationToken token)
    {
        var children = await visibility.ListAsync(parent, token).ConfigureAwait(false);
        var listed = children.Any(entry => entry != null && entry.Id == child);
        return listed == open;
    }
    private void ReportTabVisibilityFailure(bool hide, ISubagentVisibilitySession visibility, string parent)
    {
        if (lifetime.IsCancellationRequested || agent != visibility || selected?.Id != parent) return;
        Status = hide ? "Tab close was not confirmed." : "Tab reopen was not confirmed.";
    }
}
