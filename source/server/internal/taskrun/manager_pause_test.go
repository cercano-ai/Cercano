package taskrun

import (
	"context"
	"encoding/json"
	"errors"
	"path/filepath"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
)

func pausedTask(t *testing.T, ctx context.Context, store conversation.Store) string {
	t.Helper()
	tasks := store.(conversation.TaskStore)
	now := time.Now()
	if err := tasks.InsertTask(ctx, conversation.TaskRecord{ID: "task", ParentID: "parent", ChildID: "child", Status: "accepted", CreatedAt: now, UpdatedAt: now}); err != nil {
		t.Fatal(err)
	}
	if err := tasks.StartTask(ctx, "parent", "task"); err != nil {
		t.Fatal(err)
	}
	ledger := testLedger(t)
	req, err := ledger.Request(BudgetDimensions{Iterations: true}, "meaningful partial progress")
	if err != nil {
		t.Fatal(err)
	}
	if ok, err := CommitBudgetPause(ctx, store.(conversation.SafePauseStore), "parent", "task", nil, []byte("checkpoint"), ledger, json.RawMessage(`{"Text":"partial evidence"}`)); !ok || err != nil {
		t.Fatal(ok, err)
	}
	return req.ID
}

func TestManagerStopRecoveredBudgetPause(t *testing.T) {
	for _, state := range []string{"pending", "claimed", "racing"} {
		t.Run(state, func(t *testing.T) {
			ctx := t.Context()
			path := filepath.Join(t.TempDir(), "tasks.db")
			store, err := conversation.Open(path)
			if err != nil {
				t.Fatal(err)
			}
			if err := store.(conversation.TaskStore).InitTasks(ctx); err != nil {
				t.Fatal(err)
			}
			req := pausedTask(t, ctx, store)
			store.Close()
			store, err = conversation.Open(path)
			if err != nil {
				t.Fatal(err)
			}
			defer store.Close()
			var executions, notifications atomic.Int32
			manager, err := New(store.(conversation.TaskStore), func(context.Context, dispatch.Spec) (dispatch.Result, error) {
				executions.Add(1)
				return dispatch.Result{}, nil
			}, func(parent string) { notifications.Add(1) })
			if err != nil {
				t.Fatal(err)
			}
			defer manager.Close(context.Background())
			if state == "claimed" {
				if _, _, ok, err := ClaimBudgetPause(ctx, store.(conversation.SafePauseStore), "parent", "task", req); !ok || err != nil {
					t.Fatal(ok, err)
				}
			}
			if _, err := manager.Stop(ctx, "foreign", "task"); !errors.Is(err, conversation.ErrTaskNotFound) {
				t.Fatalf("foreign stop: %v", err)
			}
			var wg sync.WaitGroup
			if state == "racing" {
				wg.Add(1)
				go func() {
					defer wg.Done()
					// A claim may win its CAS but cannot undo a durable stop.
					_, _, _, _ = ClaimBudgetPause(ctx, store.(conversation.SafePauseStore), "parent", "task", req)
				}()
			}
			for range 12 {
				wg.Add(1)
				go func() {
					defer wg.Done()
					if _, err := manager.Stop(ctx, "parent", "task"); err != nil {
						t.Error(err)
					}
				}()
			}
			wg.Wait()
			record, err := manager.Wait(ctx, "parent", "task")
			if err != nil || record.Status != "stopped" || string(record.ResultJSON) != `{"Text":"partial evidence"}` || !record.NotificationPending {
				t.Fatalf("%+v %v", record, err)
			}
			if _, _, ok, _ := ClaimBudgetPause(ctx, store.(conversation.SafePauseStore), "parent", "task", req); ok {
				t.Fatal("stopped pause claimed")
			}
			if executions.Load() != 0 || notifications.Load() != 1 {
				t.Fatalf("executions=%d notifications=%d", executions.Load(), notifications.Load())
			}
		})
	}
}

func TestManagerStopPauseRequiresCurrentOwnership(t *testing.T) {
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
	req := pausedTask(t, ownedCtx, store)
	admission := broker.NewAdmission("host")
	identity := broker.Owner{Conversation: "parent", Host: "host", Epoch: owner.Epoch()}
	if err := admission.RegisterOwner(identity); err != nil {
		t.Fatal(err)
	}
	var allowed atomic.Bool
	var notified atomic.Int32
	manager, err := NewPreparedOwnedCompletion(store.(conversation.TaskStore), func(context.Context, dispatch.Spec) (dispatch.Result, error) {
		t.Error("unexpected replay")
		return dispatch.Result{}, nil
	}, func(ctx context.Context, got broker.Owner, parent string) error {
		if got != identity || parent != "parent" {
			t.Error("wrong completion authority")
		}
		notified.Add(1)
		return nil
	}, admission, func(context.Context, string) (*conversation.Ownership, error) {
		if !allowed.Load() {
			return nil, errors.New("ownership unavailable")
		}
		return owner, nil
	})
	if err != nil {
		t.Fatal(err)
	}
	defer manager.Close(context.Background())
	if _, err := manager.Stop(ctx, "parent", "task"); err == nil {
		t.Fatal("stopped without current ownership")
	}
	if _, err := store.(conversation.SafePauseStore).LoadSafePause(ctx, "parent", "task"); err != nil {
		t.Fatal(err)
	}
	allowed.Store(true)
	// A prior internal claim is not cancellation authority; the manager must
	// still resolve the live host owner before it can stop this orphaned claim.
	if _, _, ok, err := ClaimBudgetPause(ownedCtx, store.(conversation.SafePauseStore), "parent", "task", req); !ok || err != nil {
		t.Fatal(ok, err)
	}
	record, err := manager.Stop(ctx, "parent", "task")
	if err != nil || record.Status != "stopped" || notified.Load() != 1 {
		t.Fatalf("%+v %v notifications=%d", record, err, notified.Load())
	}
}

// A recovered stop has no execution goroutine, but its ownership-bound
// completion bridge must still drain before host shutdown releases the store.
func TestManagerStopPauseCloseDrainsCompletion(t *testing.T) {
	ctx := t.Context()
	store, err := conversation.Open(filepath.Join(t.TempDir(), "tasks.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer store.Close()
	if err := store.(conversation.TaskStore).InitTasks(ctx); err != nil {
		t.Fatal(err)
	}
	pausedTask(t, ctx, store)
	entered, release := make(chan struct{}), make(chan struct{})
	var once sync.Once
	unblock := func() { once.Do(func() { close(release) }) }
	defer unblock()
	manager, err := New(store.(conversation.TaskStore), func(context.Context, dispatch.Spec) (dispatch.Result, error) {
		t.Error("unexpected replay")
		return dispatch.Result{}, nil
	}, func(string) { close(entered); <-release })
	if err != nil {
		t.Fatal(err)
	}
	stopped := make(chan error, 1)
	go func() { _, err := manager.Stop(ctx, "parent", "task"); stopped <- err }()
	select {
	case <-entered:
	case <-ctx.Done():
		t.Fatal(ctx.Err())
	}
	closing, cancel := context.WithTimeout(ctx, 20*time.Millisecond)
	defer cancel()
	if err := manager.Close(closing); !errors.Is(err, context.DeadlineExceeded) {
		t.Errorf("Close did not wait for completion bridge: %v", err)
	}
	unblock()
	if err := <-stopped; err != nil {
		t.Fatal(err)
	}
	if err := manager.Close(ctx); err != nil {
		t.Fatal(err)
	}
}
