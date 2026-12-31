package server

// Phase 6 compatibility coverage for named projects (synthetic data only).
// Real Server handlers over loopback TCP gRPC against a temporary SQLite store
// and a temporary HOME. "Legacy" clients use only the pre-project RPCs
// (list/get/rename/archive/resume); "project" clients also file chats. The
// tests check that filing never changes chat metadata or transcripts, that
// simultaneous clients converge on one history, and that lost responses,
// reconnects and an agent restart neither lose nor duplicate actions.
//
// Already covered elsewhere and deliberately not repeated: store upgrade
// (conversation/projects_test.go), new client vs older agent and the desktop
// adapter (desktop.tests ProjectsIntegrationTests/ProjectSessionTests),
// ordinary-generation authorization (cmd/cercano projects_production_transport_test.go),
// 30+1+1 Undo and competing store writers (conversation/project_actions_test.go).

import (
	"context"
	"fmt"
	"net"
	"os"
	"path/filepath"
	"sort"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/conversation"
	pb "cercano/source/server/pkg/proto"

	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/credentials/insecure"
	"google.golang.org/grpc/status"
	gproto "google.golang.org/protobuf/proto"
)

const (
	compatChats     = 130 // more than any single history page the clients request
	compatLongTurns = 260 // one transcript spanning several viewport chunks
	compatLongID    = "synthetic-long"
)

type compatAgent struct {
	store conversation.Store
	srv   *Server
	grpc  *grpc.Server
	addr  string
	// dropOnce: action IDs whose first successful response is replaced by
	// Unavailable after the handler committed (a lost response on the wire).
	dropOnce sync.Map
}

func compatIsolate(t *testing.T) {
	t.Helper()
	home := t.TempDir()
	t.Setenv("HOME", home)
	t.Setenv("USERPROFILE", home)
	t.Setenv("CERCANO_DISABLE_CREDENTIALS", "1")
	t.Setenv("CERCANO_CONVERSATIONS_DB", "")
	if h, _ := os.UserHomeDir(); h != home {
		t.Fatalf("HOME not isolated: %q", h)
	}
}

func startCompatAgent(t *testing.T, db string) *compatAgent {
	t.Helper()
	st, err := conversation.Open(db)
	if err != nil {
		t.Fatal(err)
	}
	logs := t.TempDir()
	a := &compatAgent{store: st}
	a.srv = NewServerWithLogs(agent.NewAgent(nil, nil, agent.WithPersistentStore(st)), &fakeRouter{}, nil, nil, nil,
		filepath.Join(logs, "routing.log"), filepath.Join(logs, "failure.log"))
	a.grpc = grpc.NewServer(grpc.ChainUnaryInterceptor(func(ctx context.Context, req any, info *grpc.UnaryServerInfo, next grpc.UnaryHandler) (any, error) {
		resp, err := next(ctx, req)
		var id string
		switch r := req.(type) {
		case *pb.ProjectMutationRequest:
			id = r.GetActionId()
		case *pb.UndoProjectActionRequest:
			id = r.GetActionId()
		}
		if err == nil && id != "" {
			if _, drop := a.dropOnce.LoadAndDelete(id); drop {
				return nil, status.Error(codes.Unavailable, "synthetic lost response")
			}
		}
		return resp, err
	}))
	pb.RegisterAgentServer(a.grpc, a.srv)
	lis, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	a.addr = lis.Addr().String()
	go func() { _ = a.grpc.Serve(lis) }()
	t.Cleanup(a.stop)
	return a
}

// stop is a hard agent stop: transport, server and store are closed.
func (a *compatAgent) stop() {
	a.grpc.Stop()
	_ = a.srv.Shutdown()
	_ = a.store.Close()
}

func (a *compatAgent) dial(t *testing.T) (pb.AgentClient, func()) {
	t.Helper()
	conn, err := grpc.NewClient(a.addr, grpc.WithTransportCredentials(insecure.NewCredentials()))
	if err != nil {
		t.Fatal(err)
	}
	return pb.NewAgentClient(conn), func() { _ = conn.Close() }
}

