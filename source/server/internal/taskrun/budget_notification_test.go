package taskrun

import (
	"context"
	"errors"
	"path/filepath"
	"testing"
	"time"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
)

// A scheduling failure after the durable pause must not discard the only
// executor capable of consuming a subsequent parent decision.
func TestBudgetNotificationFailureRetainsContinuation(t *testing.T) {
	ctx := t.Context()
	st, err := conversation.Open(filepath.Join(t.TempDir(), "tasks.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer st.Close()
	ts := st.(conversation.TaskStore)
	if err := ts.InitTasks(ctx); err != nil {
		t.Fatal(err)
	}
	task := conversation.TaskRecord{ID: "task", ParentID: "parent", ChildID: "child", Status: "accepted", CreatedAt: time.Now(), UpdatedAt: time.Now()}
	if err := ts.InsertTask(ctx, task); err != nil {
		t.Fatal(err)
	}
	if err := ts.StartTask(ctx, "parent", "task"); err != nil {
		t.Fatal(err)
	}
	e := &execution{parent: "parent"}
	notified := make(chan struct{})
	release := make(chan struct{})
	m := &Manager{store: ts, active: map[string]*execution{"task": e}, budgetNotify: func(context.Context, broker.Owner, string) error {
		close(notified)
		<-release
		return errors.New("scheduler unavailable")
	}}
	done := make(chan error, 1)
	go func() {
		c, err := m.pauseHandler(task, e)(ctx, dispatch.BudgetPause{OriginalIterations: 10, OriginalTokens: 100, Iterations: 1, Tokens: 10, Early: &dispatch.BudgetEarlyRequest{Iterations: true, Tokens: true, Evidence: "meaningful early progress"}, Checkpoint: []byte("checkpoint")})
		if err == nil && (c.Iterations != 20 || c.Tokens != 200) {
			err = errors.New("allowance changed")
		}
		done <- err
	}()
	<-notified
	r, _ := m.BindBudgetReviewer("parent")
	// Queue the decision before the notifier returns: no sleeps or scheduler race.
	if err := r.Decide(ctx, "task", "budget_1", true); err != nil {
		close(release)
		t.Fatal(err)
	}
	close(release)
	if err := <-done; err != nil {
		t.Fatalf("committed decision lost its executor: %v", err)
	}
}

func TestCanceledPauseCannotClaimRunning(t *testing.T) {
	ctx, cancel := context.WithCancel(t.Context())
	defer cancel()
	st, err := conversation.Open(filepath.Join(t.TempDir(), "tasks.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer st.Close()
	ts := st.(conversation.TaskStore)
	if err := ts.InitTasks(ctx); err != nil {
		t.Fatal(err)
	}
	req := pausedTask(t, ctx, st)
	raw, err := st.(conversation.SafePauseStore).LoadSafePause(ctx, "parent", "task")
	if err != nil {
		t.Fatal(err)
	}
	p, err := DecodeSafePause(raw)
	if err != nil {
		t.Fatal(err)
	}
	e := &execution{parent: "parent", done: make(chan struct{}), extension: &extensionWait{ctx: ctx, ledger: p.Ledger, ready: make(chan extensionDecision, 1)}}
	m := &Manager{store: ts, active: map[string]*execution{"task": e}}
	// Model a waiter admitted before cutover, with both completion branches reserved.
	a := broker.NewAdmission("A")
	o := broker.Owner{Host: "A", Conversation: "parent", Epoch: "1"}
	if err := a.RegisterOwner(o); err != nil {
		t.Fatal(err)
	}
	e.ticket, err = a.AdmitWork(o, broker.TaskAcceptanceWork)
	if err != nil {
		t.Fatal(err)
	}
	if err := m.reserveCompletion(e, "task"); err != nil {
		t.Fatal(err)
	}
	closure, err := a.ForceCloseOwner(o)
	if err != nil {
		t.Fatal(err)
	}
	cancel()
	r, _ := m.BindBudgetReviewer("parent")
	if err := r.Decide(t.Context(), "task", req, true); err == nil {
		t.Fatal("canceled executor claimed running")
	}
	m.finish(ctx, conversation.TaskRecord{ID: "task", ParentID: "parent"}, e, dispatch.Result{}, ctx.Err())
	if status, err := closure.Status(); err != nil || status.Tickets != 0 {
		t.Fatalf("pause retained unused completion branch: %+v %v", status, err)
	}
	if e.persistErr != nil {
		t.Fatalf("cancellation masked by terminal write: %v", e.persistErr)
	}
	record, err := ts.GetTask(t.Context(), "parent", "task")
	if err != nil || record.Status != "safe_paused" {
		t.Fatalf("pause lost: %+v %v", record, err)
	}
	if _, ok := m.active["task"]; ok {
		t.Fatal("dead executor retained")
	}
	if err := r.Decide(t.Context(), "task", req, true); err == nil {
		t.Fatal("dead executor claimed running")
	}
}
