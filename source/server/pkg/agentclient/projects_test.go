package agentclient

import (
	"context"
	"net"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/server"
	"cercano/source/server/pkg/proto"

	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/credentials/insecure"
	"google.golang.org/grpc/status"
	"google.golang.org/grpc/test/bufconn"
)

// These tests run a real agent server over bufconn against a temporary store,
// with HOME isolated. All data is synthetic.

func isolateProjectsHome(t *testing.T) string {
	t.Helper()
	home := t.TempDir()
	t.Setenv("HOME", home)
	t.Setenv("CERCANO_CONVERSATIONS_DB", "")
	return home
}

func serveProjects(t *testing.T, store conversation.Store) *Client {
	t.Helper()
	dir := t.TempDir()
	s := server.NewServerWithLogs(agent.NewAgent(nil, nil, agent.WithPersistentStore(store)), nil, nil, nil, nil, filepath.Join(dir, "routing.log"), filepath.Join(dir, "failure.log"))
	t.Cleanup(func() { _ = s.Shutdown() })
	return serveAgent(t, s)
}

func serveAgent(t *testing.T, srv proto.AgentServer) *Client {
	t.Helper()
	lis := bufconn.Listen(1 << 20)
	g := grpc.NewServer()
	proto.RegisterAgentServer(g, srv)
	go func() { _ = g.Serve(lis) }()
	t.Cleanup(g.Stop)
	conn, err := grpc.NewClient("passthrough:///projects", grpc.WithTransportCredentials(insecure.NewCredentials()),
		grpc.WithContextDialer(func(ctx context.Context, _ string) (net.Conn, error) { return lis.DialContext(ctx) }))
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = conn.Close() })
	return &Client{conn: conn, agent: proto.NewAgentClient(conn)}
}

func openProjectStore(t *testing.T, path string) conversation.Store {
	t.Helper()
	st, err := conversation.Open(path)
	if err != nil {
		t.Fatal(err)
	}
	return st
}

func projectCtx(t *testing.T) context.Context {
	ctx, cancel := context.WithTimeout(t.Context(), 30*time.Second)
	t.Cleanup(cancel)
	return ctx
}

func findProject(s *proto.ProjectSnapshot, id string) *proto.ProjectSummary {
	for _, p := range s.GetProjects() {
		if p.GetId() == id {
			return p
		}
	}
	return nil
}

func membership(s *proto.ProjectSnapshot) map[string]string {
	m := map[string]string{}
	for _, x := range s.GetMemberships() {
		m[x.GetConversationId()] = x.GetProjectId()
	}
	return m
}

