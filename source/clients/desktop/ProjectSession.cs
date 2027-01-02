using Grpc.Core;
using Wire = global::Agent;

namespace Cercano.Desktop;

/// <summary>Agent-side named projects (additive Agent RPCs). Older agents answer UNIMPLEMENTED.</summary>
/// <remarks>Calls pass RpcException through unchanged; WorkspaceViewModel classifies them.</remarks>
public interface IProjectSession
{
    /// <summary>Identity of the store the projects live in; sessions never share projects across stores.</summary>
    string? ProjectStore => null;
    Task<Wire.ProjectSnapshot> GetProjectSnapshotAsync(CancellationToken token);
    Task<Wire.ProjectMutationResponse> MutateProjectsAsync(Wire.ProjectMutationRequest request, CancellationToken token);
    Task<Wire.ProjectMutationResponse> UndoProjectActionAsync(Wire.UndoProjectActionRequest request, CancellationToken token);
    Task<Wire.CreateProjectChatResponse> CreateProjectChatAsync(Wire.CreateProjectChatRequest request, CancellationToken token);
}

public sealed partial class AgentSession : IProjectSession
{
    private static readonly TimeSpan ProjectDeadline = TimeSpan.FromSeconds(15);
    string? IProjectSession.ProjectStore => NavigationIdentity;

    // Projects live in the agent's own store, not in one chat, so every call uses the
    // current transport. Read-only viewers never read or write organization.
    public async Task<Wire.ProjectSnapshot> GetProjectSnapshotAsync(CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException("Read-only viewer.");
        using var call = client.GetProjectSnapshotAsync(new(), deadline: DateTime.UtcNow.Add(ProjectDeadline), cancellationToken: token);
        return await call.ResponseAsync.ConfigureAwait(false);
    }

    public async Task<Wire.ProjectMutationResponse> MutateProjectsAsync(Wire.ProjectMutationRequest request, CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException("Read-only viewer.");
        using var call = client.MutateProjectsAsync(request, deadline: DateTime.UtcNow.Add(ProjectDeadline), cancellationToken: token);
        return await call.ResponseAsync.ConfigureAwait(false);
    }

    public async Task<Wire.ProjectMutationResponse> UndoProjectActionAsync(Wire.UndoProjectActionRequest request, CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException("Read-only viewer.");
        using var call = client.UndoProjectActionAsync(request, deadline: DateTime.UtcNow.Add(ProjectDeadline), cancellationToken: token);
        return await call.ResponseAsync.ConfigureAwait(false);
    }

    public async Task<Wire.CreateProjectChatResponse> CreateProjectChatAsync(Wire.CreateProjectChatRequest request, CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException("Read-only viewer.");
        using var call = client.CreateProjectChatAsync(request, deadline: DateTime.UtcNow.Add(ProjectDeadline), cancellationToken: token);
        return await call.ResponseAsync.ConfigureAwait(false);
    }
}

public sealed record ProjectInfo(string Id, string Name, string DefaultDir, int MemberCount);

/// <summary>The action the next Undo reverses. Label is the agent's user-facing text.</summary>
public sealed record ProjectUndo(string ActionId, string Kind, string Label);

/// <summary>A validated, consistent agent snapshot. Chats without a membership are Unfiled.</summary>
public sealed record ProjectState(long Revision, IReadOnlyList<ProjectInfo> Projects,
    IReadOnlyDictionary<string, string> Membership, ProjectUndo? NextUndo)
{
    public static ProjectState Empty { get; } = new(0, [], new Dictionary<string, string>(), null);

    public string? ProjectOf(string conversationId) => Membership.GetValueOrDefault(conversationId);

    /// <summary>Null when the snapshot is internally inconsistent; the caller keeps its previous state.</summary>
    internal static ProjectState? FromWire(Wire.ProjectSnapshot? snapshot)
    {
        if (snapshot == null || snapshot.Revision < 0) return null;
        var projects = new List<ProjectInfo>(snapshot.Projects.Count);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in snapshot.Projects)
        {
            if (string.IsNullOrWhiteSpace(p.Id) || !ids.Add(p.Id) || p.MemberCount < 0) return null;
            projects.Add(new(p.Id, p.Name, p.DefaultDir, p.MemberCount));
        }
        var membership = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var m in snapshot.Memberships)
        {
            // At most one project per chat, and only projects in this snapshot.
            if (string.IsNullOrWhiteSpace(m.ConversationId) || !ids.Contains(m.ProjectId) ||
                !membership.TryAdd(m.ConversationId, m.ProjectId)) return null;
        }
        var undo = snapshot.NextUndo is { ActionId.Length: > 0 } next
            ? new ProjectUndo(next.ActionId, next.Kind, next.Label) : null;
        return new(snapshot.Revision, projects, membership, undo);
    }
}

