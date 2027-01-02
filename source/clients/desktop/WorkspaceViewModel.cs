using Grpc.Core;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Cercano.Desktop;

// Paused is what one list read reported; NeedsInput has the current state.
public sealed record ChatSummary(string Id, string Title, string Project, string Recap, DateTimeOffset? LastActivity = null, bool Archived = false, bool Paused = false, string Profile = "");

public sealed partial class WorkspaceViewModel : INotifyPropertyChanged
{
    private readonly Dictionary<string, string> drafts = new();
    private readonly Dictionary<string, (string Id, double Inset)> scrollBookmarks = new();
    private readonly Dictionary<string, HashSet<string>> toolGroupStates = new();
    private ChatSummary? selected;
    private string query = "";
    private IReadOnlyList<ChatSummary> history = [];
    public event PropertyChangedEventHandler? PropertyChanged;
    private string status = "Not connected";
    public string Status
    {
        get => LostControl && Selected?.Id == OwnerId ? "This client lost control of the chat. Reopen the session to continue." : status;
        private set
        {
            var showRefusal = status == NewChatRefusal;
            status = value;
            Changed();
            if (showRefusal != (status == NewChatRefusal))
            {
                Changed(nameof(SidebarNewChatFeedback));
                Changed(nameof(SidebarNewChatHelp));
            }
        }
    }

    /// Fixed, non-agent feedback from window chrome (e.g. preview actions).
    internal void ReportStatus(string text) => Status = text;

    public async Task LoadAsync(IAgentSession session, string address, CancellationToken token)
    {
        Status = $"Connecting to {address}…";
        var edits = PauseEdits();
        var modes = ModeEdits();
        var chats = await session.ListAsync(token);
        if (token.IsCancellationRequested) return;
        endpoint = address;
        agent = session;
        lifetime = token;
        inventoryVersion++;
        ApplyListedPauses(chats, edits);
        ApplyListedModes(chats, modes);
        ResetProjects();
        _ = RefreshProjectsAsync(); // independent of the chat list; older agents fall back to folders
        _ = WatchControlAsync();
        FollowInputQuestions();
        _ = FollowRuntimeAsync();
        _ = FollowProfileAsync();
        recapRequests.Clear();
        rollovers.Clear();
        ClearSuggestion(); // a freshly loaded session owns different chats
        connectedStatus = $"{address}  ·  {chats.Count} chats";
        chats = chats.Select(c => c with { Recap = ListedRecap(c) }).ToArray();
        history = chats;
        OrganizerHistoryDiscovered(chats); // Phase 5: the invitation counts only pre-existing chats
        ChatSummary? owner = null;
        if (session is ITurnSession { PinnedConversation: { } id })
        {
            owner = chats.FirstOrDefault(c => c.Id == id);
            if (owner == null)
            {
                owner = new(id, "New chat", "", "");
                history = [owner, ..chats];
            }
        }
        // A successful unfiltered list is the complete inventory; empty never prunes.
        if (chats.Count != 0) PruneNavigation(history.Select(c => c.Id));
        lastMetadataRefresh = DateTime.UtcNow;
        Changed(nameof(Chats)); Changed(nameof(Sidebar));
        Status = connectedStatus;
        if (owner != null && owner != selected) Selected = owner;
        else ResetTasks();
        UpdateActions();
        _ = RefreshFooterAsync();
    }

    internal void ConnectionFailed(Exception error) => Status = error switch
    {
        ArgumentException => "Use --address host:port.",
        RpcException { StatusCode: StatusCode.Unimplemented } => "Agent does not support this operation.",
        RpcException { StatusCode: StatusCode.PermissionDenied or StatusCode.Unauthenticated } => "Agent denied access.",
        InvalidOperationException => "Cannot connect. Check development host and credential settings.",
        _ => "Agent connection failed. Check the address and agent status."
    };
    public string Title => Viewing ? "Terminal reply · read only" : Selected?.Title ?? "New chat";
    public string Draft
    {
        get => drafts.GetValueOrDefault(Selected?.Id ?? "", "");
        set
        {
            if (DraftHandoffPending) return;
            drafts[Selected?.Id ?? ""] = value ?? "";
            RefreshImages();
            Changed();
            Changed(nameof(CanSend));
            Changed(nameof(CanSubmit));
            Changed(nameof(CanQueue));
        }
    }
    public ChatSummary? Selected
    {
        get => selected;
        set
        {
            if (value != null) value = history.FirstOrDefault(c => c.Id == value.Id) ?? value;
            SelectChat(value);
        }
    }