func TestProjectsRPCSnapshotCountsEmptyProjectsAndOtherClients(t *testing.T) {
	isolateProjectsHome(t)
	ctx := projectCtx(t)
	path := filepath.Join(t.TempDir(), "conversations.db")
	store := openProjectStore(t, path)
	defer store.Close()
	for _, id := range []string{"chat-a", "chat-b", "chat-c"} {
		if err := store.EnsureConversation(ctx, id, "/synthetic/shared", "m"); err != nil {
			t.Fatal(err)
		}
	}
	a, b := serveProjects(t, store), serveProjects(t, store)

	snap, err := a.GetProjectSnapshot(ctx)
	if err != nil {
		t.Fatal(err)
	}
	if snap.GetRevision() != 0 || len(snap.GetProjects()) != 0 || len(snap.GetMemberships()) != 0 || snap.GetNextUndo() != nil {
		t.Fatalf("fresh snapshot = %v", snap)
	}
	created, err := a.CreateProject(ctx, "act-create-1", snap.GetRevision(), "Alpha", "")
	if err != nil {
		t.Fatal(err)
	}
	alpha := created.GetResult().GetProjectId()
	empty, err := a.CreateProject(ctx, "act-create-2", created.GetSnapshot().GetRevision(), "Empty", "")
	if err != nil {
		t.Fatal(err)
	}
	rev := empty.GetSnapshot().GetRevision()
	for i, id := range []string{"chat-a", "chat-b"} {
		resp, err := a.MoveConversationToProject(ctx, "act-move-"+id, rev, id, alpha)
		if err != nil {
			t.Fatalf("move %d: %v", i, err)
		}
		rev = resp.GetSnapshot().GetRevision()
	}
	// Another client sees counts, the empty project and memberships, with no
	// chat history paging involved.
	other, err := b.GetProjectSnapshot(ctx)
	if err != nil {
		t.Fatal(err)
	}
	if other.GetRevision() != rev || rev != 4 {
		t.Fatalf("revision = %d (want %d = 4)", other.GetRevision(), rev)
	}
	if p := findProject(other, alpha); p == nil || p.GetMemberCount() != 2 || p.GetName() != "Alpha" {
		t.Fatalf("alpha = %v", p)
	}
	if p := findProject(other, empty.GetResult().GetProjectId()); p == nil || p.GetMemberCount() != 0 {
		t.Fatalf("empty project missing: %v", other.GetProjects())
	}
	if m := membership(other); len(m) != 2 || m["chat-a"] != alpha || m["chat-b"] != alpha || m["chat-c"] != "" {
		t.Fatalf("memberships = %v", m)
	}
	if u := other.GetNextUndo(); u == nil || u.GetActionId() != "act-move-chat-b" || u.GetLabel() != "Undo Move chat to \u201cAlpha\u201d" {
		t.Fatalf("next undo = %v", u)
	}
	// Filing never changes directories (older clients keep project_dir).
	list, err := store.Get(ctx, "chat-a")
	if err != nil || list.ProjectDir != "/synthetic/shared" {
		t.Fatalf("directory changed: %v %v", list, err)
	}
	// Changes from b are visible to a; a stale revision is refused, not merged.
	if _, err := b.MutateProjects(ctx, &proto.ProjectMutationRequest{ActionId: "act-rename", ExpectedRevision: rev,
		Change: &proto.ProjectMutationRequest_Rename{Rename: &proto.ProjectRename{ProjectId: alpha, Name: "Alpha Two"}}}); err != nil {
		t.Fatal(err)
	}
	_, err = a.MoveConversationToProject(ctx, "act-stale", rev, "chat-c", alpha)
	if !ProjectRevisionConflict(err) {
		t.Fatalf("stale revision: %v", err)
	}
	fresh, _ := a.GetProjectSnapshot(ctx)
	if p := findProject(fresh, alpha); p.GetName() != "Alpha Two" || fresh.GetRevision() != rev+1 {
		t.Fatalf("after other client: %v", fresh)
	}
	// Unfile and delete: deleting returns chats to Unfiled, never deletes them.
	resp, err := a.MoveConversationToProject(ctx, "act-unfile", fresh.GetRevision(), "chat-a", "")
	if err != nil || membership(resp.GetSnapshot())["chat-a"] != "" {
		t.Fatalf("unfile: %v %v", resp, err)
	}
	del, err := a.MutateProjects(ctx, &proto.ProjectMutationRequest{ActionId: "act-delete", ExpectedRevision: resp.GetSnapshot().GetRevision(),
		Change: &proto.ProjectMutationRequest_Delete{Delete: &proto.ProjectDelete{ProjectId: alpha}}})
	if err != nil || findProject(del.GetSnapshot(), alpha) != nil || len(del.GetSnapshot().GetMemberships()) != 0 {
		t.Fatalf("delete: %v %v", del, err)
	}
	if _, err := store.Get(ctx, "chat-b"); err != nil {
		t.Fatalf("delete removed a chat: %v", err)
	}
}

