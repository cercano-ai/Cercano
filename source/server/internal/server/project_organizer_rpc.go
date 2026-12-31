package server

import (
	"context"
	"crypto/rand"
	"encoding/hex"
	"errors"
	"sync"
	"time"

	"cercano/source/server/internal/conversation"
	persistsvc "cercano/source/server/internal/hostsvc/persistence"
	"cercano/source/server/internal/projectorganizer"
	"cercano/source/server/pkg/proto"

	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/status"
)

const (
	// organizerReviewTTL bounds how long a review can be applied.
	organizerReviewTTL = 30 * time.Minute
	// organizerMaxReviews bounds retained reviews across all callers; the
	// oldest is evicted first.
	organizerMaxReviews = 8
	// organizerMaxReviewsPerCaller bounds reviews kept for one caller.
	organizerMaxReviewsPerCaller = 2
)

// organizerReview is the server-side state behind one review. It keeps only
// opaque-reference mappings and scope, never titles or recaps, and is bound
// to the caller and the store it was built from.
type organizerReview struct {
	id              string
	caller          string
	store           conversation.OrganizerStore
	refs            *conversation.OrganizerReferences
	revision        int64
	created         time.Time
	seq             uint64 // insertion order; breaks ties in eviction
	expires         time.Time
	suggestNew      bool
	matchExisting   bool
	includeArchived bool
	candidates      map[string]bool // reviewed chat refs
	projects        map[string]bool // reviewed project refs
}

// organizerReviewRegistry is a bounded, expiring in-memory review store.
type organizerReviewRegistry struct {
	mu      sync.Mutex
	reviews map[string]*organizerReview
	seq     uint64
	now     func() time.Time // test hook; nil means time.Now
}

func (r *organizerReviewRegistry) clock() time.Time {
	if r.now != nil {
		return r.now()
	}
	return time.Now()
}

func (r *organizerReviewRegistry) pruneLocked(now time.Time) {
	for id, rv := range r.reviews {
		if !now.Before(rv.expires) {
			delete(r.reviews, id)
		}
	}
}

func (r *organizerReviewRegistry) evictOldestLocked(match func(*organizerReview) bool) {
	var oldest *organizerReview
	for _, rv := range r.reviews {
		if match(rv) && (oldest == nil || rv.seq < oldest.seq) {
			oldest = rv
		}
	}
	if oldest != nil {
		delete(r.reviews, oldest.id)
	}
}

func (r *organizerReviewRegistry) put(rv *organizerReview) {
	r.mu.Lock()
	defer r.mu.Unlock()
	now := r.clock()
	r.pruneLocked(now)
	if r.reviews == nil {
		r.reviews = map[string]*organizerReview{}
	}
	mine := 0
	for _, x := range r.reviews {
		if x.caller == rv.caller {
			mine++
		}
	}
	for ; mine >= organizerMaxReviewsPerCaller; mine-- {
		r.evictOldestLocked(func(x *organizerReview) bool { return x.caller == rv.caller })
	}
	for len(r.reviews) >= organizerMaxReviews {
		r.evictOldestLocked(func(*organizerReview) bool { return true })
	}
	r.seq++
	rv.seq = r.seq
	rv.created = now
	rv.expires = now.Add(organizerReviewTTL)
	r.reviews[rv.id] = rv
}

// get returns the live review only for the same caller and store. Unknown,
// expired, foreign-caller and foreign-store reviews are indistinguishable.
func (r *organizerReviewRegistry) get(id, caller string, store conversation.OrganizerStore) *organizerReview {
	r.mu.Lock()
	defer r.mu.Unlock()
	r.pruneLocked(r.clock())
	rv := r.reviews[id]
	if rv == nil || rv.caller != caller || rv.store != store {
		return nil
	}
	return rv
}

func (r *organizerReviewRegistry) len() int {
	r.mu.Lock()
	defer r.mu.Unlock()
	return len(r.reviews)
}

func newOrganizerReviewID() (string, error) {
	var b [16]byte
	if _, err := rand.Read(b[:]); err != nil {
		return "", err
	}
	return "or_" + hex.EncodeToString(b[:]), nil
}

