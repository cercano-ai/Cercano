namespace Cercano.Desktop;

// Keeps sidebar metadata (titles, recaps, other clients' chats) current without
// touching the selection, transcript, drafts or scroll position.
public sealed partial class WorkspaceViewModel
{
    // Production agents debounce recap generation (8s), then infer a recap and a title
    // (each bounded by 30s), so the first post-turn read usually returns the provisional
    // first-prompt title. These follow-up reads pick up the late generated title.
    internal IReadOnlyList<TimeSpan> LateTitleDelays { get; set; } = [TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(45)];
    internal Func<TimeSpan, CancellationToken, Task> MetadataDelay { get; set; } = Task.Delay;
    internal TimeSpan MetadataRefreshInterval { get; set; } = TimeSpan.FromSeconds(2);

    private readonly Dictionary<string, object> lateTitleReads = new();
    // Bumped whenever a single-chat read applies, so an older list response can't revert it.
    private readonly Dictionary<string, long> metadataWrites = new();
    private Task? metadataRefresh;
    private DateTime lastMetadataRefresh = DateTime.MinValue;

    private void MarkMetadataWrite(string id) => metadataWrites[id] = metadataWrites.GetValueOrDefault(id) + 1;

    /// <summary>Schedules bounded follow-up reads of one chat after a completed turn.</summary>
    private void ScheduleLateTitleReads(ITurnSession service, string id, long version, CancellationToken token)
    {
        if (LateTitleDelays.Count == 0) return;
        var marker = new object();
        lateTitleReads[id] = marker;
        _ = Run();

        async Task Run()
        {
            try
            {
                foreach (var delay in LateTitleDelays)
                {
                    try { await MetadataDelay(delay, token); }
                    catch (OperationCanceledException) { return; }
                    if (!Current()) return;
                    // A running turn or a pending read owns the chat's next refresh; skip, don't steal it.
                    if (active.ContainsKey(id) || recapRequests.ContainsKey(id)) continue;
                    var request = new object();
                    recapRequests[id] = request;
                    await RefreshRecapAsync(service, id, request, version, token);
                }
            }
            finally
            {
                if (lateTitleReads.GetValueOrDefault(id) == marker) lateTitleReads.Remove(id);
            }
        }

        bool Current() => !token.IsCancellationRequested && lateTitleReads.GetValueOrDefault(id) == marker &&
            inventoryVersion == version && ReferenceEquals(agent, service);
    }

    /// <summary>Window reactivation hook: re-read the chat list, throttled and coalesced.</summary>
    internal Task RefreshOnActivationAsync()
    {
        if (DateTime.UtcNow - lastMetadataRefresh < MetadataRefreshInterval) return metadataRefresh ?? Task.CompletedTask;
        return RefreshMetadataAsync();
    }

    /// <summary>Merges a fresh, complete agent inventory into the sidebar. Failures change nothing.</summary>
    public Task RefreshMetadataAsync()
    {
        if (metadataRefresh is { IsCompleted: false } running) return running;
        lastMetadataRefresh = DateTime.UtcNow;
        return metadataRefresh = Refresh();

        async Task Refresh()
        {
            var session = agent;
            var token = lifetime;
            var version = inventoryVersion;
            if (session == null || Viewing || token.IsCancellationRequested) return;
            var projects = RefreshProjectsAsync(); // other clients' filing; never touches chat rows
            var titles = history.ToDictionary(c => c.Id, c => TitleEdit(c.Id));
            var writes = history.ToDictionary(c => c.Id, c => metadataWrites.GetValueOrDefault(c.Id));
            var archives = history.ToDictionary(c => c.Id, c => ArchiveEdit(c.Id));
            var pauseEdits = PauseEdits();
            var modes = ModeEdits();
            IReadOnlyList<ChatSummary> listed;
            try { listed = await session.ListAsync(token); }
            catch (Exception ex) when (ex is Grpc.Core.RpcException or OperationCanceledException or IOException or InvalidOperationException)
            {
                return; // best effort: keep the current list and the navigation preferences
            }
            if (listed == null || token.IsCancellationRequested || !ReferenceEquals(agent, session) ||
                inventoryVersion != version || Viewing) return;
            ApplyListedPauses(listed, pauseEdits); // first: a stale listed pause must not keep a deleted chat
            ApplyInventory(listed, titles, writes, archives);
            ApplyListedModes(listed, modes);
            await projects;
        }
    }