// seedCompat writes synthetic chats with every legacy metadata field in use.
func seedCompat(t *testing.T, db string) {
	t.Helper()
	ctx := context.Background()
	st, err := conversation.Open(db)
	if err != nil {
		t.Fatal(err)
	}
	defer st.Close()
	base := time.Unix(1_700_000_000, 0)
	root := t.TempDir()
	for i := 0; i < compatChats; i++ {
		id := fmt.Sprintf("synthetic-%03d", i)
		dir := filepath.Join(root, fmt.Sprintf("dir-%d", i%7)) // shared directories
		if err := st.EnsureConversation(ctx, id, dir, "synthetic-model"); err != nil {
			t.Fatal(err)
		}
		for j := 0; j < 1+i%3; j++ {
			if err := st.Append(ctx, conversation.Turn{ID: fmt.Sprintf("%s-t%d", id, j), ConversationID: id, Role: []string{"user", "assistant"}[j%2],
				Content: "synthetic turn", CreatedAt: base.Add(time.Duration(i*10+j) * time.Second)}); err != nil {
				t.Fatal(err)
			}
		}
		if i%4 == 0 {
			if err := st.Rename(ctx, id, fmt.Sprintf("Synthetic title %d", i)); err != nil {
				t.Fatal(err)
			}
		}
		if i%5 == 0 {
			if err := st.UpdateRecap(ctx, id, "synthetic recap"); err != nil {
				t.Fatal(err)
			}
		}
		if i%6 == 0 {
			if err := st.(interface {
				SetDevWorkDir(context.Context, string, string) error
			}).SetDevWorkDir(ctx, id, filepath.Join(root, "worktree", id)); err != nil {
				t.Fatal(err)
			}
		}
		if i%9 == 0 {
			if err := st.SetConversationArchived(ctx, id, true); err != nil {
				t.Fatal(err)
			}
		}
	}
	if err := st.EnsureConversation(ctx, compatLongID, filepath.Join(root, "long"), "synthetic-model"); err != nil {
		t.Fatal(err)
	}
	for j := 0; j < compatLongTurns; j++ {
		if err := st.Append(ctx, conversation.Turn{ID: fmt.Sprintf("long-t%03d", j), ConversationID: compatLongID, Role: []string{"user", "assistant"}[j%2],
			Content: fmt.Sprintf("synthetic long turn %d", j), CreatedAt: base.Add(time.Duration(j) * time.Millisecond)}); err != nil {
			t.Fatal(err)
		}
	}
}

// legacyView is what a pre-project client sees: listing plus per-chat reads.
func legacyView(t *testing.T, c pb.AgentClient) map[string]*pb.Conversation {
	t.Helper()
	ctx, cancel := context.WithTimeout(context.Background(), 20*time.Second)
	defer cancel()
	list, err := c.ListConversations(ctx, &pb.ListConversationsRequest{})
	if err != nil {
		t.Fatal(err)
	}
	out := map[string]*pb.Conversation{}
	for _, conv := range list.GetConversations() {
		out[conv.GetId()] = conv
		got, err := c.GetConversation(ctx, &pb.GetConversationRequest{ConversationId: conv.GetId()})
		if err != nil {
			t.Fatal(err)
		}
		if got.GetProjectDir() != conv.GetProjectDir() || got.GetDevWorkDir() != conv.GetDevWorkDir() || got.GetTitle() != conv.GetTitle() {
			t.Fatalf("list/get disagree for %s: %v vs %v", conv.GetId(), conv, got)
		}
	}
	return out
}