// organizerStore returns the agent's own store as an organizer store, after
// the same checks as projectStore.
func (s *Server) organizerStore() (conversation.OrganizerStore, error) {
	ps, err := s.projectStore()
	if err != nil {
		return nil, err
	}
	org, ok := ps.(conversation.OrganizerStore)
	if !ok {
		return nil, status.Error(codes.FailedPrecondition, "the project organizer is not supported by this conversation store")
	}
	return org, nil
}

// organizerCaller identifies the caller a review is bound to, using the
// existing project transport rules: no coexistence host -> the single local
// caller; unintegrated coexistence host -> refused; ordinary generation ->
// the exact attached terminal binding's owner, validated as for project writes.
func (s *Server) organizerCaller(ctx context.Context) (string, error) {
	if s.coexistence == nil {
		return "local", nil
	}
	if !s.ordinaryGeneration {
		if err := s.refuseUnintegratedCoexistenceWork(); err != nil {
			return "", err
		}
		return "", status.Error(codes.FailedPrecondition, "the project organizer is not available on this host")
	}
	md, _ := metadata.FromIncomingContext(ctx)
	ids := md.Get("cercano-conversation-id")
	if len(ids) != 1 || ids[0] == "" {
		return "", status.Error(codes.FailedPrecondition, "the project organizer requires an exact attached terminal binding")
	}
	owner, terminal, err := ParseTerminalBinding(ctx, ids[0])
	if err != nil {
		return "", err
	}
	l := s.coexistence
	l.mu.Lock()
	err = l.admission.ValidateTerminal(owner, terminal)
	l.mu.Unlock()
	if err != nil {
		return "", terminalStatus(err)
	}
	return owner.Host + "\x00" + owner.Epoch + "\x00" + owner.Conversation, nil
}

// GetOrganizerCounts implements proto.AgentServer. It never calls a model.
func (s *Server) GetOrganizerCounts(ctx context.Context, _ *proto.GetOrganizerCountsRequest) (*proto.OrganizerCounts, error) {
	st, err := s.organizerStore()
	if err != nil {
		return nil, err
	}
	c, err := st.OrganizerCounts(ctx)
	if err != nil {
		return nil, projectStatus(err, conversation.OutcomeNotEntered)
	}
	return &proto.OrganizerCounts{
		Revision: c.Revision, UnfiledChats: int32(c.Unfiled), ArchivedUnfiledChats: int32(c.ArchivedUnfiled),
		Projects: int32(c.Projects), Truncated: c.Truncated,
	}, nil
}

