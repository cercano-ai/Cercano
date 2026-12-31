package agentclient

import (
	"context"
	"os"
	"path/filepath"
	"sync/atomic"
	"testing"

	"cercano/source/server/internal/conversation"
	"cercano/source/server/pkg/proto"

	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

// hookedProjectStore runs a hook once, just before the first project chat creation,
// to interleave a second synthetic client deterministically.
type hookedProjectStore struct {
	conversation.Store
	conversation.ProjectStore
	fired atomic.Bool
	hook  func()
}

func (h *hookedProjectStore) CreateProjectConversation(ctx context.Context, r conversation.ProjectRequest, conv, project, dir string, resolve func(string) (string, error)) (conversation.ProjectActionResult, conversation.StorageResult) {
	if h.hook != nil && h.fired.CompareAndSwap(false, true) {
		h.hook()
	}
	return h.ProjectStore.CreateProjectConversation(ctx, r, conv, project, dir, resolve)
}

func projectChatFixture(t *testing.T) (context.Context, conversation.Store, *hookedProjectStore, *Client, string, string, int64) {
	t.Helper()
	home := isolateProjectsHome(t)
	ctx := projectCtx(t)
	store := openProjectStore(t, filepath.Join(t.TempDir(), "conversations.db"))
	t.Cleanup(func() { _ = store.Close() })
	hs := &hookedProjectStore{Store: store, ProjectStore: store.(conversation.ProjectStore)}
	c := serveProjects(t, hs)
	def := filepath.Join(home, "synthetic-default")
	if err := os.MkdirAll(def, 0o700); err != nil {
		t.Fatal(err)
	}
	cr, err := c.CreateProject(ctx, "act-create", 0, "Work", def)
	if err != nil {
		t.Fatal(err)
	}
	return ctx, store, hs, c, def, cr.GetResult().GetProjectId(), cr.GetSnapshot().GetRevision()
}

// A stale request must never delete a chat that a concurrent request created
// and filed with the same conversation ID.
func TestCreateProjectChatStaleRequestNeverDeletesConcurrentChat(t *testing.T) {
	ctx, store, hs, c, _, pid, rev := projectChatFixture(t)
	var winner *proto.CreateProjectChatResponse
	var winErr error
	hs.hook = func() {
		winner, winErr = c.CreateProjectChat(ctx, &proto.CreateProjectChatRequest{ActionId: "act-win", ExpectedRevision: rev, ProjectId: pid, ConversationId: "shared"})
	}
	_, err := c.CreateProjectChat(ctx, &proto.CreateProjectChatRequest{ActionId: "act-stale", ExpectedRevision: rev - 1, ProjectId: pid, ConversationId: "shared"})
	if !hs.fired.Load() {
		// No separate move step: run the second client now so the
		// invariant is checked either way.
		winner, winErr = c.CreateProjectChat(ctx, &proto.CreateProjectChatRequest{ActionId: "act-win", ExpectedRevision: rev, ProjectId: pid, ConversationId: "shared"})
	}
	if err == nil {
		t.Fatal("stale request succeeded")
	}
	if winErr != nil {
		t.Fatalf("concurrent create: %v", winErr)
	}
	if _, err := store.Get(ctx, "shared"); err != nil {
		t.Fatalf("chat filed by the concurrent request was deleted: %v (winner %v)", err, winner)
	}
	snap, err := c.GetProjectSnapshot(ctx)
	if err != nil || membership(snap)["shared"] != pid {
		t.Fatalf("filing lost: %v %v", snap, err)
	}
}

// CreateProjectChat creates a chat; it never files an existing one, even in
// the same directory.
func TestCreateProjectChatNeverAttachesExistingChat(t *testing.T) {
	ctx, store, _, c, def, pid, rev := projectChatFixture(t)
	if err := store.EnsureConversation(ctx, "old", def, "m"); err != nil {
		t.Fatal(err)
	}
	_, err := c.CreateProjectChat(ctx, &proto.CreateProjectChatRequest{ActionId: "act-old", ExpectedRevision: rev, ProjectId: pid, ConversationId: "old"})
	if status.Code(err) != codes.AlreadyExists {
		t.Fatalf("existing chat: %v", err)
	}
	snap, _ := c.GetProjectSnapshot(ctx)
	if membership(snap)["old"] != "" || snap.GetRevision() != rev {
		t.Fatalf("existing chat attached: %v", snap)
	}
}

// A lost response retried with the same identity replays the original result
// even after another client changed the project's default directory.
func TestCreateProjectChatReplayAfterDefaultDirChange(t *testing.T) {
	ctx, store, _, c, def, pid, rev := projectChatFixture(t)
	req := &proto.CreateProjectChatRequest{ActionId: "act-chat", ExpectedRevision: rev, ProjectId: pid, ConversationId: "lost"}
	first, err := c.CreateProjectChat(ctx, req)
	if err != nil {
		t.Fatal(err)
	}
	other := filepath.Join(filepath.Dir(def), "synthetic-other")
	if err := os.MkdirAll(other, 0o700); err != nil {
		t.Fatal(err)
	}
	if _, err := c.MutateProjects(ctx, &proto.ProjectMutationRequest{ActionId: "act-dir", ExpectedRevision: first.GetSnapshot().GetRevision(),
		Change: &proto.ProjectMutationRequest_SetDefaultDir{SetDefaultDir: &proto.ProjectSetDefaultDir{ProjectId: pid, DefaultDir: other}}}); err != nil {
		t.Fatal(err)
	}
	again, err := c.CreateProjectChat(ctx, req)
	if err != nil || !again.GetResult().GetReplayed() || again.GetWorkDir() != def || again.GetResult().GetSeq() != first.GetResult().GetSeq() {
		t.Fatalf("replay = %v %v", again, err)
	}
	if info, err := store.Get(ctx, "lost"); err != nil || info.ProjectDir != def {
		t.Fatalf("chat row = %v %v", info, err)
	}
}