func assertMetadataUnchanged(t *testing.T, before, after map[string]*pb.Conversation, renamed map[string]string) {
	t.Helper()
	if len(before) != len(after) {
		t.Fatalf("chat count changed: %d -> %d", len(before), len(after))
	}
	for id, b := range before {
		a, ok := after[id]
		if !ok {
			t.Fatalf("chat %s lost", id)
		}
		want := gproto.Clone(b).(*pb.Conversation)
		if title, ok := renamed[id]; ok {
			want.Title = title
		}
		if !gproto.Equal(want, a) {
			t.Errorf("metadata of %s changed:\n before %v\n after  %v", id, want, a)
		}
	}
}

// pagedTranscript reads the long chat the way the desktop does: tail first,
// then older chunks, reassembled by start index.
func pagedTranscript(t *testing.T, c pb.AgentClient) (ids []string, pages int) {
	t.Helper()
	ctx, cancel := context.WithTimeout(context.Background(), 20*time.Second)
	defer cancel()
	stream, err := c.StreamResumeConversationViewportFirst(ctx, &pb.ResumeConversationViewportFirstRequest{ConversationId: compatLongID, TailTurns: 25, OlderChunkTurns: 40})
	if err != nil {
		t.Fatal(err)
	}
	byIndex := map[int]string{}
	total := -1
	for {
		ev, err := stream.Recv()
		if err != nil {
			break
		}
		if ev.GetError() != "" {
			t.Fatalf("resume error: %s", ev.GetError())
		}
		if len(ev.GetTurns()) > 0 {
			pages++
			for i, turn := range ev.GetTurns() {
				byIndex[int(ev.GetStartIndex())+i] = turn.GetId() + "|" + turn.GetContent()
			}
		}
		if ev.GetTotalTurns() > 0 {
			total = int(ev.GetTotalTurns())
		}
	}
	if total != compatLongTurns || len(byIndex) != compatLongTurns {
		t.Fatalf("paged transcript: total %d, got %d turns", total, len(byIndex))
	}
	for i := 0; i < compatLongTurns; i++ {
		ids = append(ids, byIndex[i])
	}
	return ids, pages
}

func snapshotOf(t *testing.T, c pb.AgentClient) *pb.ProjectSnapshot {
	t.Helper()
	s, err := c.GetProjectSnapshot(context.Background(), &pb.GetProjectSnapshotRequest{})
	if err != nil {
		t.Fatal(err)
	}
	return s
}

func membershipOf(s *pb.ProjectSnapshot) map[string]string {
	m := map[string]string{}
	for _, x := range s.GetMemberships() {
		m[x.GetConversationId()] = x.GetProjectId()
	}
	return m
}

func sortedIDs(m map[string]*pb.Conversation) []string {
	ids := make([]string, 0, len(m))
	for id := range m {
		ids = append(ids, id)
	}
	sort.Strings(ids)
	return ids
}