    private void SelectChat(ChatSummary? value, bool reload = false, bool sidebar = false)
    {
        var switching = selected?.Id != value?.Id;
        if (switching && Diagnostics != null) selectionScope = Guid.NewGuid();
        if (sidebar) RecordInteraction(InteractionEvent.SidebarSelection, CurrentInteraction,
            switching ? InteractionOutcome.Changed : InteractionOutcome.Unchanged);
        if (!reload && selected == value) return;
        if (selected is { } previous)
        {
            if (Transcript.ScrollBookmark is { } bookmark) scrollBookmarks[previous.Id] = bookmark;
            else scrollBookmarks.Remove(previous.Id);
            if (Transcript.ExpandedToolGroups.Count != 0) toolGroupStates[previous.Id] = new(Transcript.ExpandedToolGroups);
            else toolGroupStates.Remove(previous.Id);
            // A pending rollover belongs to the chat it was offered in; leaving the
            // chat drops it, like the other per-chat state the selection swaps.
            rollovers.Remove(previous.Id);
        }
        reading?.Cancel();
        reading = null;
        CloseProjectContext();
        if (value != null && retained.TryGetValue(value.Id, out var owner))
        {
            if (IsLiveOwner(owner)) ActivateOwner(owner, value.Id);
            else if (ForgetRetainedOwner(owner)) owner.Dispose();
        }
        selected = value;
        ClearSuggestion();
        ResetTasks();
        var reply = value == null ? null : active.GetValueOrDefault(value.Id);
        Transcript = reply?.Rows ?? new();
        Transcript.ScrollBookmark = value != null && scrollBookmarks.TryGetValue(value.Id, out var saved)
            ? saved : null;
        if (reply == null && value != null && toolGroupStates.TryGetValue(value.Id, out var groups))
            Transcript.ExpandedToolGroups.UnionWith(groups);
        if (reply != null) RefreshInputQuestions();
        SetPreviewImage(null);
        if (reply != null) RestorePreview();
        Changed(nameof(Transcript));
        Changed();
        Changed(nameof(Title));
        RefreshImages();
        Changed(nameof(Draft));
        if (value != null) RevealSelected(value);
        Changed(nameof(Sidebar));
        RecapChanged();
        Changed(nameof(CurrentExecution));
        _ = RefreshFooterAsync();
        _ = FollowProfileAsync();
        if (agent != null && !lifetime.IsCancellationRequested)
            HistoryLoaded = value == null || reply != null ? ClearHistory() : ReadAsync(agent, value.Id, Transcript);
        UpdateActions();
    }
    private IAgentSession? agent;
    private CancellationToken lifetime;
    private CancellationTokenSource? reading;
    private string endpoint = "";
    private string connectedStatus = "";
    public TranscriptRows Transcript { get; private set; } = new();
    public Task HistoryLoaded { get; private set; } = Task.CompletedTask;

    private Task ClearHistory()
    {
        Status = connectedStatus;
        return Task.CompletedTask;
    }

    private async Task ReadAsync(IAgentSession session, string id, TranscriptRows rows, bool stage = false)
    {
        var displayed = Transcript;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        reading = request;
        interrupted.Add(id);
        RecordInteractionState();
        Status = "Loading chat…";
        var remaining = HistoryImageBudget;
        var openImage = CreateImageOpener(this);
        var toggleDetail = CreateDetailToggle(this);
        var toolImages = new ToolImageMatch(); // scoped to this chat load
        bool IsCurrent() => !request.IsCancellationRequested && reading == request &&
            ReferenceEquals(Transcript, displayed) && ReferenceEquals(agent, session) && Selected?.Id == id;
        var loaded = false;
        try
        {
            await foreach (var page in session.ReadHistoryAsync(id, request.Token))
            {
                if (!IsCurrent()) return;
                // Parse and cap the image data on a worker; publish rows on the captured UI context.
                var projected = await Task.Run(() => ProjectHistoryPage(page, remaining, openImage, toggleDetail, request.Token), request.Token);
                if (!IsCurrent()) return;
                NotePlanRun(id, page);
                // Only explicit development metadata selects a repository, never ProjectDir or chat text.
                if (page.DevWorkDir.Length != 0) rows.DevWorkDir = page.DevWorkDir;
                remaining = projected.Remaining;
                if (page.Prepend) rows.Prepend(projected.Rows);
                else foreach (var row in projected.Rows)
                {
                    if (!IsCurrent()) return;
                    rows.Append(row);
                }
                if (!IsCurrent()) return;
                toolImages.Apply(rows, projected.Rows, projected.ToolImages, openImage);
                if (!stage) RestorePreview();
            }
            if (IsCurrent())
            {
                if (stage)
                {
                    Transcript = rows;
                    SetPreviewImage(null);
                    RestorePreview();
                    Changed(nameof(Transcript));
                }
                interrupted.Remove(id);
                ShowExecution(id, rows);
                _ = RestoreExecutionAsync(session, id);
                Status = Owns(id) ? connectedStatus : "Saved chat";
                loaded = true;
            }
        }
        catch (Exception ex) when (ex is RpcException or OperationCanceledException or IOException or InvalidDataException or ArgumentException or InvalidOperationException)
        {
            if (IsCurrent()) Status = "Could not load the full chat. Reopen it to try again.";
        }
        finally
        {
            if (reading == request)
            {
                reading = null;
                RefreshInputQuestions();
                UpdateActions();
            }
        }
        if (loaded) await ShowSavedQuestionsAsync(session, id, rows);
    }

