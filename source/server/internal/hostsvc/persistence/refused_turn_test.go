package persistence

import (
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/llm"
	"context"
	"path/filepath"
	"testing"
)

func TestCanceledUserAppendDoesNotReportPersistenceFailure(t *testing.T) {
	ctx := context.Background()
	store, err := conversation.Open(filepath.Join(t.TempDir(), "turns.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer store.Close()
	if err := store.EnsureConversation(ctx, "parent", "", ""); err != nil {
		t.Fatal(err)
	}
	x := &svc{convAgent: viewportResumeFakeAgent{store: store}}
	canceled, cancel := context.WithCancel(ctx)
	cancel()
	canceled = WithWriteFailure(canceled, nil)
	x.PersistTurn(canceled, "parent", llm.Message{Role: llm.RoleUser})
	t.Logf("write failure=%v", WriteFailure(canceled))
	if WriteFailure(canceled) != nil {
		t.Fatalf("preflight cancellation reported as uncertain: %v", WriteFailure(canceled))
	}
}