// AnalyzeProjectOrganization implements proto.AgentServer. It writes
// nothing; the model's output is only a proposal.
func (s *Server) AnalyzeProjectOrganization(ctx context.Context, req *proto.AnalyzeProjectOrganizationRequest) (*proto.OrganizerReview, error) {
	if !req.GetSuggestNewProjects() && !req.GetMatchExistingProjects() {
		return nil, status.Error(codes.InvalidArgument, "choose suggest_new_projects, match_existing_projects or both")
	}
	st, err := s.organizerStore()
	if err != nil {
		return nil, err
	}
	caller, err := s.organizerCaller(ctx)
	if err != nil {
		return nil, err
	}
	if s.workFenced.Load() {
		return nil, status.Error(codes.Unavailable, "agent is shutting down")
	}
	snap, refs, err := st.BuildOrganizerSnapshot(ctx, conversation.OrganizerSnapshotOptions{
		IncludeArchived: req.GetIncludeArchived(), IncludeRecaps: req.GetIncludeRecaps(),
	})
	if err != nil {
		return nil, organizerStatus(err)
	}
	out := &proto.OrganizerReview{
		Revision: snap.Revision, SuggestNewProjects: req.GetSuggestNewProjects(), MatchExistingProjects: req.GetMatchExistingProjects(),
		IncludeArchived: req.GetIncludeArchived(), IncludeRecaps: req.GetIncludeRecaps(), Truncated: snap.Truncated,
	}
	if len(snap.Candidates) == 0 {
		return out, nil // nothing to organize: no model call, no review
	}
	res, err := projectorganizer.Analyze(ctx, snap, s.organizerTextProvider(ctx), projectorganizer.Options{
		IncludeArchived: req.GetIncludeArchived(), IncludeRecaps: req.GetIncludeRecaps(),
	})
	if err != nil {
		return nil, organizerStatus(err)
	}
	rv := &organizerReview{
		caller: caller, store: st, refs: refs, revision: snap.Revision,
		suggestNew: req.GetSuggestNewProjects(), matchExisting: req.GetMatchExistingProjects(), includeArchived: req.GetIncludeArchived(),
		candidates: map[string]bool{}, projects: map[string]bool{},
	}
	for _, c := range snap.Candidates {
		id, ok := refs.Conversation(c.Ref)
		if !ok {
			return nil, status.Error(codes.Internal, "organizer snapshot is inconsistent")
		}
		rv.candidates[c.Ref] = true
		out.Candidates = append(out.Candidates, &proto.OrganizerCandidate{Ref: c.Ref, ConversationId: id, Title: c.Title, Folder: c.Folder, Archived: c.Archived})
	}
	for _, p := range snap.Projects {
		id, ok := refs.Project(p.Ref)
		if !ok {
			return nil, status.Error(codes.Internal, "organizer snapshot is inconsistent")
		}
		rv.projects[p.Ref] = true
		out.Projects = append(out.Projects, &proto.OrganizerProject{Ref: p.Ref, ProjectId: id, Name: p.Name})
	}
	// Respect the chosen suggestion kinds: anything outside them is left for
	// the user to decide rather than dropped.
	review := append([]string(nil), res.Proposal.Review...)
	for _, g := range res.Proposal.Existing {
		if !rv.matchExisting {
			review = append(review, g.ChatRefs...)
			continue
		}
		out.ExistingGroups = append(out.ExistingGroups, &proto.OrganizerExistingGroup{ProjectRef: g.ProjectRef, ChatRefs: append([]string(nil), g.ChatRefs...)})
	}
	for _, g := range res.Proposal.New {
		if !rv.suggestNew {
			review = append(review, g.ChatRefs...)
			continue
		}
		out.NewGroups = append(out.NewGroups, &proto.OrganizerNewGroup{Label: g.Label, ChatRefs: append([]string(nil), g.ChatRefs...)})
	}
	out.NeedsReview = review
	out.Chunks, out.RejectedChunks, out.FailedChunks, out.FilteredLabels = int32(res.Chunks), int32(res.RejectedChunks), int32(res.FailedChunks), int32(res.FilteredLabels)
	if rv.id, err = newOrganizerReviewID(); err != nil {
		return nil, status.Error(codes.Internal, "could not create review")
	}
	s.organizerReviews.put(rv)
	out.ReviewId, out.ExpiresAtUnixMs = rv.id, rv.expires.UnixMilli()
	return out, nil
}

// ApplyOrganizerReview implements proto.AgentServer. The whole request is
// validated against the review, then applied by the store in one
// transaction (one Undo step) that rejects any changed chat.
func (s *Server) ApplyOrganizerReview(ctx context.Context, req *proto.ApplyOrganizerReviewRequest) (*proto.ProjectMutationResponse, error) {
	st, err := s.organizerStore()
	if err != nil {
		return nil, err
	}
	caller, err := s.organizerCaller(ctx)
	if err != nil {
		return nil, err
	}
	rv := s.organizerReviews.get(req.GetReviewId(), caller, st)
	if rv == nil {
		return nil, status.Error(codes.FailedPrecondition, "this review expired or is unknown; analyze again")
	}
	batch, err := organizerBatch(rv, req)
	if err != nil {
		return nil, err
	}
	ctx, work, err := s.beginProjectWrite(ctx, "")
	if err != nil {
		return nil, err
	}
	defer work.finish()
	if s.ordinaryGeneration {
		if ctx, err = s.withProjectFiling(ctx, work); err != nil {
			return nil, err
		}
	}
	r := conversation.ProjectRequest{Actor: projectActor, ActionID: req.GetActionId(), ExpectedRevision: rv.revision}
	res, sr := st.ApplyOrganizerBatch(ctx, r, batch, conversation.OrganizerApplyGuard{ReviewID: rv.id, IncludeArchived: rv.includeArchived})
	if sr.Err != nil {
		if work != nil {
			persistsvc.ReportWriteFailure(ctx, sr.Err)
		}
		if errors.Is(sr.Err, conversation.ErrOrganizerCandidateChanged) {
			return nil, status.Error(codes.Aborted, sr.Err.Error()+"; analyze again")
		}
		if errors.Is(sr.Err, conversation.ErrProjectRevisionConflict) {
			return nil, status.Error(codes.Aborted, "projects changed since this review; analyze again")
		}
		return nil, projectStatus(sr.Err, sr.Evidence())
	}
	if err := work.check(); err != nil {
		return nil, err
	}
	ps, _ := st.(conversation.ProjectStore)
	resp := &proto.ProjectMutationResponse{Result: projectResultProto(res)}
	if ps != nil {
		resp.Snapshot = s.projectSnapshotAfter(ctx, ps)
	}
	return resp, nil
}

