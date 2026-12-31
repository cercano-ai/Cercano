package server

import (
	"path/filepath"
	"testing"
	"time"

	"cercano/source/server/internal/conversation"
	"cercano/source/server/pkg/proto"
)

// After a restart the chat list reports only running runs that still wait on a
// valid blocker, however old it is, and never carries the blocker's text.
func TestChatListReportsAutonomyPauseAfterRestart(t *testing.T) {
	path := filepath.Join(t.TempDir(), "conversations.db")
	ctx := t.Context()
	before, store := newServerWithStore(t, path)
	recorded := time.Now().Add(-30 * 24 * time.Hour).UTC()
	const reason = "private blocker reason"
	valid := blockerFixtureJSON(recorded, reason)
	for _, c := range []struct{ id, state, blocker string }{
		{"paused", "running", valid},
		{"paused-too", "running", valid},
		{"resumed", "running", valid},
		{"working", "running", ""},
		{"malformed", "running", "{"},
		{"blank", "running", blockerFixtureJSON(recorded, "  ")},
		{"reviewing", "review_pending", valid},
		{"completed", "completed", valid}, // keeps its old blocker
		{"restarted", "completed", valid}, // a newer run follows
	} {
		run := createAutonomyRun(t, store, c.id, "running")
		run.State, run.BlockerJSON, run.UpdatedAt = c.state, c.blocker, recorded
		if err := store.UpdateAutonomyRun(ctx, run); err != nil {
			t.Fatal(err)
		}
		if err := store.Append(ctx, conversation.Turn{ConversationID: c.id, Role: "user", Content: "go"}); err != nil {
			t.Fatal(err)
		}
	}
	createAutonomyRun(t, store, "restarted", "running")
	if err := store.EnsureConversation(ctx, "ordinary", "", "test-model"); err != nil {
		t.Fatal(err)
	}
	if err := store.Append(ctx, conversation.Turn{ConversationID: "ordinary", Role: "user", Content: "hi"}); err != nil {
		t.Fatal(err)
	}
	before.clearAutonomyBlockerAtRequestStart(ctx, "resumed") // the user's reply
	if err := store.Close(); err != nil {
		t.Fatal(err)
	}

	after, _ := newServerWithStore(t, path)
	listed, err := renameRPCClient(t, after).ListConversations(ctx, &proto.ListConversationsRequest{})
	if err != nil {
		t.Fatal(err)
	}
	want := map[string]bool{"paused": true, "paused-too": true, "resumed": false, "working": false, "malformed": false,
		"blank": false, "reviewing": false, "completed": false, "restarted": false, "ordinary": false}
	for _, c := range listed.GetConversations() {
		paused, ok := want[c.GetId()]
		if !ok || c.GetAutonomyPaused() != paused {
			t.Errorf("%s: autonomy_paused = %v, want %v (expected chat: %v)", c.GetId(), c.GetAutonomyPaused(), paused, ok)
		}
		if c.GetTitle() == reason || c.GetRecap() == reason {
			t.Errorf("%s: the list exposes the blocker reason", c.GetId())
		}
		delete(want, c.GetId())
	}
	if len(want) != 0 {
		t.Errorf("missing chats: %v", want)
	}
}
