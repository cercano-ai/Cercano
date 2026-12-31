namespace Cercano.Desktop;

// Phase 5 adapter seam for the agent's project organizer analysis.
//
// The organizer Analyze RPC is still being added to source/proto/agent.proto. Until it lands,
// this interface describes the call in client terms, and AgentSession does not implement it,
// so live agents report the organizer as unavailable (the manual project controls are not
// affected). The wire binding belongs in a new AgentSession partial that converts
// OrganizerAnalysisRequest to the generated request and the reply to OrganizerSuggestions.
// Every reply is validated again by OrganizerReview.From before anything is shown.

/// <summary>One analysis request: what the user allowed for this run and the revision it was based on.</summary>
public sealed record OrganizerAnalysisRequest(OrganizerScope Scope, long ExpectedRevision);

/// <summary>Agents that can suggest project assignments. Read-only: analysis never changes organization.</summary>
/// <remarks>
/// Implementations pass RpcException through unchanged so WorkspaceViewModel can classify it:
/// UNIMPLEMENTED (older agent), ABORTED (projects changed during analysis), FAILED_PRECONDITION or
/// UNAVAILABLE (no model route), DEADLINE_EXCEEDED (timed out).
/// </remarks>
public interface IProjectOrganizerSession
{
    Task<OrganizerSuggestions> AnalyzeProjectsAsync(OrganizerAnalysisRequest request, CancellationToken token);
}