func TestProjectsRPCRetryLabeledUndoAndBatch(t *testing.T) {
	isolateProjectsHome(t)
	ctx := projectCtx(t)
	path := filepath.Join(t.TempDir(), "conversations.db")
	store := openProjectStore(t, path)
	for i := 0; i < 3; i++ {
		if err := store.EnsureConversation(ctx, "chat-"+string(rune('a'+i)), "/synthetic/w", "m"); err != nil {
			t.Fatal(err)
		}
	}
	c := serveProjects(t, store)
	batch := &proto.ProjectMutationRequest{ActionId: "act-batch", ExpectedRevision: 0, Change: &proto.ProjectMutationRequest_Batch{Batch: &proto.ProjectBatch{
		NewProjects: []*proto.ProjectNewProject{{Key: "k1", Name: "Synthetic"}},
		Moves:       []*proto.ProjectMove{{ConversationId: "chat-a", NewProjectKey: "k1"}, {ConversationId: "chat-b", NewProjectKey: "k1"}},
	}}}
	first, err := c.MutateProjects(ctx, batch)
	if err != nil {
		t.Fatal(err)
	}
	pid := first.GetResult().GetCreatedProjects()["k1"]
	if pid == "" || first.GetResult().GetReplayed() || first.GetResult().GetLabel() == "" {
		t.Fatalf("batch result = %v", first.GetResult())
	}
	// A lost response is retried with the same identity: stored result, no
	// second application, even though the revision has since advanced.
	retry, err := c.MutateProjects(ctx, batch)
	if err != nil {
		t.Fatal(err)
	}
	if !retry.GetResult().GetReplayed() || retry.GetResult().GetCreatedProjects()["k1"] != pid || retry.GetSnapshot().GetRevision() != first.GetSnapshot().GetRevision() || len(retry.GetSnapshot().GetProjects()) != 1 {
		t.Fatalf("retry = %v", retry)
	}
	// Same identity, different request: refused.
	batch.GetBatch().Moves = batch.GetBatch().Moves[:1]
	if _, err := c.MutateProjects(ctx, batch); status.Code(err) != codes.AlreadyExists {
		t.Fatalf("reused action id: %v", err)
	}
	mv, err := c.MoveConversationToProject(ctx, "act-move-c", first.GetSnapshot().GetRevision(), "chat-c", pid)
	if err != nil {
		t.Fatal(err)
	}
	// Labeled Undo: a target that is not newest is refused without changes.
	if _, err := c.UndoProjectAction(ctx, "undo-wrong", "act-batch"); !ProjectRevisionConflict(err) {
		t.Fatalf("stale undo target: %v", err)
	}
	label := mv.GetSnapshot().GetNextUndo()
	if label.GetActionId() != "act-move-c" || !strings.HasPrefix(label.GetLabel(), "Undo ") {
		t.Fatalf("label = %v", label)
	}
	u1, err := c.UndoProjectAction(ctx, "undo-1", label.GetActionId())
	if err != nil || u1.GetResult().GetUndoneActionId() != "act-move-c" || membership(u1.GetSnapshot())["chat-c"] != "" {
		t.Fatalf("undo move: %v %v", u1, err)
	}
	// Undo retry replays rather than undoing the next action.
	again, err := c.UndoProjectAction(ctx, "undo-1", label.GetActionId())
	if err != nil || !again.GetResult().GetReplayed() || again.GetSnapshot().GetNextUndo().GetActionId() != "act-batch" {
		t.Fatalf("undo retry: %v %v", again, err)
	}
	if !strings.Contains(again.GetSnapshot().GetNextUndo().GetLabel(), "Organize 2 chats") {
		t.Fatalf("batch label = %v", again.GetSnapshot().GetNextUndo())
	}
	u2, err := c.UndoProjectAction(ctx, "undo-2", "act-batch")
	if err != nil || len(u2.GetSnapshot().GetProjects()) != 0 || len(u2.GetSnapshot().GetMemberships()) != 0 || u2.GetSnapshot().GetNextUndo() != nil {
		t.Fatalf("undo batch: %v %v", u2, err)
	}
	if _, err := c.UndoProjectAction(ctx, "undo-3", "act-batch"); status.Code(err) == codes.OK {
		t.Fatal("undo with empty history succeeded")
	}
	// Undo history and state survive reopen.
	rev := u2.GetSnapshot().GetRevision()
	if err := store.Close(); err != nil {
		t.Fatal(err)
	}
	reopened := openProjectStore(t, path)
	defer reopened.Close()
	snap, err := serveProjects(t, reopened).GetProjectSnapshot(ctx)
	if err != nil || snap.GetRevision() != rev || len(snap.GetProjects()) != 0 {
		t.Fatalf("reopen: %v %v", snap, err)
	}
}

func TestProjectsRPCUndoConflictIsExplained(t *testing.T) {
	isolateProjectsHome(t)
	ctx := projectCtx(t)
	store := openProjectStore(t, filepath.Join(t.TempDir(), "conversations.db"))
	defer store.Close()
	c := serveProjects(t, store)
	cr, err := c.CreateProject(ctx, "act-create", 0, "Before", "")
	if err != nil {
		t.Fatal(err)
	}
	pid := cr.GetResult().GetProjectId()
	ren, err := c.MutateProjects(ctx, &proto.ProjectMutationRequest{ActionId: "act-rename", ExpectedRevision: cr.GetSnapshot().GetRevision(),
		Change: &proto.ProjectMutationRequest_Rename{Rename: &proto.ProjectRename{ProjectId: pid, Name: "After"}}})
	if err != nil {
		t.Fatal(err)
	}
	// An external writer (a different actor on the same store) changes the
	// record the newest action touched.
	ps := store.(conversation.ProjectStore)
	if _, r := ps.RenameProject(ctx, conversation.ProjectRequest{Actor: "synthetic-other", ActionID: "ext-1", ExpectedRevision: ren.GetSnapshot().GetRevision()}, pid, "External"); r.Err != nil {
		t.Fatal(r.Err)
	}
	resp, err := c.UndoProjectAction(ctx, "undo-rename", "act-rename")
	if err != nil {
		t.Fatal(err)
	}
	if resp.GetResult() != nil || len(resp.GetUndoConflictReasons()) == 0 {
		t.Fatalf("expected explained conflict, got %v", resp)
	}
	if p := findProject(resp.GetSnapshot(), pid); p.GetName() != "External" || resp.GetSnapshot().GetNextUndo().GetActionId() != "act-rename" {
		t.Fatalf("conflict changed data or consumed undo: %v", resp.GetSnapshot())
	}
}