    public string Query
    {
        get => query;
        set { query = value ?? ""; Changed(nameof(Chats)); Changed(nameof(Sidebar)); }
    }
    public IEnumerable<ChatSummary> Chats => history.Where(c =>
        c.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        c.Project.Contains(query, StringComparison.OrdinalIgnoreCase) || ProjectNameMatches(c.Id, query));
    private string? OwnerId => (agent as ITurnSession)?.PinnedConversation;
    private bool Owns(string id) => OwnerId is { } pin ? pin == id && IsLiveOwner(agent!) : startedHere.Contains(id);
    internal Func<CancellationToken, Task<IAgentSession>>? AcquireChat { get; set; }
    internal Action<IAgentSession>? AdoptChat { get; set; }
    public bool ChangingChat { get; private set; }
    private string? resumingChatId;
    public bool CanEditSelectedDraft => !ChangingChat ||
        (resumingChatId != null && resumingChatId == Selected?.Id && ShowComposer);
    private bool FreshOwner => AcquireChat != null && OwnerId != null && OwnerId == Selected?.Id;
    public bool IsNewChatAction => OwnerId == null || FreshOwner;
    public string ChatAction => IsNewChatAction ? "New chat" : "Return to my chat";
    private const string ResumeRefusal = "Chat not resumed. Check ownership before trying again. Nothing was replayed.";
    private const string NewChatRefusal = "Could not confirm a new chat. Check the agent before trying again.";
    private const string LoadingBlock = "Wait for the chat to finish loading.";
    // Each guard names its own reason; there is no catch-all message.
    private string? NewChatBlockReason => !FreshOwner ? null :
        reading != null ? LoadingBlock :
        resolvingRepo ? "Wait for the development checkout to be found before starting a new chat." :
        sessionModelPicker != null ? "Close the chat model picker before starting a new chat." : null;
    // Temporary blockers the user opened elsewhere (picker, /d lookup) only disable the
    // button; they never add sidebar text. Loading the chat is the one shown inline.
    private string? VisibleNewChatBlock => NewChatBlockReason == LoadingBlock ? LoadingBlock : null;
    public bool CanStartSidebarChat => !Viewing && !ChangingChat && !lifetime.IsCancellationRequested && NewChatBlockReason == null;
    public string? SidebarNewChatFeedback => !IsNewChatAction ? null :
        ChangingChat && resumingChatId == null ? "Opening a new chat…" :
        VisibleNewChatBlock ?? (status == NewChatRefusal ? NewChatRefusal : null);
    /// Accessible help for the button: visible feedback, else why it is disabled.
    public string? SidebarNewChatHelp => SidebarNewChatFeedback ?? (IsNewChatAction ? NewChatBlockReason : null);
    private string? blockedNewChatStatus;
    private void UpdateSidebarNewChat()
    {
        // A refused direct attempt stops being true once its blocker ends.
        if (blockedNewChatStatus != null && blockedNewChatStatus != NewChatBlockReason)
        {
            if (status == blockedNewChatStatus) Status = connectedStatus;
            blockedNewChatStatus = null;
        }
        Changed(nameof(IsNewChatAction));
        Changed(nameof(ChatAction));
        Changed(nameof(CanStartSidebarChat));
        Changed(nameof(SidebarNewChatFeedback));
        Changed(nameof(SidebarNewChatHelp));
    }