    private void ApplyInventory(IReadOnlyList<ChatSummary> listed,
        IReadOnlyDictionary<string, long> titles, IReadOnlyDictionary<string, long> writes,
        IReadOnlyDictionary<string, long> archives)
    {
        var server = new Dictionary<string, ChatSummary>(StringComparer.Ordinal);
        foreach (var chat in listed) server.TryAdd(chat.Id, chat);

        bool Busy(string id) => active.ContainsKey(id) || recapRequests.ContainsKey(id) ||
            metadataWrites.GetValueOrDefault(id) != writes.GetValueOrDefault(id);
        bool TitleLocked(string id) => RenamePending(id) || TitleEdit(id) != titles.GetValueOrDefault(id) || Busy(id);
        bool ArchiveIsLocked(string id) => ArchiveLocked(id, archives.GetValueOrDefault(id));
        // Local chats the list can't vouch for yet: the selection, the owned chat, chats
        // started here (no persisted turn yet), chats with a running turn and chats needing
        // input, whose row is the only place the title bar's alert can be traced to.
        bool KeepLocal(string id) => selected?.Id == id || OwnerId == id || startedHere.Contains(id) ||
            active.ContainsKey(id) || NeedsInput(id) || muted.ContainsKey(id);

        var changed = false;
        var merged = new List<ChatSummary>(Math.Max(history.Count, server.Count));
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var local in history)
        {
            known.Add(local.Id);
            if (!server.TryGetValue(local.Id, out var fresh))
            {
                if (KeepLocal(local.Id) || ArchiveIsLocked(local.Id)) merged.Add(local);
                else changed = true; // deleted or hidden by the agent
                continue;
            }
            var next = local with
            {
                Title = TitleLocked(local.Id) || string.IsNullOrWhiteSpace(fresh.Title) ? local.Title : fresh.Title,
                Recap = Busy(local.Id) ? local.Recap : ListedRecap(fresh),
                Project = string.IsNullOrEmpty(fresh.Project) ? local.Project : fresh.Project,
                LastActivity = ChatActivity.Latest(local.LastActivity, fresh.LastActivity),
                Archived = ArchiveIsLocked(local.Id) ? local.Archived : fresh.Archived
            };
            if (next.Archived != local.Archived) MarkArchiveEdit(local.Id);
            if (next != local) changed = true;
            merged.Add(next);
        }
        // Chats created elsewhere go first, in the agent's newest-first order.
        var added = listed.Where(c => known.Add(c.Id)).ToArray();
        if (added.Length != 0) { merged.InsertRange(0, added); changed = true; }

        // The inventory is complete (no project filter or limit). An empty answer may be an
        // agent without persistence, so it never prunes.
        if (server.Count != 0) PruneNavigation(merged.Select(c => c.Id));
        if (!changed) return;

        history = merged.ToArray();
        var oldStatus = connectedStatus;
        connectedStatus = $"{endpoint}  ·  {history.Count} chats";
        if (status == oldStatus && oldStatus != connectedStatus) Status = connectedStatus;

        ChatSummary? updatedSelection = null;
        if (selected != null && history.FirstOrDefault(c => c.Id == selected.Id) is { } current && current != selected)
            updatedSelection = current;
        var titleChanged = updatedSelection != null && updatedSelection.Title != selected!.Title;
        // Never through the Selected setter: that would reload the transcript and reset scroll.
        if (updatedSelection != null) selected = updatedSelection;
        Changed(nameof(Chats));
        Changed(nameof(Sidebar));
        if (updatedSelection != null)
        {
            Changed(nameof(Selected));
            if (titleChanged) Changed(nameof(Title));
            RecapChanged();
        }
    }

    private void PruneNavigation(IEnumerable<string> existing)
    {
        if (navigation == null || scope.Length == 0) return;
        var ids = existing.ToHashSet(StringComparer.Ordinal);
        PruneMutes(ids);
        if (state.Pins.All(ids.Contains) && state.Recents.All(ids.Contains)) return;
        SaveNavigation(n => n.PruneStale(scope, ids));
    }
}
