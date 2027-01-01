using Grpc.Core;
using Wire = global::Agent;

namespace Cercano.Desktop;

// Named project organization (Phase 2 adapter state). Filing is metadata only: nothing
// here touches history rows, selection, transcripts, drafts, queues, running replies or
// any chat's directory. Controls are added in Phase 3.
public sealed partial class WorkspaceViewModel
{
    internal const string ProjectsUnsupported = "This agent does not support projects. Chats stay grouped by folder; nothing was saved.";
    internal const string ProjectsBusy = "A project change is already in progress.";
    internal const string ProjectsUnconfirmed = "Could not confirm the project change. Try again to resend the same change.";
    internal const string ProjectsStale = "Projects changed elsewhere. The list was refreshed; nothing was saved.";
    internal const string ProjectsRejected = "The agent rejected the project change. Nothing was saved.";
    internal const string ProjectsSuperseded = "The agent connection changed before the project change finished. Refresh to check its state.";
    internal const string ProjectsUnavailable = "Project changes are unavailable.";
    internal const string ProjectsReadOnly = "Read-only viewers cannot change projects.";
    internal const string ProjectUndoConflict = "Cannot undo: projects changed elsewhere. Nothing was undone.";
    internal const string ProjectUndoNothing = "Nothing to undo.";

    private ProjectState projectState = ProjectState.Empty;
    private ProjectSupport projectSupport = ProjectSupport.Unknown;
    private CancellationToken projectLifetime;
    // Bumped per agent connection (LoadAsync); fences answers from a replaced session.
    private long projectGeneration;
    private IProjectSession? projectSession;
    private int changingProjects;
    private Task<bool>? projectRefresh;
    private IReadOnlyList<string> projectConflicts = [];
    // An unconfirmed request is resent verbatim (same action identity and revision) so the
    // agent replays it instead of applying it twice.
    private Wire.ProjectMutationRequest? pendingMutation;
    private Wire.UndoProjectActionRequest? pendingUndo;
    private Wire.CreateProjectChatRequest? pendingProjectChat;

    public ProjectState Projects => projectState;
    public ProjectSupport ProjectSupport => projectSupport;
    /// <summary>"Undo …" text for the next shared project action, or null.</summary>
    public string? ProjectUndoLabel => projectSupport == ProjectSupport.Supported ? projectState.NextUndo?.Label : null;
    /// <summary>Reasons the agent gave for refusing the last Undo; empty otherwise.</summary>
    public IReadOnlyList<string> ProjectUndoConflicts => projectConflicts;
    public bool ChangingProjects => Volatile.Read(ref changingProjects) != 0;
    public bool HasPendingProjectRetry => pendingMutation != null || pendingUndo != null || pendingProjectChat != null;