    internal Func<string, CancellationToken, Task<IAgentSession>>? ResumeOwner { get; set; }
    public bool CanResumeChat => !Viewing && !ChangingChat && MainVisible && OwnerId != null &&
        ResumeOwner != null && Selected is { } chat && chat.Id != OwnerId && reading == null &&
        !active.ContainsKey(chat.Id) && !resolvingRepo && sessionModelPicker == null && !lifetime.IsCancellationRequested;

    public Task ResumeChat() => ResumeChat(BeginInteraction(), forSubmit: false);

    private Task<bool> ResumeChat(InteractionScope scope, bool forSubmit)
    {
        var allowed = CanResumeChat;
        RecordInteraction(InteractionEvent.ResumeAttempt, scope,
            allowed ? InteractionOutcome.Allowed : InteractionOutcome.Blocked, snapshot: true);
        if (allowed) return ChangeOwner(Selected!, scope, forSubmit);
        RecordInteraction(InteractionEvent.ResumeOutcome, scope, InteractionOutcome.Blocked);
        return Task.FromResult(false);
    }

    // True only for a New chat action, not a refusal or Return to my chat.
    public async Task<bool> StartChat()
    {
        var startingNew = IsNewChatAction;
        if (Viewing || ChangingChat || lifetime.IsCancellationRequested)
        {
            if (startingNew) RecordNewChat(InteractionEvent.NewChatBlocked);
            return false;
        }
        if (!FreshOwner)
        {
            if (startingNew) RecordNewChat(InteractionEvent.NewChatStart);
            NewChat();
            return startingNew;
        }
        if (NewChatBlockReason is { } reason)
        {
            RecordNewChat(InteractionEvent.NewChatBlocked);
            Status = blockedNewChatStatus = reason;
            return false;
        }
        RecordNewChat(InteractionEvent.NewChatStart);
        return await ChangeOwner(null);
    }

    // The window holds the foreground transport. All other live pinned owners
    // stay attached here, independently of whether they have an active turn.
    private readonly Dictionary<string, IAgentSession> retained = new();

    private static bool IsLiveOwner(IAgentSession session) =>
        session is not AgentSession { ControlLost.IsCompletedSuccessfully: true } &&
        session is not AgentSession { Closing.IsCancellationRequested: true };

    private bool OwnsTurn(string id, object sender)
    {
        if (ReferenceEquals(agent, sender)) return Owns(id);
        return retained.TryGetValue(id, out var session) && ReferenceEquals(session, sender) &&
            session is ITurnSession turn && turn.PinnedConversation == id && IsLiveOwner(session);
    }

    private void ActivateOwner(IAgentSession next, string id)
    {
        var previous = agent;
        var previousId = OwnerId;
        AdoptChat!(next);
        var returning = retained.Remove(id);
        if (next is AgentSession connected) endpoint = connected.Address;
        agent = next;
        inventoryVersion++;
        if (previousId != null && IsLiveOwner(previous!)) retained.Add(previousId, previous!);
        else previous?.Dispose();
        RebindProjects(); // after retaining: the previous owner may be the one that serves projects
        recapRequests.Clear();
        rollovers.Clear();
        if (!returning)
        {
            _ = WatchControlAsync();
            FollowInputQuestions();
        }
        RefreshInputAttention();
        _ = FollowRuntimeAsync();
    }

    internal bool ForgetRetainedOwner(IAgentSession session)
    {
        if (session is not ITurnSession { PinnedConversation: { } id } ||
            !ReferenceEquals(retained.GetValueOrDefault(id), session)) return false;
        retained.Remove(id);
        RefreshInputAttention();
        return true;
    }

    internal IAgentSession[] RetainedSessions => retained.Values.ToArray();

    internal void DisposeRetainedSessions()
    {
        var sessions = RetainedSessions;
        retained.Clear();
        foreach (var session in sessions) session.Dispose();
        RefreshInputAttention();
    }

