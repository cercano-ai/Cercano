using Grpc.Core;

namespace Cercano.Desktop;

public sealed class TaskTab(int number, string id, string child, TranscriptRows rows, Action open, Action close)
{
    public int Number => number;
    public string Id => id;
    public string Child => child;
    public TranscriptRows Rows => rows;
    public string Label { get; internal set; } = "";
    internal string? StopParent { get; set; }
    public long Sequence { get; internal set; }
    public void Open() => open();
    public void Close() => close();
}

public sealed partial class WorkspaceViewModel
{
    private readonly Dictionary<string, TaskTab> tasks = new();
    private readonly HashSet<(string Parent, string Task)> closedTabs = new();
    private int nextTask;
    private CancellationTokenSource? taskRead;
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
        closedTabs.RemoveWhere(key => key.Parent == selected.Id);
        RefreshTabs();
    }
    public void ShowMain() => SwitchTab(null);
    private void SwitchTab(TaskTab? tab)
    {
        ActiveTask = tab;
        RefreshTaskStop();
        ShowProgress();
        Changed(nameof(ActiveTask)); Changed(nameof(MainVisible)); Changed(nameof(ShowComposer));
        UpdateActions();
    }
    private void RefreshTabs()
    {
        RefreshTaskStop();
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
    private async Task Follow(ITaskFeed feed, string parent, CancellationTokenSource request)
    {
        try
        {
            var seen = new HashSet<string>();
            var cursors = tasks.ToDictionary(pair => pair.Key, pair => pair.Value.Sequence);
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
                        var rows = new TranscriptRows();
                        rows.Append(new("task", TranscriptKind.Info, snapshot.Task));
                        tab = new(++nextTask, id, snapshot.ChildId, rows, () => Toggle(false), () => Toggle(true));
                        tasks.Add(id, tab);
                        void Toggle(bool close)
                        {
                            if (selected?.Id != parent || tasks.GetValueOrDefault(id) != tab) return;
                            if (close)
                            {
                                closedTabs.Add((parent,id));
                                if (ActiveTask == tab) ShowMain();
                                RefreshTabs();
                            }
                            else if (!closedTabs.Contains((parent,id))) SwitchTab(tab);
                        }
                    }
                    if (tab.Child != snapshot.ChildId) throw new InvalidDataException();
                    tab.StopParent = snapshot.SupportsOwnedStop && snapshot.Status == "running" &&
                        snapshot.ParentId == parent && tab.Child != parent && !string.IsNullOrWhiteSpace(tab.Child)
                        ? parent : null;
                    tab.Label = $"Task {tab.Number} · {snapshot.Status}";
                    RefreshTabs();
                }
                else if (item.Progress is { } progress)
                {
                    if (!seen.Contains(progress.TaskId) || !tasks.TryGetValue(progress.TaskId, out var tab) ||
                        progress.ChildId != tab.Child) throw new InvalidDataException();
                    if (progress.Sequence <= tab.Sequence) continue;
                    var text = TaskProgressText.Format(progress);
                    if (text.Length != 0) tab.Rows.Append(new($"progress:{progress.Sequence}", TranscriptKind.Info, text));
                    tab.Sequence = progress.Sequence;
                }
                else if (item.SnapshotComplete)
                {
                    foreach (var id in tasks.Keys.Except(seen).ToArray())
                        if (tasks.Remove(id, out var removed) && removed == ActiveTask) ShowMain();
                    liveTaskFeed = feed;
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
                TaskFeedLost = !request.IsCancellationRequested;
                RefreshTabs();
            }
            request.Dispose();
        }
    }
}
