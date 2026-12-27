package persistence

import (
	"context"
	"testing"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/pkg/proto"
)

// Manual rename must fail explicitly when there is nowhere to persist it.
func TestRenameConversationUnavailableBackendFails(t *testing.T) {
	var typedNil *agent.Agent
	cases := map[string]ConvAgent{
		"nil conv agent":        nil,
		"agent without store":   agent.NewAgent(nil, nil),
		"typed nil agent":       typedNil,
		"fake agent, nil store": viewportResumeFakeAgent{},
	}
	for name, ca := range cases {
		t.Run(name, func(t *testing.T) {
			x := New(ca, nil, nil, nil, nil, nil, nil, nil)
			resp, err := x.RenameConversation(context.Background(), &proto.RenameConversationRequest{ConversationId: "conv-1", Title: "manual"})
			if err == nil {
				t.Fatalf("rename returned success (%v) with no persistence backend", resp)
			}
			if resp != nil {
				t.Fatalf("rename returned a response alongside error: %v", resp)
			}
		})
	}
}

func TestRenameConversationWithStoreSucceeds(t *testing.T) {
	ctx := context.Background()
	store, err := conversation.Open(":memory:")
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = store.Close() })
	x := New(agent.NewAgent(nil, nil, agent.WithPersistentStore(store)), nil, nil, nil, nil, nil, nil, nil)
	resp, err := x.RenameConversation(ctx, &proto.RenameConversationRequest{ConversationId: "conv-1", Title: "manual"})
	if err != nil || !resp.GetOk() {
		t.Fatalf("rename: resp=%v err=%v", resp, err)
	}
	info, err := store.Get(ctx, "conv-1")
	if err != nil || info.Title != "manual" || info.TitleSource != "user" {
		t.Fatalf("stored info=%+v err=%v", info, err)
	}
}
