using System.ComponentModel;
using Grpc.Core;

namespace Cercano.Desktop;

public enum OrganizerStep { Closed, Scope, Analyzing, Review, Confirm, Applying }

// Phase 5 items 2-4: scope → analysis → review → confirmation. Analysis runs only when asked and
// is only a proposal; Apply is the one write, sent as a single batch so it is one labeled Undo step.
// Cancel, failures and malformed answers leave organization unchanged and add no Undo step.
public sealed partial class WorkspaceViewModel
{
    internal const string OrganizerUnsupported = "This agent cannot suggest projects. You can still file chats by hand.";
    internal const string OrganizerCancelled = "Analysis cancelled. Nothing changed.";
    internal const string OrganizerMalformed = "The suggestions could not be used. Nothing changed. Try again.";
    internal const string OrganizerNoRoute = "No model is available for project suggestions. Check Routing settings. Nothing changed.";
    internal const string OrganizerTimedOut = "Analysis took too long. Nothing changed. Try again.";
    internal const string OrganizerFailed = "Analysis failed. Nothing changed. Try again.";
    internal const string OrganizerChangedDuringAnalysis = "Projects changed during analysis. Nothing changed. Analyze again.";
    internal const string OrganizerRefreshed = "Projects changed elsewhere. The review was updated; check it before applying.";
    internal const string OrganizerNothingToFile = "Every chat in scope is already in a project.";
    internal const string OrganizerReanalyze = "Projects changed since this analysis. Nothing changed. Your edits are kept; go Back and analyze again to apply.";
    internal const string OrganizerExpired = "This review expired. Nothing changed. Go Back and analyze again.";
    internal const string OrganizerLost = "The agent connection changed. The organizer closed; nothing was saved.";

    private OrganizerStep organizerStep;
    private OrganizerScope organizerScope = new();
    private OrganizerReview? organizerReview;
    private string? organizerMessage;
    private bool organizerUnsupported;
    private bool organizerFailedLast;
    private bool watchingOrganizer;
    private bool organizerWelcome;
    private CancellationToken organizerLifetime;
    private CancellationTokenSource? organizerAnalysis;

    public OrganizerStep OrganizerStep => organizerStep;
    public OrganizerReview? OrganizerReview => organizerReview;
    /// <summary>The latest organizer feedback (failure, cancellation or refresh), or null.</summary>
    public string? OrganizerMessage => organizerMessage;
    /// <summary>The last analysis failed; the Analyze action reads "Try again".</summary>
    public bool OrganizerCanRetry => organizerFailedLast;
    /// <summary>An Apply answer was lost; applying again resends the same action.</summary>
    public bool OrganizerApplyPending => organizerReview is { } r &&
        (r.Binding != null ? OrganizerApplyMatches(r) : pendingMutation is { } p && r.ToChange().SameAs(p));
    public bool CanUseProjectOrganizer => CanOrganizeProjects && !organizerUnsupported && ProjectConnection is IProjectOrganizerSession;

