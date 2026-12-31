using Wire = global::Agent;

namespace Cercano.Desktop;

// Phase 5 items 2-4 wire binding for the agent organizer contract (source/proto/agent.proto):
// AnalyzeProjectOrganization writes nothing and returns an expiring review bound to this caller;
// ApplyOrganizerReview applies the user-approved assignments, by review-local reference, as one
// batch (one Undo step), and rejects stale or changed chats with nothing written.
// RpcException passes through unchanged so WorkspaceViewModel can classify it.

/// <summary>Agents that apply an organizer review by its review-local references.</summary>
public interface IOrganizerApplySession
{
    /// <summary>Retrying with the same review id, action id and request returns the stored result.</summary>
    Task<Wire.ProjectMutationResponse> ApplyOrganizerReviewAsync(Wire.ApplyOrganizerReviewRequest request, CancellationToken token);
}

public sealed partial class AgentSession : IProjectOrganizerSession, IOrganizerApplySession
{
    // Analysis calls a model over many chats; it gets longer than ordinary project calls, and the
    // user can cancel it at any time.
    private static readonly TimeSpan OrganizerAnalysisDeadline = TimeSpan.FromMinutes(5);

    public async Task<OrganizerSuggestions> AnalyzeProjectsAsync(OrganizerAnalysisRequest request, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (viewer) throw new InvalidOperationException("Read-only viewer.");
        var scope = request.Scope;
        using var call = client.AnalyzeProjectOrganizationAsync(new Wire.AnalyzeProjectOrganizationRequest
        {
            SuggestNewProjects = scope.SuggestNew, MatchExistingProjects = scope.MatchExisting,
            IncludeArchived = scope.IncludeArchived, IncludeRecaps = scope.IncludeRecaps,
        }, deadline: DateTime.UtcNow.Add(OrganizerAnalysisDeadline), cancellationToken: token);
        return OrganizerWire.FromWire(await call.ResponseAsync.ConfigureAwait(false), scope);
    }

    public async Task<Wire.ProjectMutationResponse> ApplyOrganizerReviewAsync(Wire.ApplyOrganizerReviewRequest request, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (viewer) throw new InvalidOperationException("Read-only viewer.");
        using var call = client.ApplyOrganizerReviewAsync(request, deadline: DateTime.UtcNow.Add(ProjectDeadline), cancellationToken: token);
        return await call.ResponseAsync.ConfigureAwait(false);
    }
}

/// <summary>Maps an agent review to client suggestions. Anything inconsistent becomes unusable, never partial.</summary>
internal static class OrganizerWire
{
    public static OrganizerSuggestions FromWire(Wire.OrganizerReview reply, OrganizerScope scope)
    {
        // The agent must answer for the scope this run asked for.
        if (reply.Revision < 0 || reply.SuggestNewProjects != scope.SuggestNew || reply.MatchExistingProjects != scope.MatchExisting ||
            reply.IncludeArchived != scope.IncludeArchived || reply.IncludeRecaps != scope.IncludeRecaps)
            return OrganizerSuggestions.Unusable;
        // Empty review id: nothing to organize.
        if (reply.ReviewId.Length == 0)
            return reply.Candidates.Count == 0 && reply.ExistingGroups.Count == 0 && reply.NewGroups.Count == 0 && reply.NeedsReview.Count == 0
                ? new(reply.Revision, [], [], [], reply.Truncated)
                : OrganizerSuggestions.Unusable;
        var chatByRef = new Dictionary<string, string>(StringComparer.Ordinal);
        var chatRefs = new Dictionary<string, string>(StringComparer.Ordinal);
        var candidates = new Dictionary<string, OrganizerCandidateInfo>(StringComparer.Ordinal);
        foreach (var c in reply.Candidates)
        {
            if (c.Ref.Length == 0 || c.ConversationId.Length == 0 || !chatByRef.TryAdd(c.Ref, c.ConversationId) || !chatRefs.TryAdd(c.ConversationId, c.Ref))
                return OrganizerSuggestions.Unusable;
            candidates[c.ConversationId] = new(c.Title, c.Folder, c.Archived);
        }
        var projectByRef = new Dictionary<string, string>(StringComparer.Ordinal);
        var projectRefs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in reply.Projects)
            if (p.Ref.Length == 0 || p.ProjectId.Length == 0 || !projectByRef.TryAdd(p.Ref, p.ProjectId) || !projectRefs.TryAdd(p.ProjectId, p.Ref))
                return OrganizerSuggestions.Unusable;

        var placed = new HashSet<string>(StringComparer.Ordinal);
        List<string>? Chats(IEnumerable<string> refs)
        {
            var ids = new List<string>();
            foreach (var r in refs)
            {
                if (!chatByRef.TryGetValue(r, out var id) || !placed.Add(r)) return null;
                ids.Add(id);
            }
            return ids;
        }
        var existing = new List<OrganizerExistingSuggestion>();
        foreach (var g in reply.ExistingGroups)
        {
            if (!projectByRef.TryGetValue(g.ProjectRef, out var pid) || Chats(g.ChatRefs) is not { } ids) return OrganizerSuggestions.Unusable;
            existing.Add(new(pid, ids));
        }
        var created = new List<OrganizerNewSuggestion>();
        foreach (var g in reply.NewGroups)
        {
            if (Chats(g.ChatRefs) is not { } ids) return OrganizerSuggestions.Unusable;
            created.Add(new(g.Label, ids));
        }
        if (Chats(reply.NeedsReview) is not { } review) return OrganizerSuggestions.Unusable;
        // Every candidate appears exactly once across the groups and Needs review.
        if (placed.Count != chatByRef.Count) return OrganizerSuggestions.Unusable;
        var expires = reply.ExpiresAtUnixMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(reply.ExpiresAtUnixMs) : DateTimeOffset.MaxValue;
        var partial = reply.Truncated || reply.FailedChunks > 0 || reply.RejectedChunks > 0;
        return new(reply.Revision, existing, created, review, partial,
            new OrganizerApplyBinding(reply.ReviewId, reply.Revision, expires, chatRefs, projectRefs, candidates));
    }
}