func TestProjectsRPCCreateProjectChat(t *testing.T) {
	home := isolateProjectsHome(t)
	ctx := projectCtx(t)
	store := openProjectStore(t, filepath.Join(t.TempDir(), "conversations.db"))
	defer store.Close()
	c := serveProjects(t, store)
	def := filepath.Join(home, "synthetic-default")
	override := filepath.Join(home, "synthetic-override")
	for _, d := range []string{def, override} {
		if err := os.MkdirAll(d, 0o700); err != nil {
			t.Fatal(err)
		}
	}
	cr, err := c.CreateProject(ctx, "act-create", 0, "Work", def)
	if err != nil {
		t.Fatal(err)
	}
	pid, rev := cr.GetResult().GetProjectId(), cr.GetSnapshot().GetRevision()

	// Default directory.
	resp, err := c.CreateProjectChat(ctx, &proto.CreateProjectChatRequest{ActionId: "act-chat-1", ExpectedRevision: rev, ProjectId: pid, ConversationId: "new-chat-1"})
	if err != nil {
		t.Fatal(err)
	}
	if resp.GetWorkDir() != def || membership(resp.GetSnapshot())["new-chat-1"] != pid || findProject(resp.GetSnapshot(), pid).GetMemberCount() != 1 {
		t.Fatalf("create chat = %v", resp)
	}
	info, err := store.Get(ctx, "new-chat-1")
	if err != nil || info.ProjectDir != def || info.Kind != "main" {
		t.Fatalf("chat row = %v %v", info, err)
	}
	// Retry with the same identity creates nothing new.
	again, err := c.CreateProjectChat(ctx, &proto.CreateProjectChatRequest{ActionId: "act-chat-1", ExpectedRevision: rev, ProjectId: pid, ConversationId: "new-chat-1"})
	if err != nil || !again.GetResult().GetReplayed() || again.GetSnapshot().GetRevision() != resp.GetSnapshot().GetRevision() {
		t.Fatalf("retry = %v %v", again, err)
	}
	// Explicit override wins over the default.
	rev = resp.GetSnapshot().GetRevision()
	ov, err := c.CreateProjectChat(ctx, &proto.CreateProjectChatRequest{ActionId: "act-chat-2", ExpectedRevision: rev, ProjectId: pid, ConversationId: "new-chat-2", WorkDir: override})
	if err != nil || ov.GetWorkDir() != override {
		t.Fatalf("override = %v %v", ov, err)
	}
	rev = ov.GetSnapshot().GetRevision()
	// Invalid paths are refused, never substituted; no chat row is left.
	for name, dir := range map[string]string{"relative": "relative/dir", "missing": filepath.Join(home, "absent")} {
		_, err := c.CreateProjectChat(ctx, &proto.CreateProjectChatRequest{ActionId: "act-bad-" + name, ExpectedRevision: rev, ProjectId: pid, ConversationId: "bad-" + name, WorkDir: dir})
		if status.Code(err) != codes.InvalidArgument && status.Code(err) != codes.FailedPrecondition {
			t.Fatalf("%s: %v", name, err)
		}
		if _, err := store.Get(ctx, "bad-"+name); err == nil {
			t.Fatalf("%s: chat row left behind", name)
		}
	}
	// A failed move (stale revision) removes the row it created.
	if _, err := c.CreateProjectChat(ctx, &proto.CreateProjectChatRequest{ActionId: "act-stale", ExpectedRevision: 0, ProjectId: pid, ConversationId: "stale-chat"}); !ProjectRevisionConflict(err) {
		t.Fatalf("stale: %v", err)
	}
	if _, err := store.Get(ctx, "stale-chat"); err == nil {
		t.Fatal("stale create left a chat row")
	}
	// An existing chat in another directory is never redirected or refiled.
	if err := store.EnsureConversation(ctx, "existing", "/synthetic/elsewhere", "m"); err != nil {
		t.Fatal(err)
	}
	if _, err := c.CreateProjectChat(ctx, &proto.CreateProjectChatRequest{ActionId: "act-existing", ExpectedRevision: rev, ProjectId: pid, ConversationId: "existing"}); status.Code(err) != codes.AlreadyExists {
		t.Fatalf("existing chat: %v", err)
	}
	// Unknown project and project without default directory.
	if _, err := c.CreateProjectChat(ctx, &proto.CreateProjectChatRequest{ActionId: "act-x", ExpectedRevision: rev, ProjectId: "nope", ConversationId: "x"}); status.Code(err) != codes.NotFound {
		t.Fatalf("unknown project: %v", err)
	}
	bare, err := c.CreateProject(ctx, "act-bare", rev, "Bare", "")
	if err != nil {
		t.Fatal(err)
	}
	if _, err := c.CreateProjectChat(ctx, &proto.CreateProjectChatRequest{ActionId: "act-y", ExpectedRevision: bare.GetSnapshot().GetRevision(), ProjectId: bare.GetResult().GetProjectId(), ConversationId: "y"}); status.Code(err) != codes.InvalidArgument {
		t.Fatalf("no default dir: %v", err)
	}
	// One Undo removes the filing but keeps the chat.
	u, err := c.UndoProjectAction(ctx, "undo-bare", "act-bare")
	if err != nil {
		t.Fatal(err)
	}
	u, err = c.UndoProjectAction(ctx, "undo-chat-2", u.GetSnapshot().GetNextUndo().GetActionId())
	if err != nil || membership(u.GetSnapshot())["new-chat-2"] != "" {
		t.Fatalf("undo chat filing: %v %v", u, err)
	}
	if _, err := store.Get(ctx, "new-chat-2"); err != nil {
		t.Fatalf("undo deleted the chat: %v", err)
	}
}