    private async Task<bool> ChangeOwner(ChatSummary? resume, InteractionScope? interaction = null, bool forSubmit = false)
    {
        var originalRows = Transcript;
        var previous = agent;
        var generation = inventoryVersion;
        resumingChatId = resume?.Id;
        ChangingChat = true;
        UpdateActions();
        Status = resume == null ? "Opening a new chat…" : "Checking chat ownership…";
        IAgentSession? fresh = null;
        var acquiredNewChat = false;
        var outcome = InteractionOutcome.Failed;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            if (resume == null) timeout.CancelAfter(TimeSpan.FromSeconds(15));
            fresh = resume == null ? await AcquireChat!(timeout.Token) : await ResumeOwner!(resume.Id, timeout.Token);
            // A failed acquisition must never dispose a transport already in use.
            if (ReferenceEquals(fresh, agent) || retained.Values.Any(s => ReferenceEquals(s, fresh)))
            {
                fresh = null;
                throw new InvalidOperationException();
            }
            if (lifetime.IsCancellationRequested || agent != previous || generation != inventoryVersion ||
                (forSubmit && originalRows != Transcript))
            {
                outcome = lifetime.IsCancellationRequested ? InteractionOutcome.Cancelled : InteractionOutcome.Superseded;
                return false;
            }
            if (fresh is not ITurnSession { PinnedConversation: { Length: > 0 } id } || id == OwnerId ||
                retained.ContainsKey(id) || active.ContainsKey(id) || !IsLiveOwner(fresh) ||
                (resume != null && (id != resume.Id || Selected?.Id != id)))
                throw new InvalidOperationException();
            if (resume == null)
            {
                acquiredNewChat = true;
                RecordNewChat(InteractionEvent.NewChatAcquisition, InteractionOutcome.Succeeded);
            }
            var nextOwner = fresh;
            ActivateOwner(fresh, id);
            fresh = null;
            var chat = resume == null ? new ChatSummary(id, "New chat", "", "") :
                history.FirstOrDefault(c => c.Id == id) ?? resume;
            if (resume == null) history = [chat, ..history];
            connectedStatus = $"{endpoint}  ·  {history.Count} chats";
            Query = "";
            Changed(nameof(Chats)); Changed(nameof(Sidebar));
            SelectChat(chat, reload: true);
            if (resume != null) ReadOwnedRecap(id);
            if (forSubmit)
            {
                // Keep Submit locked through the new owner's history check. A selection
                // round trip also replaces the rows, even when the id is the same.
                var resumedRows = Transcript;
                await HistoryLoaded;
                if (Transcript != resumedRows || agent != nextOwner || Selected?.Id != id)
                {
                    outcome = InteractionOutcome.Superseded;
                    return false;
                }
            }
            outcome = InteractionOutcome.Succeeded;
        }
        catch (Exception e) when (resume != null && e is RpcException or IOException or InvalidOperationException or
            OperationCanceledException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException or NotSupportedException or FormatException)
        {
            if (e is OperationCanceledException or RpcException { StatusCode: StatusCode.Cancelled })
                outcome = InteractionOutcome.Cancelled;
            Status = ResumeRefusal;
        }
        catch (Exception e) when (e is RpcException or IOException or InvalidOperationException or OperationCanceledException or InvalidDataException)
        {
            Status = NewChatRefusal;
        }
        finally
        {
            if (interaction is { } scope) RecordInteraction(InteractionEvent.ResumeOutcome, scope, outcome);
            if (resume == null)
            {
                if (acquiredNewChat)
                    RecordNewChat(InteractionEvent.NewChatAdoption, outcome == InteractionOutcome.Succeeded
                        ? InteractionOutcome.Succeeded : InteractionOutcome.Failed);
                else
                    RecordNewChat(InteractionEvent.NewChatAcquisition, InteractionOutcome.Failed);
            }
            fresh?.Dispose();
            resumingChatId = null;
            ChangingChat = false;
            UpdateActions();
        }
        return outcome == InteractionOutcome.Succeeded;
    }
    public void NewChat()
    {
        Query = "";
        Selected = OwnerId is { } id ? history.First(c => c.Id == id) : null;
    }
    private void Changed([CallerMemberName] string? name = null)
    {
        if (name == nameof(CanSubmit))
        {
            Changed(nameof(ComposerAccessStatus));
            RecordInteractionState();
        }
        if (name == nameof(Sidebar)) SyncWaitingChats();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        // Selection, recap refreshes and renames all republish the sidebar.
        if (name == nameof(Sidebar))
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SidebarRecap)));
            if (organizerDiscovered || organizerInvitationShown) RefreshOrganizerInvitation();
        }
    }
}