// A legacy client and two project clients share one agent. Project clients
// file the whole multi-page history concurrently while the legacy client
// renames and reads; filing changes no legacy metadata or transcript, and
// the shared Undo history stays consistent.
func TestProjectCompatLegacyAndProjectClientsShareAgent(t *testing.T) {
	compatIsolate(t)
	db := filepath.Join(t.TempDir(), "conversations.db")
	seedCompat(t, db)
	ag := startCompatAgent(t, db)
	legacy, closeLegacy := ag.dial(t)
	defer closeLegacy()
	first, closeFirst := ag.dial(t)
	defer closeFirst()
	second, closeSecond := ag.dial(t)
	defer closeSecond()

	before := legacyView(t, legacy)
	if len(before) != compatChats+1 {
		t.Fatalf("seeded %d chats, listed %d", compatChats+1, len(before))
	}
	transcriptBefore, pages := pagedTranscript(t, legacy)
	if pages < 3 {
		t.Fatalf("long transcript arrived in %d pages; want several", pages)
	}

	// One batch files every chat (all pages of history) as one Undo step.
	ctx := context.Background()
	ids := sortedIDs(before)
	var moves []*pb.ProjectMove
	for i, id := range ids {
		moves = append(moves, &pb.ProjectMove{ConversationId: id, NewProjectKey: []string{"a", "b", "c"}[i%3]})
	}
	snap := snapshotOf(t, first)
	batch, err := first.MutateProjects(ctx, &pb.ProjectMutationRequest{ActionId: "compat-batch", ExpectedRevision: snap.GetRevision(), Change: &pb.ProjectMutationRequest_Batch{Batch: &pb.ProjectBatch{
		NewProjects: []*pb.ProjectNewProject{{Key: "a", Name: "Synthetic A"}, {Key: "b", Name: "Synthetic B"}, {Key: "c", Name: "Synthetic C"}},
		Moves:       moves}}})
	if err != nil {
		t.Fatalf("batch: %v", err)
	}
	if got := len(membershipOf(batch.GetSnapshot())); got != len(ids) {
		t.Fatalf("batch filed %d of %d chats", got, len(ids))
	}
	projects := []string{batch.GetResult().GetCreatedProjects()["a"], batch.GetResult().GetCreatedProjects()["b"], batch.GetResult().GetCreatedProjects()["c"]}

	// Simultaneous clients: both project clients move chats with refresh-on-stale,
	// while the legacy client renames other chats and re-reads history.
	renamed := map[string]string{}
	var renameMu sync.Mutex
	var applied atomic.Int64
	var wg sync.WaitGroup
	mover := func(c pb.AgentClient, name string, offset int) {
		defer wg.Done()
		for k := 0; k < 15; k++ {
			id := ids[(offset+k*2)%len(ids)]
			target := projects[(k+offset)%3]
			actionID := fmt.Sprintf("compat-%s-%d", name, k)
			for attempt := 0; ; attempt++ {
				s, err := c.GetProjectSnapshot(ctx, &pb.GetProjectSnapshotRequest{})
				if err != nil {
					t.Errorf("%s snapshot: %v", name, err)
					return
				}
				res, err := c.MutateProjects(ctx, &pb.ProjectMutationRequest{ActionId: actionID, ExpectedRevision: s.GetRevision(),
					Change: &pb.ProjectMutationRequest_Move{Move: &pb.ProjectMove{ConversationId: id, ProjectId: target}}})
				if status.Code(err) == codes.Aborted && attempt < 50 {
					continue // stale revision: refresh and retry with the same identity
				}
				if err != nil {
					t.Errorf("%s move %d: %v", name, k, err)
					return
				}
				if !res.GetResult().GetNoOp() {
					applied.Add(1)
				}
				break
			}
		}
	}
	wg.Add(3)
	go mover(first, "first", 0)
	go mover(second, "second", 1)
	go func() {
		defer wg.Done()
		for k := 0; k < 10; k++ {
			id := ids[(k*13+5)%len(ids)]
			title := fmt.Sprintf("Legacy rename %d", k)
			if _, err := legacy.RenameConversation(ctx, &pb.RenameConversationRequest{ConversationId: id, Title: title}); err != nil {
				t.Errorf("legacy rename: %v", err)
				return
			}
			renameMu.Lock()
			renamed[id] = title
			renameMu.Unlock()
			if _, err := legacy.ListConversations(ctx, &pb.ListConversationsRequest{}); err != nil {
				t.Errorf("legacy list: %v", err)
				return
			}
		}
	}()
	wg.Wait()
	if t.Failed() {
		return
	}

	// Both project clients converge; every chat is filed exactly once.
	a, b := snapshotOf(t, first), snapshotOf(t, second)
	if !gproto.Equal(a, b) {
		t.Fatalf("clients disagree:\n %v\n %v", a, b)
	}
	if got := len(membershipOf(a)); got != len(ids) {
		t.Fatalf("%d of %d chats filed after concurrent moves", got, len(ids))
	}
	total := int32(0)
	for _, p := range a.GetProjects() {
		total += p.GetMemberCount()
	}
	if int(total) != len(ids) {
		t.Fatalf("member counts sum to %d, want %d", total, len(ids))
	}
	if a.GetRevision() != batch.GetSnapshot().GetRevision()+applied.Load() {
		t.Errorf("revision %d, want %d + %d applied moves", a.GetRevision(), batch.GetSnapshot().GetRevision(), applied.Load())
	}

	// Legacy reads: only the legacy client's own renames differ.
	assertMetadataUnchanged(t, before, legacyView(t, legacy), renamed)
	transcriptAfter, _ := pagedTranscript(t, legacy)
	if fmt.Sprint(transcriptAfter) != fmt.Sprint(transcriptBefore) {
		t.Errorf("long transcript changed by filing")
	}

	// Simultaneous Undo of the same visible step: exactly one applies.
	target := a.GetNextUndo().GetActionId()
	var undone, refused atomic.Int32
	wg.Add(2)
	for i, c := range []pb.AgentClient{first, second} {
		go func(i int, c pb.AgentClient) {
			defer wg.Done()
			r, err := c.UndoProjectAction(ctx, &pb.UndoProjectActionRequest{ActionId: fmt.Sprintf("compat-undo-%d", i), TargetActionId: target})
			switch {
			case err == nil && r.GetResult() != nil:
				undone.Add(1)
			case err != nil && (status.Code(err) == codes.Aborted || status.Code(err) == codes.FailedPrecondition):
				refused.Add(1)
			default:
				t.Errorf("concurrent undo %d: %v %v", i, r, err)
			}
		}(i, c)
	}
	wg.Wait()
	if undone.Load() != 1 || refused.Load() != 1 {
		t.Errorf("concurrent undo: %d applied, %d refused", undone.Load(), refused.Load())
	}
	if next := snapshotOf(t, second).GetNextUndo().GetActionId(); next == target {
		t.Errorf("undone step %s still offered", target)
	}
	assertMetadataUnchanged(t, before, legacyView(t, legacy), renamed)
}