func TestProjectsRPCFailsClosed(t *testing.T) {
	isolateProjectsHome(t)
	ctx := projectCtx(t)
	dir := t.TempDir()
	// No store: unavailable, nothing pretended.
	s := server.NewServerWithLogs(agent.NewAgent(nil, nil), nil, nil, nil, nil, filepath.Join(dir, "r.log"), filepath.Join(dir, "f.log"))
	t.Cleanup(func() { _ = s.Shutdown() })
	c := serveAgent(t, s)
	if _, err := c.GetProjectSnapshot(ctx); status.Code(err) != codes.Unavailable {
		t.Fatalf("snapshot without store: %v", err)
	}
	if _, err := c.CreateProject(ctx, "a", 0, "X", ""); status.Code(err) != codes.Unavailable {
		t.Fatalf("mutate without store: %v", err)
	}
	// An older agent: UNIMPLEMENTED, detectable by the client.
	old := serveAgent(t, &proto.UnimplementedAgentServer{})
	if _, err := old.GetProjectSnapshot(ctx); !ProjectsUnsupported(err) {
		t.Fatalf("old agent: %v", err)
	}
	// Invalid input is refused without effect.
	store := openProjectStore(t, filepath.Join(dir, "conversations.db"))
	defer store.Close()
	c = serveProjects(t, store)
	for name, req := range map[string]*proto.ProjectMutationRequest{
		"no change":         {ActionId: "a"},
		"no action id":      {Change: &proto.ProjectMutationRequest_Create{Create: &proto.ProjectCreate{Name: "X"}}},
		"blank name":        {ActionId: "b", Change: &proto.ProjectMutationRequest_Create{Create: &proto.ProjectCreate{Name: "  "}}},
		"relative dir":      {ActionId: "c", Change: &proto.ProjectMutationRequest_Create{Create: &proto.ProjectCreate{Name: "X", DefaultDir: "rel"}}},
		"key outside batch": {ActionId: "d", Change: &proto.ProjectMutationRequest_Move{Move: &proto.ProjectMove{ConversationId: "x", NewProjectKey: "k"}}},
	} {
		if _, err := c.MutateProjects(ctx, req); status.Code(err) != codes.InvalidArgument {
			t.Fatalf("%s: %v", name, err)
		}
	}
	if _, err := c.MoveConversationToProject(ctx, "e", 0, "missing-chat", ""); status.Code(err) != codes.NotFound {
		t.Fatalf("missing chat: %v", err)
	}
	snap, err := c.GetProjectSnapshot(ctx)
	if err != nil || snap.GetRevision() != 0 || snap.GetNextUndo() != nil {
		t.Fatalf("failed requests changed state: %v %v", snap, err)
	}
}