    /// <summary>Choices for the next analysis. Archived chats and recaps reset to off each time the organizer opens.</summary>
    public OrganizerScope OrganizerScope
    {
        get => organizerScope;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (organizerStep != OrganizerStep.Scope || value == organizerScope) return;
            organizerScope = value;
            OrganizerChanged();
        }
    }

    /// <summary>The organizer opened itself for the first-time invitation and nothing was analyzed yet.</summary>
    public bool OrganizerWelcome => organizerWelcome;

    /// <summary>First-time introduction, shown only while <see cref="OrganizerWelcome"/>.</summary>
    public string OrganizerWelcomeText
    {
        get
        {
            var n = ScopeCandidateCount(new());
            return $"Welcome to Cercano Desktop. We found {(n == 1 ? "1 unfiled chat" : $"{n} unfiled chats")}. " +
                "Cercano can group chats from the command line into projects in the sidebar so they’re easier to find. " +
                "You can skip this and choose Organize projects from the sidebar anytime.";
        }
    }

    /// <summary>Whether the scope step's Advanced options are showing. Collapsed for every run.</summary>
    internal bool OrganizerAdvanced { get; set; }

    /// <summary>Unfiled chats the current scope would send (titles and folder names only).</summary>
    public int OrganizerCandidateCount => ScopeCandidateCount(organizerScope);

    // The agent's whole-history count, when it reports one, covers chats this list has not loaded.
    private int ScopeCandidateCount(OrganizerScope scope)
    {
        var local = OrganizerCandidates(scope).Count();
        if (agentOrganizerCounts is not { } counts) return local;
        return Math.Max(local, counts.Unfiled + (scope.IncludeArchived ? counts.ArchivedUnfiled : 0));
    }

    private IEnumerable<ChatSummary> OrganizerCandidates(OrganizerScope scope) =>
        history.Where(c => projectState.ProjectOf(c.Id) == null && (scope.IncludeArchived || !c.Archived));

    /// <summary>Opens the organizer on the scope step with a fresh run. Returns false when unavailable.</summary>
    public bool OpenProjectOrganizer(bool welcome = false)
    {
        if (organizerStep != OrganizerStep.Closed) return true;
        if (!CanUseProjectOrganizer)
        {
            Status = CanOrganizeProjects ? OrganizerUnsupported : Viewing ? ProjectsReadOnly : ProjectsUnsupported;
            return false;
        }
        if (!watchingOrganizer)
        {
            watchingOrganizer = true;
            PropertyChanged += WatchOrganizer;
        }
        organizerLifetime = lifetime;
        organizerScope = new(); // optional data access is chosen per run
        organizerWelcome = welcome;
        OrganizerAdvanced = false;
        organizerReview = null;
        organizerMessage = OrganizerCandidateCount == 0 ? OrganizerNothingToFile : null;
        organizerFailedLast = false;
        organizerStep = OrganizerStep.Scope;
        OrganizerChanged();
        return true;
    }

    /// <summary>Closes without changing anything. Refused only while Apply is in flight.</summary>
    public bool CloseProjectOrganizer()
    {
        if (organizerStep == OrganizerStep.Applying) return false;
        ResetOrganizer(null);
        return true;
    }

    private void StopOrganizerAnalysis()
    {
        var run = organizerAnalysis;
        organizerAnalysis = null;
        try { run?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private void ResetOrganizer(string? status)
    {
        StopOrganizerAnalysis();
        pendingOrganizerApply = null;
        organizerReview = null;
        organizerMessage = null;
        organizerFailedLast = false;
        organizerWelcome = false;
        organizerScope = new();
        var was = organizerStep;
        organizerStep = OrganizerStep.Closed;
        if (status != null) Status = status;
        if (was != OrganizerStep.Closed) OrganizerChanged();
    }

    private void OrganizerChanged()
    {
        Changed(nameof(OrganizerStep));
        Changed(nameof(OrganizerScope));
        Changed(nameof(OrganizerReview));
        Changed(nameof(OrganizerMessage));
        Changed(nameof(OrganizerCanRetry));
        Changed(nameof(OrganizerApplyPending));
        Changed(nameof(OrganizerCandidateCount));
        Changed(nameof(CanUseProjectOrganizer));
    }

    /// <summary>Call after editing <see cref="OrganizerReview"/> so summaries refresh.</summary>
    public void OrganizerEdited()
    {
        if (organizerStep is OrganizerStep.Review or OrganizerStep.Confirm) Changed(nameof(OrganizerReview));
    }

    private void SetOrganizerMessage(string? message)
    {
        organizerMessage = message;
        Changed(nameof(OrganizerMessage));
    }

    /// <summary>Back: Confirm → Review → Scope. Edits are kept.</summary>
    public bool OrganizerBack()
    {
        switch (organizerStep)
        {
            case OrganizerStep.Confirm: organizerStep = OrganizerStep.Review; break;
            case OrganizerStep.Review: organizerStep = OrganizerStep.Scope; break;
            default: return false;
        }
        organizerMessage = null;
        OrganizerChanged();
        return true;
    }

    /// <summary>Returns from the scope step to the review kept from this run.</summary>
    public bool ResumeOrganizerReview()
    {
        if (organizerStep != OrganizerStep.Scope || organizerReview == null) return false;
        organizerStep = OrganizerStep.Review;
        organizerMessage = null;
        RebaseOrganizerIfStale();
        OrganizerChanged();
        return true;
    }

    /// <summary>Review → Confirm when the edited review is valid and moves at least one chat.</summary>
    public bool OrganizerContinue()
    {
        if (organizerStep != OrganizerStep.Review || organizerReview?.Summarize() is not { CanApply: true }) return false;
        organizerStep = OrganizerStep.Confirm;
        organizerMessage = null;
        OrganizerChanged();
        return true;
    }

    /// <summary>Stops a running analysis. Nothing changes; the scope step stays open.</summary>
    public void CancelOrganizerAnalysis()
    {
        if (organizerStep != OrganizerStep.Analyzing) return;
        StopOrganizerAnalysis();
        organizerStep = OrganizerStep.Scope;
        organizerMessage = OrganizerCancelled;
        organizerFailedLast = false;
        OrganizerChanged();
    }

    /// <summary>Runs one analysis for the current scope. Returns true when a review is ready.</summary>
    public async Task<bool> AnalyzeProjectsAsync()
    {
        if (organizerStep != OrganizerStep.Scope || !organizerScope.Valid) return false;
        if (!OrganizerScopeLive()) return false;
        await EnsureProjectSnapshotAsync();
        if (organizerStep != OrganizerStep.Scope || !OrganizerScopeLive()) return false;
        if (ProjectConnection is not IProjectOrganizerSession session || !CanOrganizeProjects)
        {
            organizerUnsupported = ProjectConnection is { } connection && connection is not IProjectOrganizerSession;
            Fail(organizerUnsupported ? OrganizerUnsupported : ProjectsUnavailable);
            return false;
        }
        var scope = organizerScope;
        if (ScopeCandidateCount(scope) == 0)
        {
            SetOrganizerMessage(OrganizerNothingToFile);
            return false;
        }
        var token = lifetime;
        var run = CancellationTokenSource.CreateLinkedTokenSource(token);
        pendingOrganizerApply = null;
        organizerAnalysis = run;
        organizerStep = OrganizerStep.Analyzing;
        organizerWelcome = false;
        OrganizerAdvanced = false;
        organizerMessage = null;
        OrganizerChanged();
        OrganizerSuggestions suggestions;
        try
        {
            suggestions = await session.AnalyzeProjectsAsync(new(scope, projectState.Revision), run.Token);
        }
        catch (Exception error) when (error is RpcException or OperationCanceledException or IOException or InvalidOperationException)
        {
            if (!Current()) return false;
            organizerAnalysis = null;
            switch (error)
            {
                case RpcException { StatusCode: StatusCode.Unimplemented }:
                    organizerUnsupported = true;
                    Fail(OrganizerUnsupported, retry: false);
                    break;
                case RpcException { StatusCode: StatusCode.Aborted }:
                    await RefreshProjectsAsync();
                    if (Live()) Fail(OrganizerChangedDuringAnalysis);
                    break;
                case RpcException { StatusCode: StatusCode.FailedPrecondition or StatusCode.Unavailable }:
                    Fail(OrganizerNoRoute);
                    break;
                case RpcException { StatusCode: StatusCode.DeadlineExceeded }:
                    Fail(OrganizerTimedOut);
                    break;
                default:
                    Fail(OrganizerFailed);
                    break;
            }
            return false;
        }
        finally { run.Dispose(); }
        if (!Current()) return false;
        organizerAnalysis = null;
        if (suggestions.Revision != projectState.Revision) await RefreshProjectsAsync();
        if (!Live()) return false;
        var review = OrganizerReview.From(suggestions, scope, projectState, history);
        if (review == null || suggestions.Revision > projectState.Revision)
        {
            Fail(OrganizerMalformed); // includes a revision this client has never seen
            return false;
        }
        var refreshed = review.Revision != projectState.Revision;
        if (refreshed) review.Rebase(projectState, history);
        organizerReview = review;
        organizerFailedLast = false;
        organizerStep = OrganizerStep.Review;
        organizerMessage = !refreshed ? null : review.NeedsAnalysis ? OrganizerReanalyze : OrganizerRefreshed;
        OrganizerChanged();
        return true;

        // This run is still the one shown (not cancelled, replaced or closed).
        bool Current() => ReferenceEquals(organizerAnalysis, run) && organizerStep == OrganizerStep.Analyzing && Live();
        bool Live()
        {
            if (OrganizerScopeLive()) return organizerStep == OrganizerStep.Analyzing;
            return false;
        }
        void Fail(string message, bool retry = true)
        {
            organizerStep = OrganizerStep.Scope;
            organizerMessage = message;
            organizerFailedLast = retry;
            OrganizerChanged();
        }
    }

    // The organizer belongs to one agent connection; a new connection or losing project support closes it.
    private bool OrganizerScopeLive()
    {
        if (organizerStep == OrganizerStep.Closed) return false;
        if (organizerLifetime == lifetime && !lifetime.IsCancellationRequested && CanOrganizeProjects) return true;
        ResetOrganizer(OrganizerLost);
        return false;
    }

    /// <summary>
    /// Applies the confirmed review as one batch (one Undo step). A stale revision is refused with no
    /// partial write and the review is refreshed; a lost answer can be retried with the same action.
    /// </summary>
    public async Task<ProjectOutcome> ApplyProjectOrganizerAsync()
    {
        if (organizerStep != OrganizerStep.Confirm || organizerReview is not { } review || !OrganizerScopeLive())
            return ProjectOutcome.Unavailable;
        if (review.Summarize() is not { CanApply: true })
        {
            organizerStep = OrganizerStep.Review;
            OrganizerChanged();
            return ProjectOutcome.Unavailable;
        }
        if (review.Binding != null) return await ApplyBoundReviewAsync(review);
        var change = review.ToChange();
        var retrying = pendingMutation is { } pending && change.SameAs(pending);
        // ChangeProjectsAsync targets the latest snapshot; the review must have been checked against it.
        if (!retrying && review.Revision != projectState.Revision)
        {
            review.Rebase(projectState, history);
            organizerStep = OrganizerStep.Review;
            organizerMessage = OrganizerRefreshed;
            OrganizerChanged();
            return ProjectOutcome.Stale;
        }
        organizerStep = OrganizerStep.Applying;
        organizerMessage = null;
        OrganizerChanged();
        var outcome = await ChangeProjectsAsync(change);
        if (organizerStep != OrganizerStep.Applying || !ReferenceEquals(organizerReview, review)) return outcome;
        switch (outcome)
        {
            case ProjectOutcome.Applied:
            case ProjectOutcome.NoOp:
                // The Undo control names the batch; read it if the answer carried no usable snapshot.
                if (outcome == ProjectOutcome.Applied && ProjectUndoLabel == null) await RefreshProjectsAsync();
                var moved = review.Summarize().ChatsToMove;
                ResetOrganizer(outcome == ProjectOutcome.NoOp ? "No project change was needed." :
                    ProjectUndoLabel != null ? $"Filed {Chats(moved)}. Press Cmd/Ctrl+Z to reverse it." : $"Filed {Chats(moved)}.");
                break;
            case ProjectOutcome.Stale:
                review.Rebase(projectState, history);
                organizerStep = OrganizerStep.Review;
                organizerMessage = OrganizerRefreshed;
                OrganizerChanged();
                break;
            case ProjectOutcome.Unsupported:
                ResetOrganizer(Status);
                break;
            case ProjectOutcome.Superseded when organizerLifetime != lifetime || lifetime.IsCancellationRequested:
                ResetOrganizer(OrganizerLost);
                break;
            default:
                organizerStep = OrganizerStep.Confirm;
                organizerMessage = Status;
                OrganizerChanged();
                break;
        }
        return outcome;

        static string Chats(int n) => n == 1 ? "1 chat" : $"{n} chats";
    }

    // Keeps an open review honest: newer snapshots re-check it, and a new connection closes it.
    private void WatchOrganizer(object? sender, PropertyChangedEventArgs e)
    {
        if (organizerStep is OrganizerStep.Closed or OrganizerStep.Applying) return;
        if (e.PropertyName is not (nameof(Projects) or nameof(CanOrganizeProjects) or nameof(Chats))) return;
        if (!OrganizerScopeLive()) return;
        if (e.PropertyName == nameof(Projects) && organizerStep is OrganizerStep.Review or OrganizerStep.Confirm && RebaseOrganizerIfStale())
        {
            organizerStep = OrganizerStep.Review;
            OrganizerChanged();
        }
        else if (organizerStep == OrganizerStep.Scope) Changed(nameof(OrganizerCandidateCount));
    }

    private bool RebaseOrganizerIfStale()
    {
        if (organizerReview is not { } review || review.Revision == projectState.Revision || pendingMutation != null || pendingOrganizerApply != null) return false;
        review.Rebase(projectState, history);
        organizerMessage = review.NeedsAnalysis ? OrganizerReanalyze : OrganizerRefreshed;
        return true;
    }
}
