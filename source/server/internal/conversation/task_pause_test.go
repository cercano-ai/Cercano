package conversation

import (
	"encoding/json"
	"path/filepath"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

func TestSafePauseAtomicReopenClaimCrash(t *testing.T) {
	ctx := t.Context()
	path := filepath.Join(t.TempDir(), "pause.db")
	s, err := openTaskStore(path)
	if err != nil {
		t.Fatal(err)
	}
	if err = s.InitTasks(ctx); err != nil {
		t.Fatal(err)
	}
	now := time.Now()
	task := TaskRecord{ID: "id", ParentID: "parent", Status: "accepted", CreatedAt: now, UpdatedAt: now}
	if err = s.InsertTask(ctx, task); err != nil {
		t.Fatal(err)
	}
	if err = s.StartTask(ctx, "parent", "id"); err != nil {
		t.Fatal(err)
	}
	p := s.(SafePauseStore)
	raw := json.RawMessage(`{"checkpoint":"exact","ledger":{"pending":"1","spent":12}}`)
	partial := json.RawMessage(`{"Text":"retained"}`)
	if ok, err := p.CommitSafePause(ctx, "parent", "id", nil, raw, json.RawMessage(`bad`)); err == nil || ok {
		t.Fatal("accepted invalid partial")
	}
	got, _ := s.GetTask(ctx, "parent", "id")
	if got.Status != "running" {
		t.Fatal("non-atomic failed commit")
	}
	if ok, err := p.CommitSafePause(ctx, "parent", "id", nil, raw, partial); !ok || err != nil {
		t.Fatal(ok, err)
	}
	s.Close()
	s, err = openTaskStore(path)
	if err != nil {
		t.Fatal(err)
	}
	defer s.Close()
	if err = s.InitTasks(ctx); err != nil {
		t.Fatal(err)
	}
	if err = s.ReconcileTasks(ctx); err != nil {
		t.Fatal(err)
	}
	p = s.(SafePauseStore)
	saved, err := p.LoadSafePause(ctx, "parent", "id")
	if err != nil || string(saved) != string(raw) {
		t.Fatal(string(saved), err)
	}
	got, _ = s.GetTask(ctx, "parent", "id")
	if got.Status != "safe_paused" || string(got.ResultJSON) != string(partial) {
		t.Fatalf("lost pause: %+v", got)
	}
	var winners atomic.Int32
	var wg sync.WaitGroup
	for i := 0; i < 24; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			ok, err := p.ClaimSafePause(ctx, "parent", "id", raw, json.RawMessage(`{"owner":"unique"}`))
			if err != nil {
				t.Error(err)
			}
			if ok {
				winners.Add(1)
			}
		}()
	}
	wg.Wait()
	if winners.Load() != 1 {
		t.Fatal("claim winners", winners.Load())
	}
	// Ambiguous crash: claimed work is interrupted, never restored/replayed.
	if err = s.ReconcileTasks(ctx); err != nil {
		t.Fatal(err)
	}
	got, _ = s.GetTask(ctx, "parent", "id")
	if got.Status != "interrupted" || string(got.ResultJSON) != string(partial) {
		t.Fatalf("crash: %+v", got)
	}
	if ok, err := p.ClaimSafePause(ctx, "parent", "id", raw, raw); ok || err != nil {
		t.Fatal("replayed claim", ok, err)
	}
}
func TestSafePauseStopVsClaim(t *testing.T) {
	for i := 0; i < 30; i++ {
		s, err := openTaskStore(filepath.Join(t.TempDir(), "pause.db"))
		if err != nil {
			t.Fatal(err)
		}
		ctx := t.Context()
		if err = s.InitTasks(ctx); err != nil {
			t.Fatal(err)
		}
		now := time.Now()
		task := TaskRecord{ID: "id", ParentID: "parent", Status: "accepted", CreatedAt: now, UpdatedAt: now}
		if err = s.InsertTask(ctx, task); err != nil {
			t.Fatal(err)
		}
		if err = s.StartTask(ctx, "parent", "id"); err != nil {
			t.Fatal(err)
		}
		p := s.(SafePauseStore)
		raw := json.RawMessage(`{"pending":"1"}`)
		if ok, err := p.CommitSafePause(ctx, "parent", "id", nil, raw, json.RawMessage(`{"partial":"retained"}`)); !ok || err != nil {
			t.Fatal(ok, err)
		}
		var wg sync.WaitGroup
		wg.Add(2)
		go func() {
			defer wg.Done()
			_, err := p.ClaimSafePause(ctx, "parent", "id", raw, json.RawMessage(`{"claimed":true}`))
			if err != nil {
				t.Error(err)
			}
		}()
		go func() {
			defer wg.Done()
			task.Status = "stopped"
			ok, err := s.FinishTask(ctx, task)
			if !ok || err != nil {
				t.Error(ok, err)
			}
		}()
		wg.Wait()
		got, err := s.GetTask(ctx, "parent", "id")
		if err != nil || got.Status != "stopped" || string(got.ResultJSON) != `{"partial":"retained"}` {
			t.Fatal(got, err)
		}
		if ok, err := p.CommitSafePause(ctx, "parent", "id", json.RawMessage(`{"claimed":true}`), raw, json.RawMessage(`{}`)); ok || err != nil {
			t.Fatal("resurrected stopped", ok, err)
		}
		if _, err := p.LoadSafePause(ctx, "parent", "id"); err == nil {
			t.Fatal("stopped request accessible")
		}
		s.Close()
	}
}
