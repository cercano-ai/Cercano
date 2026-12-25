package taskrun

import (
	"context"
	"path/filepath"
	"testing"
	"time"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
)

// Regression for the retained-work wedge: a same-host terminal release (and
// its cross-host twin via CancelClosingTasks) converges the conversation with
// CancelConversation. An executor parked on a committed safe pause must unwind
// through the explicit-stop path so its admission ticket completes and the
// drain finishes, while the durable pause survives for a later review turn.
func TestCancelConversationUnwindsPauseParkedExecutor(t *testing.T) {
	ctx := t.Context()
	path := filepath.Join(t.TempDir(), "owned.db")
	if err := conversation.PrepareCoexistence(ctx, path); err != nil {
		t.Fatal(err)
	}
	store, err := conversation.OpenCoexistence(ctx, path, conversation.CurrentCoexistenceDeclaration())
	if err != nil {
		t.Fatal(err)
	}
	defer store.Close()
	owner, err := conversation.AcquireOwnership(ctx, store, "parent", "host")
	if err != nil {
		t.Fatal(err)
	}
	defer owner.Close()
	ownedCtx := conversation.WithOwnership(ctx, owner)
	if err := store.EnsureConversation(ownedCtx, "parent", "", ""); err != nil {
		t.Fatal(err)
	}
	admission := broker.NewAdmission("host")
	identity := broker.Owner{Conversation: "parent", Host: "host", Epoch: owner.Epoch()}
	if err := admission.RegisterOwner(identity); err != nil {
		t.Fatal(err)
	}

	manager, err := NewPreparedOwnedCompletion(store.(conversation.TaskStore),
		func(ctx context.Context, spec dispatch.Spec) (dispatch.Result, error) {
			// Park on a committed budget pause and stay there until cancelled.
			_, err := spec.BudgetPause(ctx, dispatch.BudgetPause{
				OriginalIterations: 10, OriginalTokens: 100,
				Iterations: 1, Tokens: 10,
				Early:      &dispatch.BudgetEarlyRequest{Iterations: true, Tokens: true, Evidence: "meaningful early progress"},
				Checkpoint: []byte("checkpoint"),
			})
			return dispatch.Result{}, err
		},
		func(context.Context, broker.Owner, string) error { return nil },
		admission,
		func(context.Context, string) (*conversation.Ownership, error) { return owner, nil },
	)
	if err != nil {
		t.Fatal(err)
	}
	defer manager.Close(context.Background())
	if err := manager.EnableBudgetExtensions(func(context.Context, string) bool { return true }); err != nil {
		t.Fatal(err)
	}

	record, err := manager.Launch(ownedCtx, dispatch.Spec{ConversationID: "parent", Task: "probe"})
	if err != nil {
		t.Fatal(err)
	}

	// Wait for the durable pause to commit; the executor is now parked.
	pauseStore := store.(conversation.SafePauseStore)
	deadline := time.Now().Add(5 * time.Second)
	for {
		if _, err := pauseStore.LoadSafePause(ctx, "parent", record.ID); err == nil {
			break
		}
		if time.Now().After(deadline) {
			t.Fatal("budget pause never committed")
		}
		time.Sleep(10 * time.Millisecond)
	}

	// The terminal drain opens with the parked executor's live ticket
	// outstanding: this is the wedge as it happened in production.
	closure, err := admission.DrainDisconnected(identity)
	if err != nil {
		t.Fatal(err)
	}
	if closure.Drained() {
		t.Fatal("drain completed with a parked executor still holding a ticket")
	}

	// The terminal release releases the parked executor; its durable pause
	// survives for a later review turn.
	if n := manager.ReleaseParked("parent", identity.Epoch); n != 1 {
		t.Fatalf("ReleaseParked cancelled %d executors, want 1", n)
	}

	// The parked executor unwinds through the stop path and completes its
	// ticket, so the drain converges.
	drained := make(chan struct{})
	go func() {
		for i := 0; i < 600; i++ { // bounded: 60s at 100ms
			if closure.Drained() {
				close(drained)
				return
			}
			time.Sleep(100 * time.Millisecond)
		}
	}()
	select {
	case <-drained:
	case <-time.After(60 * time.Second):
		t.Fatal("drain never completed after cancelling the parked executor")
	}

	// The durable pause survives cancellation for a later review turn.
	if _, err := pauseStore.LoadSafePause(ctx, "parent", record.ID); err != nil {
		t.Fatalf("durable pause lost by cancellation: %v", err)
	}
}