public enum ProjectSupport { Unknown, Supported, Unsupported }

public enum ProjectOutcome
{
    Applied,
    NoOp,
    /// <summary>The response was lost; the change may or may not exist. Retry reuses the same action identity.</summary>
    Unconfirmed,
    /// <summary>Another client changed projects first. The snapshot was refreshed; nothing was saved.</summary>
    Stale,
    Rejected,
    /// <summary>Undo was refused; nothing changed and the action stays undoable.</summary>
    Conflict,
    /// <summary>The agent has no project support; directory navigation remains and nothing was saved.</summary>
    Unsupported,
    /// <summary>Not attempted (busy, read-only, no session, invalid input, or nothing to undo).</summary>
    Unavailable,
    /// <summary>The agent connection changed before the answer arrived.</summary>
    Superseded,
}

public sealed record ProjectChatResult(ProjectOutcome Outcome, string? ConversationId = null, string? WorkDir = null);

/// <summary>One organization change. Build with the factories; the adapter adds identity and revision.</summary>
public sealed class ProjectChange
{
    internal Wire.ProjectMutationRequest Template { get; }
    private ProjectChange(Wire.ProjectMutationRequest template) => Template = template;

    public static ProjectChange Create(string name, string? defaultDir = null) =>
        new(new() { Create = new() { Name = name, DefaultDir = defaultDir ?? "" } });
    public static ProjectChange Rename(string projectId, string name) =>
        new(new() { Rename = new() { ProjectId = projectId, Name = name } });
    public static ProjectChange SetDefaultDir(string projectId, string? defaultDir) =>
        new(new() { SetDefaultDir = new() { ProjectId = projectId, DefaultDir = defaultDir ?? "" } });
    /// <summary>Deletes the project only; its chats return to Unfiled.</summary>
    public static ProjectChange Delete(string projectId) =>
        new(new() { Delete = new() { ProjectId = projectId } });
    /// <summary>Null or empty <paramref name="projectId"/> moves the chat to Unfiled.</summary>
    public static ProjectChange Move(string conversationId, string? projectId) =>
        new(new() { Move = new() { ConversationId = conversationId, ProjectId = projectId ?? "" } });
    public static ProjectChange Batch(IEnumerable<(string Key, string Name, string? DefaultDir)> newProjects,
        IEnumerable<(string ConversationId, string? ProjectId, string? NewProjectKey)> moves)
    {
        var batch = new Wire.ProjectBatch();
        foreach (var (key, name, dir) in newProjects) batch.NewProjects.Add(new Wire.ProjectNewProject { Key = key, Name = name, DefaultDir = dir ?? "" });
        foreach (var (id, project, key) in moves) batch.Moves.Add(new Wire.ProjectMove { ConversationId = id, ProjectId = project ?? "", NewProjectKey = key ?? "" });
        return new(new() { Batch = batch });
    }

    internal bool Valid => Template.ChangeCase switch
    {
        Wire.ProjectMutationRequest.ChangeOneofCase.Create => !string.IsNullOrWhiteSpace(Template.Create.Name) && DirOk(Template.Create.DefaultDir),
        Wire.ProjectMutationRequest.ChangeOneofCase.Rename => Id(Template.Rename.ProjectId) && !string.IsNullOrWhiteSpace(Template.Rename.Name),
        Wire.ProjectMutationRequest.ChangeOneofCase.SetDefaultDir => Id(Template.SetDefaultDir.ProjectId) && DirOk(Template.SetDefaultDir.DefaultDir),
        Wire.ProjectMutationRequest.ChangeOneofCase.Delete => Id(Template.Delete.ProjectId),
        Wire.ProjectMutationRequest.ChangeOneofCase.Move => Id(Template.Move.ConversationId),
        Wire.ProjectMutationRequest.ChangeOneofCase.Batch => Template.Batch.Moves.Count + Template.Batch.NewProjects.Count != 0 &&
            Template.Batch.NewProjects.All(p => Id(p.Key) && !string.IsNullOrWhiteSpace(p.Name) && DirOk(p.DefaultDir)) &&
            Template.Batch.Moves.All(m => Id(m.ConversationId) && (m.ProjectId.Length == 0 || m.NewProjectKey.Length == 0)),
        _ => false,
    };

    private static bool Id(string value) => !string.IsNullOrWhiteSpace(value);
    // Directories are passed through verbatim; the agent validates them. Only reject relative input locally.
    internal static bool DirOk(string dir) => dir.Length == 0 || Path.IsPathFullyQualified(dir);

    internal bool SameAs(Wire.ProjectMutationRequest sent)
    {
        var copy = sent.Clone();
        copy.ActionId = "";
        copy.ExpectedRevision = 0;
        return copy.Equals(Template);
    }
}
