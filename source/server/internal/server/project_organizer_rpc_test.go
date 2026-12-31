package server

// Server-side organizer RPC tests. Synthetic data only: an in-memory SQLite
// store, an isolated HOME and a scripted fake model reached through the
// Project organizer route. No network, no real home directory.

import (
	"context"
	"encoding/json"
	"fmt"
	"strings"
	"sync"
	"testing"
	"time"

	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
	"cercano/source/server/pkg/config"
	"cercano/source/server/pkg/proto"

	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

const orgRPCSecret = "SYNTHETIC-TRANSCRIPT-MARKER"

// scriptedOrganizer answers each organizer call by mapping every chat in
// the request data with reply(chatRef, title).
type scriptedOrganizer struct {
	mu    sync.Mutex
	calls []llm.ChatRequest
	reply func(projects []string, ref, title string) string // returns an assignment JSON fragment
	err   error
}

func (p *scriptedOrganizer) Name() string                         { return "secondary" }
func (p *scriptedOrganizer) Capabilities() inference.Capabilities { return inference.Capabilities{} }
func (p *scriptedOrganizer) StreamChat(context.Context, inference.Call) (inference.Stream, error) {
	return nil, fmt.Errorf("not used")
}
func (p *scriptedOrganizer) Chat(_ context.Context, req inference.Call) (inference.Result, error) {
	p.mu.Lock()
	p.calls = append(p.calls, req)
	p.mu.Unlock()
	if p.err != nil {
		return inference.Result{}, p.err
	}
	var data struct {
		Projects []struct{ Ref string } `json:"projects"`
		Chats    []struct{ Ref, Title string }
	}
	if err := json.Unmarshal([]byte(req.Messages[0].Blocks[0].Text), &data); err != nil {
		return inference.Result{}, err
	}
	var projects, parts []string
	for _, pr := range data.Projects {
		projects = append(projects, pr.Ref)
	}
	for _, c := range data.Chats {
		parts = append(parts, p.reply(projects, c.Ref, c.Title))
	}
	return inference.Result{Blocks: []llm.Block{{Type: llm.BlockText, Text: `{"assignments":[` + strings.Join(parts, ",") + `]}`}}}, nil
}

func (p *scriptedOrganizer) sent() []llm.ChatRequest {
	p.mu.Lock()
	defer p.mu.Unlock()
	return append([]llm.ChatRequest(nil), p.calls...)
}

type orgRPCRig struct {
	s       *Server
	store   conversation.Store
	ps      conversation.ProjectStore
	model   *scriptedOrganizer
	home    string
	project string // existing project "Alpha"
	ctx     context.Context
}

// defaultOrgReply: titles containing "alpha" match the existing project,
// "beta" become a new project, everything else goes to review.
func defaultOrgReply(projects []string, ref, title string) string {
	switch {
	case strings.Contains(title, "alpha") && len(projects) > 0:
		return fmt.Sprintf(`{"chat":%q,"project":%q}`, ref, projects[0])
	case strings.Contains(title, "beta"):
		return fmt.Sprintf(`{"chat":%q,"new_project":"Beta work"}`, ref)
	}
	return fmt.Sprintf(`{"chat":%q,"review":true}`, ref)
}

func newOrgRPCRig(t *testing.T) *orgRPCRig {
	t.Helper()
	home := isolateOrganizerHome(t)
	t.Setenv("CERCANO_CONVERSATIONS_DB", "")
	srv, store := newServerWithStore(t)
	r := &orgRPCRig{s: srv, store: store, home: home, ctx: context.Background()}
	r.ps = store.(conversation.ProjectStore)
	r.model = &scriptedOrganizer{reply: defaultOrgReply}
	cfg := config.Defaults()
	cfg.TaskAssignments = map[config.Task]config.TaskAssignment{config.TaskProjectOrganizer: {Destination: config.DestinationSecondary, Quality: config.CostEconomy}}
	srv.cfgSvc.Set(cfg)
	srv.providerSvc = organizerGraph{ComposableResolver: srv.providerSvc, tiers: func() inference.Tiers {
		c := cfg
		return inference.Tiers{
			DeveloperConfig: &c, TaskFor: c.TaskAssignment, ResolveDestination: c.ResolveDestination,
			Destinations: map[config.Destination]inference.Candidate{
				config.DestinationSecondary: {Provider: r.model, Profile: "s", IsCloud: true},
			},
			ModelFor: func(inference.Selection, config.Tier) string { return "synthetic" },
		}
	}}
	snap, _ := r.ps.ProjectSnapshot(r.ctx, projectActor)
	res, sr := r.ps.CreateProject(r.ctx, conversation.ProjectRequest{Actor: projectActor, ActionID: "seed-alpha", ExpectedRevision: snap.Revision}, "Alpha", "")
	if sr.Err != nil {
		t.Fatal(sr.Err)
	}
	r.project = res.ProjectID
	return r
}

// orgID turns a short test name into the stored conversation ID; the
// distinctive prefix lets tests prove real IDs never reach the model.
func orgID(name string) string { return "cid-" + name }

func (r *orgRPCRig) chat(t *testing.T, name, title string, archived bool) {
	t.Helper()
	id := orgID(name)
	if err := r.store.EnsureConversation(r.ctx, id, "/synthetic/root/repo", "m"); err != nil {
		t.Fatal(err)
	}
	if err := r.store.Append(r.ctx, conversation.Turn{ConversationID: id, Role: "user", Content: orgRPCSecret}); err != nil {
		t.Fatal(err)
	}
	if err := r.store.Rename(r.ctx, id, title); err != nil {
		t.Fatal(err)
	}
	if archived {
		if err := r.store.SetConversationArchived(r.ctx, id, true); err != nil {
			t.Fatal(err)
		}
	}
}

func (r *orgRPCRig) analyze(t *testing.T, req *proto.AnalyzeProjectOrganizationRequest) *proto.OrganizerReview {
	t.Helper()
	rv, err := r.s.AnalyzeProjectOrganization(r.ctx, req)
	if err != nil {
		t.Fatalf("analyze: %v", err)
	}
	return rv
}

func refFor(t *testing.T, rv *proto.OrganizerReview, name string) string {
	t.Helper()
	convID := orgID(name)
	for _, c := range rv.Candidates {
		if c.ConversationId == convID {
			return c.Ref
		}
	}
	t.Fatalf("no candidate for %s", convID)
	return ""
}

// memberships is keyed by short test name.
func (r *orgRPCRig) memberships(t *testing.T) map[string]string {
	t.Helper()
	snap, err := r.ps.ProjectSnapshot(r.ctx, projectActor)
	if err != nil {
		t.Fatal(err)
	}
	out := map[string]string{}
	for c, p := range snap.Memberships {
		out[strings.TrimPrefix(c, "cid-")] = p
	}
	return out
}

func both() *proto.AnalyzeProjectOrganizationRequest {
	return &proto.AnalyzeProjectOrganizationRequest{SuggestNewProjects: true, MatchExistingProjects: true}
}

func TestOrganizerCountsNoModelCall(t *testing.T) {
	r := newOrgRPCRig(t)
	r.chat(t, "a1", "alpha one", false)
	r.chat(t, "b1", "beta one", false)
	r.chat(t, "z1", "old alpha", true)
	r.chat(t, "f1", "filed", false)
	snap, _ := r.ps.ProjectSnapshot(r.ctx, projectActor)
	if _, sr := r.ps.MoveConversation(r.ctx, conversation.ProjectRequest{Actor: projectActor, ActionID: "file", ExpectedRevision: snap.Revision}, orgID("f1"), r.project); sr.Err != nil {
		t.Fatal(sr.Err)
	}
	if err := r.store.EnsureConversation(r.ctx, "empty", "/synthetic/e", "m"); err != nil { // no turns: ineligible
		t.Fatal(err)
	}
	c, err := r.s.GetOrganizerCounts(r.ctx, &proto.GetOrganizerCountsRequest{})
	if err != nil {
		t.Fatal(err)
	}
	if c.UnfiledChats != 2 || c.ArchivedUnfiledChats != 1 || c.Projects != 1 || c.Truncated || c.Revision == 0 {
		t.Fatalf("counts=%+v", c)
	}
	if len(r.model.sent()) != 0 {
		t.Fatal("counts called the model")
	}
}

func TestOrganizerAnalyzeReviewOnlyAndOptions(t *testing.T) {
	r := newOrgRPCRig(t)
	r.chat(t, "a1", "alpha one", false)
	r.chat(t, "b1", "beta one", false)
	r.chat(t, "b2", "beta two", false)
	r.chat(t, "x1", "misc", false)
	r.chat(t, "z1", "alpha archived", true)
	if err := r.store.UpdateRecap(r.ctx, orgID("a1"), "SYNTHETIC-RECAP"); err != nil {
		t.Fatal(err)
	}
	if _, err := r.s.AnalyzeProjectOrganization(r.ctx, &proto.AnalyzeProjectOrganizationRequest{}); status.Code(err) != codes.InvalidArgument {
		t.Fatalf("no suggestion kind: %v", err)
	}
	before := r.memberships(t)
	rev0, _ := r.ps.ProjectRevision(r.ctx)
	rv := r.analyze(t, both())
	if rv.ReviewId == "" || rv.ExpiresAtUnixMs <= time.Now().UnixMilli() || rv.Revision != rev0 {
		t.Fatalf("review=%+v", rv)
	}
	if len(rv.Candidates) != 4 || len(rv.Projects) != 1 || rv.Projects[0].ProjectId != r.project {
		t.Fatalf("candidates=%d projects=%+v (archived must be excluded by default)", len(rv.Candidates), rv.Projects)
	}
	if len(rv.ExistingGroups) != 1 || len(rv.ExistingGroups[0].ChatRefs) != 1 || len(rv.NewGroups) != 1 || len(rv.NewGroups[0].ChatRefs) != 2 || len(rv.NeedsReview) != 1 {
		t.Fatalf("proposal existing=%+v new=%+v review=%v", rv.ExistingGroups, rv.NewGroups, rv.NeedsReview)
	}
	for _, c := range r.model.sent() {
		data := c.System + c.Messages[0].Blocks[0].Text
		for _, leak := range []string{orgRPCSecret, "SYNTHETIC-RECAP", "/synthetic/root", "cid-", r.project} {
			if strings.Contains(data, leak) {
				t.Fatalf("model input leaked %q", leak)
			}
		}
		if len(c.Tools) != 0 {
			t.Fatal("tools offered")
		}
	}
	if rev, _ := r.ps.ProjectRevision(r.ctx); rev != rev0 || fmt.Sprint(r.memberships(t)) != fmt.Sprint(before) {
		t.Fatal("analysis wrote")
	}

	// Only new projects: existing matches go to review.
	rv = r.analyze(t, &proto.AnalyzeProjectOrganizationRequest{SuggestNewProjects: true})
	if len(rv.ExistingGroups) != 0 || len(rv.NewGroups) != 1 || len(rv.NeedsReview) != 2 {
		t.Fatalf("new-only existing=%+v new=%+v review=%v", rv.ExistingGroups, rv.NewGroups, rv.NeedsReview)
	}
	// Only matching: new suggestions go to review.
	rv = r.analyze(t, &proto.AnalyzeProjectOrganizationRequest{MatchExistingProjects: true})
	if len(rv.ExistingGroups) != 1 || len(rv.NewGroups) != 0 || len(rv.NeedsReview) != 3 {
		t.Fatalf("match-only existing=%+v new=%+v review=%v", rv.ExistingGroups, rv.NewGroups, rv.NeedsReview)
	}
	// Opt-ins: archived and recaps are included only on request.
	n := len(r.model.sent())
	rv = r.analyze(t, &proto.AnalyzeProjectOrganizationRequest{MatchExistingProjects: true, IncludeArchived: true, IncludeRecaps: true})
	if len(rv.Candidates) != 5 || !rv.IncludeArchived || !rv.IncludeRecaps {
		t.Fatalf("opt-in candidates=%d", len(rv.Candidates))
	}
	recapSent := false
	for _, c := range r.model.sent()[n:] {
		recapSent = recapSent || strings.Contains(c.Messages[0].Blocks[0].Text, "SYNTHETIC-RECAP")
	}
	if !recapSent {
		t.Fatal("recap not sent despite opt-in")
	}
	assertOrganizerHomeUnchanged(t, r.home, homeTree(t, r.home))
}

func TestOrganizerAnalyzeRouteUnavailableWritesNothing(t *testing.T) {
	r := newOrgRPCRig(t)
	r.chat(t, "a1", "alpha one", false)
	r.s.cfgSvc.Set(config.Config{})
	r.s.providerSvc = organizerGraph{ComposableResolver: r.s.providerSvc, tiers: func() inference.Tiers { return inference.Tiers{} }}
	_, err := r.s.AnalyzeProjectOrganization(r.ctx, both())
	if status.Code(err) != codes.Unavailable || strings.Contains(err.Error(), "synthetic") {
		t.Fatalf("err=%v", err)
	}
	if r.s.organizerReviews.len() != 0 {
		t.Fatal("review stored after failure")
	}
}

func TestOrganizerApplyAtomicOneUndoAndRetry(t *testing.T) {
	r := newOrgRPCRig(t)
	r.chat(t, "a1", "alpha one", false)
	r.chat(t, "b1", "beta one", false)
	r.chat(t, "b2", "beta two", false)
	r.chat(t, "x1", "misc", false)
	rv := r.analyze(t, both())
	req := &proto.ApplyOrganizerReviewRequest{
		ReviewId: rv.ReviewId, ActionId: "apply-1",
		NewProjects: []*proto.ProjectNewProject{{Key: "k", Name: "Beta (edited)"}},
		Assignments: []*proto.OrganizerAssignment{
			{ChatRef: refFor(t, rv, "a1"), ProjectRef: rv.Projects[0].Ref},
			{ChatRef: refFor(t, rv, "b1"), NewProjectKey: "k"},
			{ChatRef: refFor(t, rv, "b2"), NewProjectKey: "k"},
		},
	}
	resp, err := r.s.ApplyOrganizerReview(r.ctx, req)
	if err != nil {
		t.Fatal(err)
	}
	newID := resp.Result.CreatedProjects["k"]
	m := r.memberships(t)
	if m["a1"] != r.project || m["b1"] != newID || m["b2"] != newID || m["x1"] != "" || newID == "" {
		t.Fatalf("memberships=%v", m)
	}
	if resp.Snapshot.NextUndo == nil || resp.Snapshot.NextUndo.ActionId != "apply-1" {
		t.Fatalf("undo=%+v", resp.Snapshot.NextUndo)
	}
	// Lost response: the identical retry replays, even though the revision moved.
	again, err := r.s.ApplyOrganizerReview(r.ctx, req)
	if err != nil || !again.Result.Replayed || again.Result.CreatedProjects["k"] != newID {
		t.Fatalf("retry=%+v err=%v", again, err)
	}
	if snap, _ := r.ps.ProjectSnapshot(r.ctx, projectActor); len(snap.Projects) != 2 {
		t.Fatalf("retry duplicated projects: %+v", snap.Projects)
	}
	// Same action id with a different request is refused.
	req2 := &proto.ApplyOrganizerReviewRequest{ReviewId: req.ReviewId, ActionId: req.ActionId, Assignments: req.Assignments[:1]}
	if _, err := r.s.ApplyOrganizerReview(r.ctx, req2); status.Code(err) != codes.AlreadyExists {
		t.Fatalf("reused action id: %v", err)
	}
	// One Undo reverses the whole batch.
	if _, err := r.s.UndoProjectAction(r.ctx, &proto.UndoProjectActionRequest{ActionId: "undo-1", TargetActionId: "apply-1"}); err != nil {
		t.Fatal(err)
	}
	m = r.memberships(t)
	if m["a1"] != "" || m["b1"] != "" || m["b2"] != "" {
		t.Fatalf("after undo=%v", m)
	}
	if snap, _ := r.ps.ProjectSnapshot(r.ctx, projectActor); len(snap.Projects) != 1 {
		t.Fatalf("undo left new project: %+v", snap.Projects)
	}
}

func TestOrganizerApplyRejectsWithoutWriting(t *testing.T) {
	r := newOrgRPCRig(t)
	r.chat(t, "a1", "alpha one", false)
	r.chat(t, "b1", "beta one", false)
	r.chat(t, "z1", "alpha archived", true)
	rv := r.analyze(t, both())
	a1, b1 := refFor(t, rv, "a1"), refFor(t, rv, "b1")
	pref := rv.Projects[0].Ref
	rev0, _ := r.ps.ProjectRevision(r.ctx)
	snap0, _ := r.ps.ProjectSnapshot(r.ctx, projectActor)
	assertUnchanged := func(name string) {
		t.Helper()
		snap, _ := r.ps.ProjectSnapshot(r.ctx, projectActor)
		if fmt.Sprint(snap.Memberships) != fmt.Sprint(snap0.Memberships) || len(snap.Projects) != len(snap0.Projects) || fmt.Sprint(snap.NextUndo) != fmt.Sprint(snap0.NextUndo) {
			t.Fatalf("%s wrote: %+v", name, snap)
		}
	}
	cases := []struct {
		name string
		req  *proto.ApplyOrganizerReviewRequest
		code codes.Code
	}{
		{"unknown review", &proto.ApplyOrganizerReviewRequest{ReviewId: "or_nope", ActionId: "u1", Assignments: []*proto.OrganizerAssignment{{ChatRef: a1, ProjectRef: pref}}}, codes.FailedPrecondition},
		{"unknown chat", &proto.ApplyOrganizerReviewRequest{ReviewId: rv.ReviewId, ActionId: "u2", Assignments: []*proto.OrganizerAssignment{{ChatRef: a1, ProjectRef: pref}, {ChatRef: "c999", ProjectRef: pref}}}, codes.InvalidArgument},
		{"duplicate chat", &proto.ApplyOrganizerReviewRequest{ReviewId: rv.ReviewId, ActionId: "u3", Assignments: []*proto.OrganizerAssignment{{ChatRef: a1, ProjectRef: pref}, {ChatRef: a1, ProjectRef: pref}}}, codes.InvalidArgument},
		{"unknown project", &proto.ApplyOrganizerReviewRequest{ReviewId: rv.ReviewId, ActionId: "u4", Assignments: []*proto.OrganizerAssignment{{ChatRef: a1, ProjectRef: "p999"}}}, codes.InvalidArgument},
		{"two destinations", &proto.ApplyOrganizerReviewRequest{ReviewId: rv.ReviewId, ActionId: "u5", NewProjects: []*proto.ProjectNewProject{{Key: "k", Name: "N"}}, Assignments: []*proto.OrganizerAssignment{{ChatRef: a1, ProjectRef: pref, NewProjectKey: "k"}}}, codes.InvalidArgument},
		{"unused new project", &proto.ApplyOrganizerReviewRequest{ReviewId: rv.ReviewId, ActionId: "u6", NewProjects: []*proto.ProjectNewProject{{Key: "k", Name: "N"}}, Assignments: []*proto.OrganizerAssignment{{ChatRef: a1, ProjectRef: pref}}}, codes.InvalidArgument},
		{"bad name", &proto.ApplyOrganizerReviewRequest{ReviewId: rv.ReviewId, ActionId: "u7", NewProjects: []*proto.ProjectNewProject{{Key: "k", Name: "  "}}, Assignments: []*proto.OrganizerAssignment{{ChatRef: b1, NewProjectKey: "k"}}}, codes.InvalidArgument},
		{"empty", &proto.ApplyOrganizerReviewRequest{ReviewId: rv.ReviewId, ActionId: "u8"}, codes.InvalidArgument},
	}
	for _, c := range cases {
		if _, err := r.s.ApplyOrganizerReview(r.ctx, c.req); status.Code(err) != c.code {
			t.Fatalf("%s: got %v want %v", c.name, err, c.code)
		}
		assertUnchanged(c.name)
	}
	if rev, _ := r.ps.ProjectRevision(r.ctx); rev != rev0 {
		t.Fatal("rejections advanced the revision")
	}

	// Archived after analysis: the whole batch is rejected inside the transaction.
	if err := r.store.SetConversationArchived(r.ctx, orgID("b1"), true); err != nil {
		t.Fatal(err)
	}
	batch := &proto.ApplyOrganizerReviewRequest{ReviewId: rv.ReviewId, ActionId: "arch", Assignments: []*proto.OrganizerAssignment{{ChatRef: a1, ProjectRef: pref}, {ChatRef: b1, ProjectRef: pref}}}
	if _, err := r.s.ApplyOrganizerReview(r.ctx, batch); status.Code(err) != codes.Aborted {
		t.Fatalf("archived: %v", err)
	}
	assertUnchanged("archived")
	if err := r.store.SetConversationArchived(r.ctx, orgID("b1"), false); err != nil {
		t.Fatal(err)
	}

	// Stale: any project change since the review rejects it.
	if _, sr := r.ps.MoveConversation(r.ctx, conversation.ProjectRequest{Actor: projectActor, ActionID: "elsewhere", ExpectedRevision: rev0}, orgID("b1"), r.project); sr.Err != nil {
		t.Fatal(sr.Err)
	}
	snap0, _ = r.ps.ProjectSnapshot(r.ctx, projectActor)
	stale := &proto.ApplyOrganizerReviewRequest{ReviewId: rv.ReviewId, ActionId: "stale", Assignments: []*proto.OrganizerAssignment{{ChatRef: a1, ProjectRef: pref}}}
	if _, err := r.s.ApplyOrganizerReview(r.ctx, stale); status.Code(err) != codes.Aborted {
		t.Fatalf("stale: %v", err)
	}
	assertUnchanged("stale")
}

func TestOrganizerApplyRespectsReviewOptions(t *testing.T) {
	r := newOrgRPCRig(t)
	r.chat(t, "a1", "alpha one", false)
	r.chat(t, "z1", "alpha archived", true)
	matchOnly := r.analyze(t, &proto.AnalyzeProjectOrganizationRequest{MatchExistingProjects: true})
	_, err := r.s.ApplyOrganizerReview(r.ctx, &proto.ApplyOrganizerReviewRequest{ReviewId: matchOnly.ReviewId, ActionId: "n1",
		NewProjects: []*proto.ProjectNewProject{{Key: "k", Name: "N"}}, Assignments: []*proto.OrganizerAssignment{{ChatRef: refFor(t, matchOnly, "a1"), NewProjectKey: "k"}}})
	if status.Code(err) != codes.InvalidArgument {
		t.Fatalf("new project in match-only review: %v", err)
	}
	newOnly := r.analyze(t, &proto.AnalyzeProjectOrganizationRequest{SuggestNewProjects: true})
	_, err = r.s.ApplyOrganizerReview(r.ctx, &proto.ApplyOrganizerReviewRequest{ReviewId: newOnly.ReviewId, ActionId: "n2",
		Assignments: []*proto.OrganizerAssignment{{ChatRef: refFor(t, newOnly, "a1"), ProjectRef: "p1"}}})
	if status.Code(err) != codes.InvalidArgument {
		t.Fatalf("existing project in new-only review: %v", err)
	}
	// Archived opt-in permits filing the archived chat.
	withArch := r.analyze(t, &proto.AnalyzeProjectOrganizationRequest{MatchExistingProjects: true, IncludeArchived: true})
	if _, err := r.s.ApplyOrganizerReview(r.ctx, &proto.ApplyOrganizerReviewRequest{ReviewId: withArch.ReviewId, ActionId: "n3",
		Assignments: []*proto.OrganizerAssignment{{ChatRef: refFor(t, withArch, "z1"), ProjectRef: withArch.Projects[0].Ref}}}); err != nil {
		t.Fatal(err)
	}
	if r.memberships(t)["z1"] != r.project {
		t.Fatal("archived chat not filed with opt-in")
	}
}

func TestOrganizerReviewsBoundedExpiringAndScoped(t *testing.T) {
	r := newOrgRPCRig(t)
	r.chat(t, "a1", "alpha one", false)
	now := time.Now()
	r.s.organizerReviews.now = func() time.Time { return now }
	first := r.analyze(t, both())
	ref := refFor(t, first, "a1")
	apply := func(id, action string) error {
		_, err := r.s.ApplyOrganizerReview(r.ctx, &proto.ApplyOrganizerReviewRequest{ReviewId: id, ActionId: action,
			Assignments: []*proto.OrganizerAssignment{{ChatRef: ref, ProjectRef: first.Projects[0].Ref}}})
		return err
	}
	// Per-caller bound: older reviews are evicted.
	for i := 0; i < organizerMaxReviewsPerCaller; i++ {
		r.analyze(t, both())
	}
	if r.s.organizerReviews.len() > organizerMaxReviewsPerCaller {
		t.Fatalf("reviews=%d", r.s.organizerReviews.len())
	}
	if err := apply(first.ReviewId, "e1"); status.Code(err) != codes.FailedPrecondition {
		t.Fatalf("evicted review applied: %v", err)
	}
	// Expiry.
	live := r.analyze(t, both())
	now = now.Add(organizerReviewTTL + time.Second)
	if err := apply(live.ReviewId, "e2"); status.Code(err) != codes.FailedPrecondition {
		t.Fatalf("expired review applied: %v", err)
	}
	// Bound to caller and store: another caller or store cannot use it.
	now = time.Now()
	live = r.analyze(t, both())
	rv := r.s.organizerReviews.get(live.ReviewId, "local", r.store.(conversation.OrganizerStore))
	if rv == nil {
		t.Fatal("own review not found")
	}
	if r.s.organizerReviews.get(live.ReviewId, "other", rv.store) != nil {
		t.Fatal("foreign caller resolved review")
	}
	other, err := conversation.Open(":memory:")
	if err != nil {
		t.Fatal(err)
	}
	defer other.Close()
	if r.s.organizerReviews.get(live.ReviewId, "local", other.(conversation.OrganizerStore)) != nil {
		t.Fatal("foreign store resolved review")
	}
	// The retained review holds references and scope only, never titles.
	if strings.Contains(fmt.Sprintf("%+v", *rv), "alpha one") || strings.Contains(rv.refs.String(), "a1") {
		t.Fatal("review retained raw content")
	}
	// Global bound.
	for i := 0; i < organizerMaxReviews+3; i++ {
		r.s.organizerReviews.put(&organizerReview{id: fmt.Sprint("x", i), caller: fmt.Sprint("caller", i)})
	}
	if r.s.organizerReviews.len() > organizerMaxReviews {
		t.Fatalf("global bound exceeded: %d", r.s.organizerReviews.len())
	}
}

func TestOrganizerRPCsFailClosedOnCoexistenceHost(t *testing.T) {
	t.Setenv("HOME", t.TempDir())
	t.Setenv("CERCANO_CONVERSATIONS_DB", "")
	a, _, _ := lifecycleFixture(t)
	ctx := context.Background()
	if _, err := a.AnalyzeProjectOrganization(ctx, both()); status.Code(err) == codes.OK {
		t.Fatal("analysis succeeded on an unintegrated coexistence host")
	}
	if _, err := a.ApplyOrganizerReview(ctx, &proto.ApplyOrganizerReviewRequest{ReviewId: "x", ActionId: "y"}); status.Code(err) == codes.OK {
		t.Fatal("apply succeeded on an unintegrated coexistence host")
	}
}