    internal Func<string> NewProjectActionId { get; set; } = () => Guid.NewGuid().ToString("N");
    // Matches the agent's conversation id format (conversation.NewID: 12 random bytes, hex).
    internal Func<string> NewConversationId { get; set; } =
        () => Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(12));

    // Project controls stay hidden until the first snapshot arrives, so a failed first read is
    // repeated a few times. Afterwards window activation still refreshes as usual.
    internal IReadOnlyList<TimeSpan> ProjectRetryDelays { get; set; } =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

    private async Task RetryFirstSnapshotAsync()
    {
        var token = lifetime;
        var generation = projectGeneration;
        foreach (var delay in ProjectRetryDelays)
        {
            try { await Task.Delay(delay, token); }
            catch (OperationCanceledException) { return; }
            if (projectSupport != ProjectSupport.Unknown || !ProjectScopeCurrent(token, generation)) return;
            await RefreshProjectsAsync(); // joins a read that is still running
        }
    }

    private void ResetProjects()
    {
        projectState = ProjectState.Empty;
        // Fakes and older session types without the adapter keep folder navigation.
        projectSupport = agent is IProjectSession ? ProjectSupport.Unknown : ProjectSupport.Unsupported;
        projectLifetime = lifetime;
        projectGeneration++;
        projectSession = agent as IProjectSession;
        projectRefresh = null;
        projectConflicts = [];
        pendingMutation = null;
        pendingUndo = null;
        pendingProjectChat = null;
        ProjectsChanged();
        if (projectSupport == ProjectSupport.Unknown) _ = RetryFirstSnapshotAsync();
    }

    // Same agent store, new owning session: keep state and any pending retry identity;
    // answers to calls made through the previous session are superseded.
    private void RebindProjects()
    {
        projectGeneration++;
        projectRefresh = null;
        projectSession = agent as IProjectSession;
        if (projectSession == null) MarkProjectsUnsupported();
        // The first snapshot was still on its way through the previous session: read it again.
        else if (projectSupport == ProjectSupport.Unknown)
        {
            _ = RefreshProjectsAsync();
            _ = RetryFirstSnapshotAsync();
        }
    }

    private void ProjectsChanged()
    {
        Changed(nameof(Projects));
        Changed(nameof(ProjectSupport));
        Changed(nameof(ProjectUndoLabel));
        Changed(nameof(ProjectUndoConflicts));
        Changed(nameof(HasPendingProjectRetry));
        FollowSelectedGroup();
        Changed(nameof(NamedProjects));
        Changed(nameof(CanOrganizeProjects));
        Changed(nameof(Chats)); // search also matches project names
        Changed(nameof(Sidebar));
    }

    // The scope is the agent connection (LoadAsync), not the owned chat: switching or
    // starting chats keeps the same store and must not drop a pending retry.
    private bool ProjectScopeCurrent(CancellationToken token, long generation) =>
        !token.IsCancellationRequested && token == lifetime && projectLifetime == token && generation == projectGeneration &&
        projectSession != null && ReferenceEquals(agent, projectSession) && !Viewing;

    private bool ApplyProjectSnapshot(Wire.ProjectSnapshot? snapshot)
    {
        if (ProjectState.FromWire(snapshot) is not { } next) return false;
        // Out-of-order answers within one connection never move the revision backwards.
        if (projectSupport == ProjectSupport.Supported && next.Revision < projectState.Revision) return false;
        projectState = next;
        projectSupport = ProjectSupport.Supported;
        // A newer snapshot that already shows the pending action's Undo step confirms it.
        if (pendingMutation is { } m && next.NextUndo?.ActionId == m.ActionId) pendingMutation = null;
        // A pending project chat stays pending: only its replayed answer carries the validated directory.
        ProjectsChanged();
        return true;
    }

    private void MarkProjectsUnsupported()
    {
        projectSupport = ProjectSupport.Unsupported;
        projectState = ProjectState.Empty;
        pendingMutation = null;
        pendingUndo = null;
        pendingProjectChat = null;
        ProjectsChanged();
    }

    /// <summary>Re-reads every project (including empty ones) and all memberships. Failures keep the current state.</summary>
    public Task<bool> RefreshProjectsAsync()
    {
        if (projectRefresh is { IsCompleted: false } running) return running;
        return projectRefresh = Refresh();

        async Task<bool> Refresh()
        {
            var session = agent as IProjectSession;
            var token = lifetime;
            var generation = projectGeneration;
            if (session == null || !ProjectScopeCurrent(token, generation) || projectSupport == ProjectSupport.Unsupported) return false;
            Wire.ProjectSnapshot snapshot;
            try { snapshot = await session.GetProjectSnapshotAsync(token); }
            catch (RpcException unsupported) when (unsupported.StatusCode == StatusCode.Unimplemented)
            {
                if (ProjectScopeCurrent(token, generation)) MarkProjectsUnsupported();
                return false;
            }
            catch (Exception error) when (error is RpcException or OperationCanceledException or IOException or InvalidOperationException)
            {
                return false;
            }
            return ProjectScopeCurrent(token, generation) && ApplyProjectSnapshot(snapshot);
        }
    }

    /// <summary>Applies one project action. Resending the same change after an unconfirmed answer reuses its identity.</summary>
    public async Task<ProjectOutcome> ChangeProjectsAsync(ProjectChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        await EnsureProjectSnapshotAsync();
        if (Refuse() is { } refused) return refused;
        if (!change.Valid)
        {
            Status = ProjectsRejected;
            return ProjectOutcome.Unavailable;
        }
        var session = (IProjectSession)agent!;
        var token = lifetime;
        var generation = projectGeneration;
        if (!Enter()) return ProjectOutcome.Unavailable;
        try
        {
            var request = pendingMutation is { } pending && change.SameAs(pending) ? pending : Prepare();
            pendingUndo = null;
            pendingProjectChat = null;
            pendingMutation = request;
            Wire.ProjectMutationResponse response;
            try { response = await session.MutateProjectsAsync(request, token); }
            catch (Exception error) when (error is RpcException or OperationCanceledException or IOException or InvalidOperationException)
            {
                return await Failed(error, token, generation, () => pendingMutation = null, request.ActionId);
            }
            if (!ProjectScopeCurrent(token, generation)) return Superseded(token);
            pendingMutation = null;
            if (response.Result is not { } result || result.ActionId != request.ActionId)
            {
                Status = ProjectsUnconfirmed;
                pendingMutation = request; // Malformed answer: the same identity is still safe to resend.
                _ = await RefreshProjectsAsync();
                return ProjectOutcome.Unconfirmed;
            }
            if (!ApplyProjectSnapshot(response.Snapshot)) await RefreshProjectsAsync();
            Status = result.NoOp ? "No project change was needed." : "Projects updated.";
            return result.NoOp ? ProjectOutcome.NoOp : ProjectOutcome.Applied;
        }
        finally { Exit(); }

        Wire.ProjectMutationRequest Prepare()
        {
            var request = change.Template.Clone();
            request.ActionId = NewProjectActionId();
            request.ExpectedRevision = projectState.Revision;
            return request;
        }
    }

    /// <summary>Undoes the newest shared project action the user was shown (<see cref="ProjectUndoLabel"/>).</summary>
    public async Task<ProjectOutcome> UndoProjectAsync()
    {
        await EnsureProjectSnapshotAsync();
        if (Refuse() is { } refused) return refused;
        var target = pendingUndo?.TargetActionId ?? projectState.NextUndo?.ActionId;
        if (target == null)
        {
            Status = ProjectUndoNothing;
            return ProjectOutcome.Unavailable;
        }
        var session = (IProjectSession)agent!;
        var token = lifetime;
        var generation = projectGeneration;
        if (!Enter()) return ProjectOutcome.Unavailable;
        try
        {
            var request = pendingUndo ?? new Wire.UndoProjectActionRequest { ActionId = NewProjectActionId(), TargetActionId = target };
            pendingMutation = null;
            pendingProjectChat = null;
            pendingUndo = request;
            projectConflicts = [];
            Wire.ProjectMutationResponse response;
            try { response = await session.UndoProjectActionAsync(request, token); }
            catch (Exception error) when (error is RpcException or OperationCanceledException or IOException or InvalidOperationException)
            {
                return await Failed(error, token, generation, () => pendingUndo = null, null);
            }
            if (!ProjectScopeCurrent(token, generation)) return Superseded(token);
            pendingUndo = null;
            if (!ApplyProjectSnapshot(response.Snapshot)) await RefreshProjectsAsync();
            if (response.Result == null)
            {
                // Refused: nothing changed and the action stays undoable.
                projectConflicts = response.UndoConflictReasons.ToArray();
                Changed(nameof(ProjectUndoConflicts));
                Status = ProjectUndoConflict;
                return ProjectOutcome.Conflict;
            }
            Status = "Project action undone.";
            return ProjectOutcome.Applied;
        }
        finally { Exit(); Changed(nameof(HasPendingProjectRetry)); }
    }

    /// <summary>
    /// Creates an ordinary chat row inside a project, in <paramref name="workDir"/> or else the
    /// project's default directory. Existing chats are never moved or re-pathed. The new row is
    /// added to the list; taking ownership and selection are left to the caller.
    /// </summary>
    public async Task<ProjectChatResult> CreateProjectChatAsync(string projectId, string? workDir = null)
    {
        await EnsureProjectSnapshotAsync();
        if (Refuse() is { } refused) return new(refused);
        workDir ??= "";
        if (string.IsNullOrWhiteSpace(projectId) || !ProjectChange.DirOk(workDir) ||
            projectState.Projects.All(p => p.Id != projectId))
        {
            Status = ProjectsRejected;
            return new(ProjectOutcome.Unavailable);
        }
        var session = (IProjectSession)agent!;
        var token = lifetime;
        var generation = projectGeneration;
        if (!Enter()) return new(ProjectOutcome.Unavailable);
        try
        {
            var request = pendingProjectChat is { } pending && pending.ProjectId == projectId && pending.WorkDir == workDir
                ? pending
                : new Wire.CreateProjectChatRequest
                {
                    ActionId = NewProjectActionId(), ExpectedRevision = projectState.Revision,
                    ProjectId = projectId, ConversationId = NewConversationId(), WorkDir = workDir,
                };
            pendingMutation = null;
            pendingUndo = null;
            pendingProjectChat = request;
            Wire.CreateProjectChatResponse response;
            try { response = await session.CreateProjectChatAsync(request, token); }
            catch (Exception error) when (error is RpcException or OperationCanceledException or IOException or InvalidOperationException)
            {
                return new(await Failed(error, token, generation, () => pendingProjectChat = null, null));
            }
            if (!ProjectScopeCurrent(token, generation)) return new(Superseded(token));
            // The agent must create exactly the identity we asked for, in a real directory.
            if (response.ConversationId != request.ConversationId || !Path.IsPathFullyQualified(response.WorkDir) ||
                (workDir.Length != 0 && response.WorkDir != workDir))
            {
                Status = ProjectsUnconfirmed;
                _ = await RefreshProjectsAsync();
                return new(ProjectOutcome.Unconfirmed);
            }
            pendingProjectChat = null;
            if (!ApplyProjectSnapshot(response.Snapshot)) await RefreshProjectsAsync();
            if (history.All(c => c.Id != response.ConversationId))
            {
                history = [new ChatSummary(response.ConversationId, "New chat", response.WorkDir, ""), ..history];
                connectedStatus = $"{endpoint}  ·  {history.Count} chats";
                Changed(nameof(Chats));
                Changed(nameof(Sidebar));
            }
            Status = "Chat created in project.";
            return new(ProjectOutcome.Applied, response.ConversationId, response.WorkDir);
        }
        finally { Exit(); Changed(nameof(HasPendingProjectRetry)); }
    }

    // A change must carry a real revision: read once if the load-time snapshot has not arrived.
    private async Task EnsureProjectSnapshotAsync()
    {
        if (projectSupport == ProjectSupport.Unknown && !Viewing) await RefreshProjectsAsync();
    }

    private ProjectOutcome? Refuse()
    {
        if (Viewing)
        {
            Status = ProjectsReadOnly;
            return ProjectOutcome.Unavailable;
        }
        if (projectSupport == ProjectSupport.Unsupported)
        {
            Status = ProjectsUnsupported;
            return ProjectOutcome.Unsupported;
        }
        if (agent is not IProjectSession || !ProjectScopeCurrent(lifetime, projectGeneration))
        {
            if (agent != null && agent is not IProjectSession) MarkProjectsUnsupported();
            Status = agent is null or IProjectSession ? ProjectsUnavailable : ProjectsUnsupported;
            return agent is null or IProjectSession ? ProjectOutcome.Unavailable : ProjectOutcome.Unsupported;
        }
        if (ChangingProjects)
        {
            Status = ProjectsBusy;
            return ProjectOutcome.Unavailable;
        }
        if (projectSupport != ProjectSupport.Supported)
        {
            Status = ProjectsUnavailable; // Snapshot unreadable: never write against an unknown revision.
            return ProjectOutcome.Unavailable;
        }
        return null;
    }

    private bool Enter()
    {
        if (Interlocked.CompareExchange(ref changingProjects, 1, 0) == 0)
        {
            Changed(nameof(ChangingProjects));
            return true;
        }
        Status = ProjectsBusy;
        return false;
    }

    private void Exit()
    {
        Volatile.Write(ref changingProjects, 0);
        Changed(nameof(ChangingProjects));
    }

    private ProjectOutcome Superseded(CancellationToken token)
    {
        if (!lifetime.IsCancellationRequested) Status = ProjectsSuperseded;
        return ProjectOutcome.Superseded;
    }

    // Classifies a failed call. Only a definite refusal clears the pending identity; a
    // lost answer keeps it so the next attempt is a replay, not a second change.
    private async Task<ProjectOutcome> Failed(Exception error, CancellationToken token, long generation, Action clearPending, string? confirmable)
    {
        if (!ProjectScopeCurrent(token, generation)) return Superseded(token);
        switch (error)
        {
            case RpcException { StatusCode: StatusCode.Unimplemented }:
                MarkProjectsUnsupported();
                Status = ProjectsUnsupported;
                return ProjectOutcome.Unsupported;
            case RpcException { StatusCode: StatusCode.Aborted }:
                clearPending();
                await RefreshProjectsAsync();
                Status = ProjectsStale;
                return ProjectOutcome.Stale;
            case RpcException { StatusCode: StatusCode.InvalidArgument or StatusCode.NotFound or StatusCode.AlreadyExists or
                StatusCode.FailedPrecondition or StatusCode.PermissionDenied or StatusCode.Unauthenticated or StatusCode.OutOfRange }:
                clearPending();
                await RefreshProjectsAsync();
                Status = ProjectsRejected; // Never surface agent-supplied status details.
                return ProjectOutcome.Rejected;
            default:
                await RefreshProjectsAsync();
                if (confirmable != null && projectState.NextUndo?.ActionId == confirmable)
                {
                    // The answer was lost but the agent's history shows this exact action.
                    clearPending();
                    Status = "Projects updated.";
                    return ProjectOutcome.Applied;
                }
                Status = ProjectsUnconfirmed;
                Changed(nameof(HasPendingProjectRetry));
                return ProjectOutcome.Unconfirmed;
        }
    }
}