// organizerBatch resolves the request's review references to real IDs. Any
// unknown, repeated or out-of-scope entry rejects the whole request.
func organizerBatch(rv *organizerReview, req *proto.ApplyOrganizerReviewRequest) (conversation.ProjectBatch, error) {
	bad := func(msg string) error { return status.Error(codes.InvalidArgument, msg) }
	if len(req.GetAssignments()) == 0 {
		return conversation.ProjectBatch{}, bad("nothing to apply")
	}
	if len(req.GetNewProjects()) > 0 && !rv.suggestNew {
		return conversation.ProjectBatch{}, bad("this review did not include new projects")
	}
	var batch conversation.ProjectBatch
	keys := map[string]bool{}
	for _, np := range req.GetNewProjects() {
		if np.GetKey() == "" || keys[np.GetKey()] {
			return conversation.ProjectBatch{}, bad("new project keys must be distinct and non-empty")
		}
		keys[np.GetKey()] = false
		batch.NewProjects = append(batch.NewProjects, conversation.NewProject{Key: np.GetKey(), Name: np.GetName(), DefaultDir: np.GetDefaultDir()})
	}
	seen := map[string]bool{}
	for _, a := range req.GetAssignments() {
		ref := a.GetChatRef()
		if !rv.candidates[ref] || seen[ref] {
			return conversation.ProjectBatch{}, bad("assignments must name distinct chats from this review")
		}
		seen[ref] = true
		conv, ok := rv.refs.Conversation(ref)
		if !ok {
			return conversation.ProjectBatch{}, bad("unknown chat in review")
		}
		mv := conversation.ProjectMove{ConversationID: conv}
		switch {
		case a.GetProjectRef() != "" && a.GetNewProjectKey() == "":
			if !rv.matchExisting {
				return conversation.ProjectBatch{}, bad("this review did not include existing projects")
			}
			pid, ok := rv.refs.Project(a.GetProjectRef())
			if !ok || !rv.projects[a.GetProjectRef()] {
				return conversation.ProjectBatch{}, bad("unknown project in review")
			}
			mv.ProjectID = pid
		case a.GetNewProjectKey() != "" && a.GetProjectRef() == "":
			if _, ok := keys[a.GetNewProjectKey()]; !ok {
				return conversation.ProjectBatch{}, bad("unknown new project key")
			}
			keys[a.GetNewProjectKey()] = true
			mv.NewProjectKey = a.GetNewProjectKey()
		default:
			return conversation.ProjectBatch{}, bad("each assignment names exactly one destination")
		}
		batch.Moves = append(batch.Moves, mv)
	}
	for _, used := range keys {
		if !used {
			return conversation.ProjectBatch{}, bad("every new project needs at least one chat")
		}
	}
	return batch, nil
}

// organizerStatus maps snapshot and analysis errors to stable codes without
// exposing provider detail.
func organizerStatus(err error) error {
	if _, ok := status.FromError(err); ok && status.Code(err) != codes.Unknown {
		return err
	}
	switch {
	case errors.Is(err, conversation.ErrOrganizerSnapshotStale):
		return status.Error(codes.Aborted, "projects kept changing; try again")
	case errors.Is(err, projectorganizer.ErrNoProvider), errors.Is(err, projectorganizer.ErrRouteUnavailable):
		return status.Error(codes.Unavailable, "the Project organizer route is unavailable; nothing was changed")
	case errors.Is(err, projectorganizer.ErrInputTooLarge):
		return status.Error(codes.FailedPrecondition, "too many chats or projects to analyze at once")
	case errors.Is(err, projectorganizer.ErrTimedOut), errors.Is(err, context.DeadlineExceeded):
		return status.Error(codes.DeadlineExceeded, "analysis timed out; nothing was changed")
	case errors.Is(err, projectorganizer.ErrCanceled), errors.Is(err, context.Canceled):
		return status.Error(codes.Canceled, "analysis canceled; nothing was changed")
	}
	return status.Error(codes.Internal, "analysis failed; nothing was changed")
}
