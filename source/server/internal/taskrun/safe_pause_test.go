package taskrun

import (
	"bytes"
	"cercano/source/server/internal/conversation"
	"encoding/json"
	"errors"
	"path/filepath"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

func TestBudgetPauseDurableSingleOwner(t *testing.T) {
	ctx := t.Context()
	path := filepath.Join(t.TempDir(), "pause.db")
	s, err := conversation.Open(path)
	if err != nil {
		t.Fatal(err)
	}
	tasks := s.(conversation.TaskStore)
	if err = tasks.InitTasks(ctx); err != nil {
		t.Fatal(err)
	}
	now := time.Now()
	if err = tasks.InsertTask(ctx, conversation.TaskRecord{ID: "id", ParentID: "parent", Status: "accepted", CreatedAt: now, UpdatedAt: now}); err != nil {
		t.Fatal(err)
	}
	if err = tasks.StartTask(ctx, "parent", "id"); err != nil {
		t.Fatal(err)
	}
	b := testLedger(t)
	if err = b.Charge(BudgetUsage{10, 100}); err != nil {
		t.Fatal(err)
	}
	request, err := b.Request(BudgetDimensions{true, true}, "retained progress")
	if err != nil {
		t.Fatal(err)
	}
	cp := []byte("codec output")
	partial := json.RawMessage(`{"Text":"partial"}`)
	ok, err := CommitBudgetPause(ctx, s.(conversation.SafePauseStore), "parent", "id", nil, cp, b, partial)
	if !ok || err != nil {
		t.Fatal(ok, err)
	}
	s.Close()
	s, err = conversation.Open(path)
	if err != nil {
		t.Fatal(err)
	}
	defer s.Close()
	tasks = s.(conversation.TaskStore)
	if err = tasks.InitTasks(ctx); err != nil {
		t.Fatal(err)
	}
	if err = tasks.ReconcileTasks(ctx); err != nil {
		t.Fatal(err)
	}
	var winners atomic.Int32
	var wg sync.WaitGroup
	var winner SafePause
	var owned json.RawMessage
	for i := 0; i < 24; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			p, raw, ok, _ := ClaimBudgetPause(ctx, s.(conversation.SafePauseStore), "parent", "id", request.ID)
			if ok {
				winners.Add(1)
				winner = p
				owned = raw
			}
		}()
	}
	wg.Wait()
	if winners.Load() != 1 || winner.Ledger.Usage != b.Usage || winner.Ledger.Allowed != (BudgetAllowance{20, 200}) || string(winner.Checkpoint) != string(cp) || winner.Ledger.Pending != nil || winner.Owner == "" {
		t.Fatalf("ownership/accounting: %d %+v", winners.Load(), winner)
	}
	// Same task pauses again under the claim token; cumulative usage is retained.
	b = winner.Ledger
	if err = b.Charge(BudgetUsage{3, 25}); err != nil {
		t.Fatal(err)
	}
	if _, err = b.Request(BudgetDimensions{true, true}, "additional progress"); err != nil {
		t.Fatal(err)
	}
	if ok, err = CommitBudgetPause(ctx, s.(conversation.SafePauseStore), "parent", "id", owned, cp, b, partial); !ok || err != nil {
		t.Fatal(ok, err)
	}
	raw, err := s.(conversation.SafePauseStore).LoadSafePause(ctx, "parent", "id")
	if err != nil {
		t.Fatal(err)
	}
	p, err := DecodeSafePause(raw)
	if err != nil || p.Ledger.Usage != (BudgetUsage{13, 125}) {
		t.Fatal(p, err)
	}
	// A delayed duplicate from the previous pause must not acquire the new
	// checkpoint, even though the ledger retains an idempotent decision receipt.
	if _, checkpoint, claimed, err := ClaimBudgetPause(ctx, s.(conversation.SafePauseStore), "parent", "id", request.ID); !errors.Is(err, ErrBudgetRequest) || claimed || len(checkpoint) != 0 {
		t.Fatalf("stale approval claimed next pause: claimed=%v checkpoint=%s err=%v", claimed, checkpoint, err)
	}
	after, err := s.(conversation.SafePauseStore).LoadSafePause(ctx, "parent", "id")
	if err != nil || !bytes.Equal(raw, after) {
		t.Fatalf("stale approval changed durable pause: %s err=%v", after, err)
	}
	if next, _, claimed, err := ClaimBudgetPause(ctx, s.(conversation.SafePauseStore), "parent", "id", p.Ledger.Pending.ID); err != nil || !claimed || next.Ledger.Pending != nil || next.Ledger.Allowed != (BudgetAllowance{30, 300}) {
		t.Fatalf("current approval failed: claimed=%v pause=%+v err=%v", claimed, next, err)
	}
	for _, bad := range []json.RawMessage{[]byte(`{`), []byte(`{"version":2}`)} {
		if _, err = DecodeSafePause(bad); err == nil {
			t.Fatal("invalid envelope accepted")
		}
	}
}
