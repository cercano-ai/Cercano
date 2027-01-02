using Grpc.Core;
using Wire = global::Agent;

namespace Cercano.Desktop;

// Phase 5 item 4: Apply for a review the agent issued. The approved result is sent once, by the
// review's own references, as one batch (one labeled Undo step). The agent re-checks every chat:
// a stale, expired or changed review writes nothing, keeps the user's edits visible and asks for a
// fresh analysis. A lost answer keeps the same action identity so trying again cannot apply twice.
public sealed partial class WorkspaceViewModel
{
    private Wire.ApplyOrganizerReviewRequest? pendingOrganizerApply;

    // The pending request still describes this review exactly (action identity aside).
    private bool OrganizerApplyMatches(OrganizerReview review) =>
        pendingOrganizerApply is { } pending && review.ToApplyRequest() is { } next && SameApply(pending, next);

    private static bool SameApply(Wire.ApplyOrganizerReviewRequest a, Wire.ApplyOrganizerReviewRequest b)
    {
        var x = a.Clone();
        var y = b.Clone();
        x.ActionId = y.ActionId = "";
        return x.Equals(y);
    }

    private async Task<ProjectOutcome> ApplyBoundReviewAsync(OrganizerReview review)
    {
        var connection = ProjectConnection;
        if (connection == null)
        {
            organizerMessage = Status = ProjectsUnavailable;
            Changed(nameof(OrganizerMessage));
            return ProjectOutcome.Unavailable;
        }
        if (connection is not IOrganizerApplySession session)
        {
            organizerUnsupported = true;
            ResetOrganizer(OrganizerUnsupported);
            return ProjectOutcome.Unsupported;
        }
        var retrying = OrganizerApplyMatches(review);
        if (!retrying && review.Expired(DateTimeOffset.UtcNow)) review.RequireAnalysis(expiredReview: true);
        if (!retrying && review.NeedsAnalysis)
        {
            organizerStep = OrganizerStep.Review;
            organizerMessage = review.Expired(DateTimeOffset.UtcNow) ? OrganizerExpired : OrganizerReanalyze;
            OrganizerChanged();
            return ProjectOutcome.Stale;
        }
        if (Refuse() is { } refused)
        {
            organizerMessage = Status;
            Changed(nameof(OrganizerMessage));
            return refused;
        }
        if (review.ToApplyRequest() is not { } next)
        {
            organizerStep = OrganizerStep.Review;
            organizerMessage = OrganizerMalformed;
            OrganizerChanged();
            return ProjectOutcome.Rejected;
        }
        var token = lifetime;
        var generation = projectGeneration;
        if (!Enter()) return ProjectOutcome.Unavailable;
        var request = retrying ? pendingOrganizerApply! : next;
        if (!retrying) request.ActionId = NewProjectActionId();
        pendingOrganizerApply = request;
        organizerStep = OrganizerStep.Applying;
        organizerMessage = null;
        OrganizerChanged();
        ProjectOutcome outcome;
        Wire.ProjectMutationResponse? response = null;
        try
        {
            try { response = await session.ApplyOrganizerReviewAsync(request, token); }
            catch (Exception error) when (error is RpcException or OperationCanceledException or IOException or InvalidOperationException)
            {
                outcome = await ApplyFailed(error);
                return Settle(outcome);
            }
            if (!ProjectScopeCurrent(token, generation, connection)) return Settle(Superseded(token));
            if (response.Result is not { } result || result.ActionId != request.ActionId)
            {
                // Malformed answer: the same identity is still safe to resend.
                await RefreshProjectsAsync();
                if (projectState.NextUndo?.ActionId == request.ActionId) return Settle(ProjectOutcome.Applied);
                Status = ProjectsUnconfirmed;
                return Settle(ProjectOutcome.Unconfirmed);
            }
            if (!ApplyProjectSnapshot(response.Snapshot)) await RefreshProjectsAsync();
            return Settle(result.NoOp ? ProjectOutcome.NoOp : ProjectOutcome.Applied);
        }
        finally { Exit(); }

        async Task<ProjectOutcome> ApplyFailed(Exception error)
        {
            if (!ProjectScopeCurrent(token, generation, connection)) return Superseded(token);
            switch (error)
            {
                case RpcException { StatusCode: StatusCode.Unimplemented }:
                    pendingOrganizerApply = null;
                    organizerUnsupported = true;
                    return ProjectOutcome.Unsupported;
                case RpcException { StatusCode: StatusCode.FailedPrecondition }:
                    pendingOrganizerApply = null; // expired or unknown review: nothing written
                    review.RequireAnalysis(expiredReview: true);
                    return ProjectOutcome.Stale;
                case RpcException { StatusCode: StatusCode.Aborted }:
                    pendingOrganizerApply = null; // projects or a chat changed: nothing written
                    review.RequireAnalysis(expiredReview: false);
                    await RefreshProjectsAsync();
                    return ProjectOutcome.Stale;
                case RpcException { StatusCode: StatusCode.InvalidArgument or StatusCode.NotFound or StatusCode.AlreadyExists or
                    StatusCode.PermissionDenied or StatusCode.Unauthenticated or StatusCode.OutOfRange }:
                    pendingOrganizerApply = null;
                    await RefreshProjectsAsync();
                    Status = ProjectsRejected; // never surface agent-supplied details
                    return ProjectOutcome.Rejected;
                default:
                    // Lost answer: the agent's history decides whether this exact action landed.
                    await RefreshProjectsAsync();
                    if (projectState.NextUndo?.ActionId == request.ActionId) return ProjectOutcome.Applied;
                    Status = ProjectsUnconfirmed;
                    return ProjectOutcome.Unconfirmed;
            }
        }

        ProjectOutcome Settle(ProjectOutcome result)
        {
            Changed(nameof(HasPendingProjectRetry));
            if (organizerStep != OrganizerStep.Applying || !ReferenceEquals(organizerReview, review))
                return result; // closed, replaced or switched away: nothing to show
            switch (result)
            {
                case ProjectOutcome.Applied:
                case ProjectOutcome.NoOp:
                    pendingOrganizerApply = null;
                    var moved = request.Assignments.Count;
                    var created = request.NewProjects.Count;
                    _ = FinishAppliedAsync(result, moved, created);
                    break;
                case ProjectOutcome.Stale:
                    organizerStep = OrganizerStep.Review;
                    organizerMessage = review.Expired(DateTimeOffset.UtcNow) || review.ExpiredByAgent ? OrganizerExpired : OrganizerReanalyze;
                    OrganizerChanged();
                    break;
                case ProjectOutcome.Unsupported:
                    ResetOrganizer(OrganizerUnsupported);
                    break;
                case ProjectOutcome.Superseded:
                    ResetOrganizer(OrganizerLost);
                    break;
                default:
                    organizerStep = OrganizerStep.Confirm;
                    organizerMessage = Status;
                    OrganizerChanged();
                    break;
            }
            return result;
        }

    }

    // The Undo control names the batch; read the history if the answer carried no usable snapshot.
    private async Task FinishAppliedAsync(ProjectOutcome outcome, int moved, int created)
    {
        if (outcome == ProjectOutcome.Applied && ProjectUndoLabel == null) await RefreshProjectsAsync();
        if (organizerStep != OrganizerStep.Applying) return;
        var what = Plural(moved, "chat") + (created > 0 ? $" into {Plural(created, "new project")}" : "");
        ResetOrganizer(outcome == ProjectOutcome.NoOp ? "No project change was needed." :
            ProjectUndoLabel != null ? $"Filed {what}. Press Cmd/Ctrl+Z to reverse it." : $"Filed {what}.");

        static string Plural(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";
    }
}