// Lost responses, client reconnects and an agent restart: retries with the
// same action identity replay, nothing is applied twice, the shared Undo
// history and chat metadata survive the restart unchanged.
func TestProjectCompatLostResponseReconnectAndRestart(t *testing.T) {
	compatIsolate(t)
	db := filepath.Join(t.TempDir(), "conversations.db")
	seedCompat(t, db)
	ctx := context.Background()

	ag := startCompatAgent(t, db)
	c, closeConn := ag.dial(t)
	before := legacyView(t, c)
	transcriptBefore, _ := pagedTranscript(t, c)
	ids := sortedIDs(before)

	// Lost response on create: committed, but the client sees Unavailable.
	rev := snapshotOf(t, c).GetRevision()
	create := &pb.ProjectMutationRequest{ActionId: "compat-create", ExpectedRevision: rev, Change: &pb.ProjectMutationRequest_Create{Create: &pb.ProjectCreate{Name: "Synthetic Restart"}}}
	ag.dropOnce.Store("compat-create", true)
	if _, err := c.MutateProjects(ctx, create); status.Code(err) != codes.Unavailable {
		t.Fatalf("lost create: %v", err)
	}
	// Reconnect (new connection) and retry with the same identity and revision.
	closeConn()
	c, closeConn = ag.dial(t)
	retry, err := c.MutateProjects(ctx, create)
	if err != nil || !retry.GetResult().GetReplayed() {
		t.Fatalf("create retry: %v %v", retry, err)
	}
	project := retry.GetResult().GetProjectId()
	if n := len(snapshotOf(t, c).GetProjects()); n != 1 {
		t.Fatalf("create applied %d times", n)
	}
	// Reusing the identity for a different change is refused.
	if _, err := c.MutateProjects(ctx, &pb.ProjectMutationRequest{ActionId: "compat-create", ExpectedRevision: retry.GetSnapshot().GetRevision(),
		Change: &pb.ProjectMutationRequest_Create{Create: &pb.ProjectCreate{Name: "Different"}}}); status.Code(err) != codes.AlreadyExists {
		t.Errorf("reused identity: %v", err)
	}

	// Lost response on a batch, then the agent restarts before the retry.
	var moves []*pb.ProjectMove
	for _, id := range ids[:40] {
		moves = append(moves, &pb.ProjectMove{ConversationId: id, ProjectId: project})
	}
	batchRev := retry.GetSnapshot().GetRevision()
	batch := &pb.ProjectMutationRequest{ActionId: "compat-restart-batch", ExpectedRevision: batchRev, Change: &pb.ProjectMutationRequest_Batch{Batch: &pb.ProjectBatch{Moves: moves}}}
	ag.dropOnce.Store("compat-restart-batch", true)
	if _, err := c.MutateProjects(ctx, batch); status.Code(err) != codes.Unavailable {
		t.Fatalf("lost batch: %v", err)
	}
	closeConn()
	ag.stop()

	ag = startCompatAgent(t, db) // restart on the same store
	c, closeConn = ag.dial(t)
	defer func() { closeConn() }()
	replayed, err := c.MutateProjects(ctx, batch)
	if err != nil || !replayed.GetResult().GetReplayed() {
		t.Fatalf("batch retry after restart: %v %v", replayed, err)
	}
	snap := snapshotOf(t, c)
	if got := len(membershipOf(snap)); got != 40 {
		t.Fatalf("after restart %d chats filed, want 40", got)
	}
	if snap.GetRevision() != replayed.GetResult().GetRevision() {
		t.Errorf("replay advanced revision: %d vs %d", snap.GetRevision(), replayed.GetResult().GetRevision())
	}
	if snap.GetNextUndo().GetActionId() != "compat-restart-batch" {
		t.Errorf("undo history after restart: %v", snap.GetNextUndo())
	}

	// Lost Undo response, reconnect, retry: replayed, undone once.
	undo := &pb.UndoProjectActionRequest{ActionId: "compat-undo", TargetActionId: "compat-restart-batch"}
	ag.dropOnce.Store("compat-undo", true)
	if _, err := c.UndoProjectAction(ctx, undo); status.Code(err) != codes.Unavailable {
		t.Fatalf("lost undo: %v", err)
	}
	closeConn()
	c, closeConn = ag.dial(t)
	u, err := c.UndoProjectAction(ctx, undo)
	if err != nil || u.GetResult() == nil || !u.GetResult().GetReplayed() {
		t.Fatalf("undo retry: %v %v", u, err)
	}
	snap = snapshotOf(t, c)
	if got := len(membershipOf(snap)); got != 0 {
		t.Errorf("undo left %d memberships", got)
	}
	if snap.GetNextUndo().GetActionId() != "compat-create" {
		t.Errorf("next undo after undoing batch: %v", snap.GetNextUndo())
	}
	if len(snap.GetProjects()) != 1 || snap.GetProjects()[0].GetId() != project {
		t.Errorf("project lost across restart: %v", snap.GetProjects())
	}

	// A stale client (revision from before restart) saves nothing.
	if _, err := c.MutateProjects(ctx, &pb.ProjectMutationRequest{ActionId: "compat-stale", ExpectedRevision: batchRev,
		Change: &pb.ProjectMutationRequest_Move{Move: &pb.ProjectMove{ConversationId: ids[0], ProjectId: project}}}); status.Code(err) != codes.Aborted {
		t.Errorf("stale write after restart: %v", err)
	}
	if !gproto.Equal(snap, snapshotOf(t, c)) {
		t.Errorf("stale write changed state")
	}

	// Chat metadata and the paged transcript are unchanged by all of it.
	assertMetadataUnchanged(t, before, legacyView(t, c), nil)
	transcriptAfter, _ := pagedTranscript(t, c)
	if fmt.Sprint(transcriptAfter) != fmt.Sprint(transcriptBefore) {
		t.Errorf("long transcript changed across restart")
	}
}
