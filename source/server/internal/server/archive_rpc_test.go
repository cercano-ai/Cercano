package server

import (
	"path/filepath"
	"testing"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/conversation"
	pb "cercano/source/server/pkg/proto"

	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

func TestSetConversationArchivedRPCRoundTrip(t *testing.T) {
	ctx := t.Context()
	store, err := conversation.Open(filepath.Join(t.TempDir(), "conversations.db"))
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = store.Close() })
	const id = "target"
	for _, conversationID := range []string{id, "other"} {
		if err := store.EnsureConversation(ctx, conversationID, "/synthetic/project", "model"); err != nil {
			t.Fatal(err)
		}
		if err := store.Append(ctx, conversation.Turn{ConversationID: conversationID, Role: "user", Content: "synthetic turn"}); err != nil {
			t.Fatal(err)
		}
	}
	c := renameRPCClient(t, renameRPCServer(t, agent.NewAgent(nil, nil, agent.WithPersistentStore(store))))
	for _, archived := range []bool{true, false} {
		resp, err := c.SetConversationArchived(ctx, &pb.SetConversationArchivedRequest{ConversationId: id, Archived: archived})
		if err != nil || !resp.GetOk() {
			t.Fatalf("set archived=%t: resp=%v err=%v", archived, resp, err)
		}
		got, err := c.GetConversation(ctx, &pb.GetConversationRequest{ConversationId: id})
		if err != nil || got.GetId() != id || got.GetArchived() != archived {
			t.Fatalf("get archived=%t: got=%v err=%v", archived, got, err)
		}
		list, err := c.ListConversations(ctx, &pb.ListConversationsRequest{ProjectDir: "/synthetic/project"})
		if err != nil {
			t.Fatal(err)
		}
		want := map[string]bool{id: archived, "other": false}
		for _, summary := range list.GetConversations() {
			state, ok := want[summary.GetId()]
			if !ok || summary.GetArchived() != state {
				t.Fatalf("list after setting archived=%t: unexpected summary %v", archived, summary)
			}
			delete(want, summary.GetId())
		}
		if len(want) != 0 {
			t.Fatalf("list after setting archived=%t: missing %v", archived, want)
		}
	}
	if resp, err := c.SetConversationArchived(ctx, &pb.SetConversationArchivedRequest{ConversationId: "missing", Archived: true}); err == nil || resp != nil {
		t.Fatalf("archive missing conversation: resp=%v err=%v", resp, err)
	}
}

func TestSetConversationArchivedRPCNoStoreFails(t *testing.T) {
	c := renameRPCClient(t, renameRPCServer(t, agent.NewAgent(nil, nil)))
	resp, err := c.SetConversationArchived(t.Context(), &pb.SetConversationArchivedRequest{ConversationId: "target", Archived: true})
	if status.Code(err) != codes.FailedPrecondition || resp != nil {
		t.Fatalf("archive without store: resp=%v err=%v", resp, err)
	}
}

func TestSetConversationArchivedRequiresTargetOwnership(t *testing.T) {
	s, ctx, owner, _ := preparedWakeFixture(t)
	req := &pb.SetConversationArchivedRequest{ConversationId: "parent", Archived: true}
	stale := owner
	stale.Epoch = "stale"
	if resp, err := s.SetConversationArchived(foregroundBinding(ctx, stale), req); err == nil || resp != nil {
		t.Fatalf("archive with stale binding: resp=%v err=%v", resp, err)
	}
	bound := foregroundBinding(ctx, owner)
	if resp, err := s.SetConversationArchived(bound, &pb.SetConversationArchivedRequest{ConversationId: "child", Archived: true}); status.Code(err) != codes.InvalidArgument || resp != nil {
		t.Fatalf("archive with mismatched binding: resp=%v err=%v", resp, err)
	}
	if got, err := s.GetConversation(ctx, &pb.GetConversationRequest{ConversationId: "parent"}); err != nil || got.GetArchived() {
		t.Fatalf("archive state after rejected writes: got=%v err=%v", got, err)
	}
	if resp, err := s.SetConversationArchived(bound, req); err != nil || !resp.GetOk() {
		t.Fatalf("archive with valid binding: resp=%v err=%v", resp, err)
	}
	if got, err := s.GetConversation(ctx, &pb.GetConversationRequest{ConversationId: "parent"}); err != nil || !got.GetArchived() {
		t.Fatalf("archive state after valid write: got=%v err=%v", got, err)
	}
}
