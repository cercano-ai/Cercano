package server

import (
	"path/filepath"
	"testing"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/pkg/proto"
)

// The chat list carries each saved mode after a restart without restoring any
// profile, and a live profile replaces the saved one.
func TestChatListReportsSessionProfiles(t *testing.T) {
	path := filepath.Join(t.TempDir(), "conversations.db")
	ctx := t.Context()
	before, store := newServerWithStore(t, path)
	for id, state := range map[string]string{"running": "running", "reviewing": "review_pending", "completed": "completed", "replanned": "running"} {
		run := createAutonomyRun(t, store, id, "running")
		run.State = state
		if err := store.UpdateAutonomyRun(ctx, run); err != nil {
			t.Fatal(err)
		}
	}
	for _, id := range []string{"running", "reviewing", "completed", "replanned", "planning", "ordinary"} {
		if err := store.EnsureConversation(ctx, id, "", "test-model"); err != nil {
			t.Fatal(err)
		}
		if err := store.Append(ctx, conversation.Turn{ConversationID: id, Role: "user", Content: "go"}); err != nil {
			t.Fatal(err)
		}
	}
	check := func(srv *Server, want map[string]string) {
		t.Helper()
		listed, err := renameRPCClient(t, srv).ListConversations(ctx, &proto.ListConversationsRequest{})
		if err != nil {
			t.Fatal(err)
		}
		if len(listed.GetConversations()) != 6 {
			t.Errorf("listed %d chats, want 6", len(listed.GetConversations()))
		}
		for _, c := range listed.GetConversations() {
			if c.GetSessionProfile() != want[c.GetId()] {
				t.Errorf("%s: session_profile = %q, want %q", c.GetId(), c.GetSessionProfile(), want[c.GetId()])
			}
		}
	}
	for _, id := range []string{"planning", "replanned"} {
		if err := before.setSessionProfile(id, "plan"); err != nil {
			t.Fatal(err)
		}
	}
	check(before, map[string]string{"running": "autonomous", "reviewing": "autonomous", "planning": "plan", "replanned": "plan"})
	if err := store.Close(); err != nil {
		t.Fatal(err)
	}

	// Planning is saved too, and still takes precedence over an unfinished run.
	after, _ := newServerWithStore(t, path)
	check(after, map[string]string{"running": "autonomous", "reviewing": "autonomous", "planning": "plan", "replanned": "plan"})
	for _, id := range []string{"running", "planning"} {
		if got := after.profileBroker.ActiveName(id); got != agent.DefaultProfileName {
			t.Errorf("listing restored the %q profile", got)
		}
	}
}

// A chat-bound host reports live profiles only for chats it owns.
func TestChatListIgnoresLiveProfilesOfUnownedChats(t *testing.T) {
	srv, _, owner, _ := ordinaryPolicyFixture(t)
	listed := []*proto.Conversation{{Id: owner.Conversation}, {Id: "elsewhere"}, {Id: "elsewhere-running", SessionProfile: "autonomous"}}
	for _, c := range listed {
		if err := srv.profileBroker.SetActive(c.GetId(), "plan"); err != nil {
			t.Fatal(err)
		}
	}
	srv.overlayLiveProfiles(listed)
	for i, want := range []string{"plan", "", "autonomous"} {
		if got := listed[i].GetSessionProfile(); got != want {
			t.Errorf("%s: session_profile = %q, want %q", listed[i].GetId(), got, want)
		}
	}
}
