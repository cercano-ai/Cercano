package broker

import (
	"context"
	"errors"
	"sync"
	"testing"
	"time"
)

type begunTurn struct {
	ctx     context.Context
	gen     uint64
	release func()
}

func beginAsync(b *Broker, ctx context.Context, conv string) <-chan begunTurn {
	out := make(chan begunTurn, 1)
	go func() {
		ctx, gen, release := b.BeginTurn(ctx, conv)
		out <- begunTurn{ctx, gen, release}
	}()
	return out
}

func waitStale(t *testing.T, b *Broker, conv string, gen uint64) {
	t.Helper()
	for deadline := time.Now().Add(5 * time.Second); b.IsCurrent(conv, gen); {
		if time.Now().After(deadline) {
			t.Fatalf("generation %d was never replaced", gen)
		}
		time.Sleep(time.Millisecond)
	}
}

func mustBegin(t *testing.T, ch <-chan begunTurn) begunTurn {
	t.Helper()
	select {
	case turn := <-ch:
		return turn
	case <-time.After(5 * time.Second):
		t.Fatal("BeginTurn did not return")
		return begunTurn{}
	}
}

func mustBlock(t *testing.T, ch <-chan begunTurn) {
	t.Helper()
	select {
	case <-ch:
		t.Fatal("BeginTurn returned before an earlier save finished")
	case <-time.After(50 * time.Millisecond):
	}
}

// Several replacements arrive while a save is pending, one already canceled.
// The canceled one is refused without waiting, the live one waits for the save,
// the old turn is canceled at once, and only the newest may save afterwards.
func TestBeginWriteOrdersConcurrentReplacements(t *testing.T) {
	b := New()
	ctx1, gen1, release1 := b.BeginTurn(context.Background(), "c")
	defer release1()
	done, ok := b.BeginWrite("c", gen1)
	if !ok {
		t.Fatal("live save refused")
	}

	canceled, cancel := context.WithCancel(context.Background())
	cancel()
	turn2 := mustBegin(t, beginAsync(b, canceled, "c"))
	defer turn2.release()
	if !errors.Is(context.Cause(turn2.ctx), ErrSaveOutstanding) {
		t.Errorf("canceled replacement cause = %v", context.Cause(turn2.ctx))
	}
	waitStale(t, b, "c", gen1)
	if ctx1.Err() == nil {
		t.Error("replaced turn was not canceled while its save was pending")
	}
	third := beginAsync(b, context.Background(), "c")
	waitStale(t, b, "c", gen1+1)

	mustBlock(t, third)
	if _, ok := b.BeginWrite("c", gen1); ok {
		t.Error("replaced turn admitted another save")
	}
	// The pending save must not stall other conversations.
	mustBegin(t, beginAsync(b, context.Background(), "other")).release()

	done()
	turn3 := mustBegin(t, third)
	defer turn3.release()
	if _, ok := b.BeginWrite("c", turn2.gen); ok {
		t.Error("refused replacement admitted a save")
	}
	if turn2.ctx.Err() == nil || turn3.ctx.Err() != nil {
		t.Errorf("waiter contexts: second %v, third %v", turn2.ctx.Err(), turn3.ctx.Err())
	}
	done, ok = b.BeginWrite("c", turn3.gen)
	if !ok {
		t.Fatal("newest turn's save refused")
	}
	done()
}

// CancelTurn does not wait itself, but the next turn still must, including an
// idle-only one that sees no active handle.
func TestBeginWriteOutlivesCancelTurn(t *testing.T) {
	b := New()
	_, gen, release := b.BeginTurn(context.Background(), "c")
	defer release()
	done, ok := b.BeginWrite("c", gen)
	if !ok {
		t.Fatal("live save refused")
	}
	b.CancelTurn("c")
	if _, ok := b.BeginWrite("c", gen); ok {
		t.Error("canceled turn admitted another save")
	}
	next := make(chan begunTurn, 1)
	go func() {
		ctx, gen, release, _ := b.TryBeginTurn(context.Background(), "c")
		next <- begunTurn{ctx, gen, release}
	}()
	mustBlock(t, next)
	done()
	if turn := mustBegin(t, next); turn.release == nil {
		t.Error("idle turn refused")
	} else {
		turn.release()
	}
}

// Stress: admitted saves never overlap a later turn's and never go backwards.
func TestBeginWriteStress(t *testing.T) {
	b := New()
	var mu sync.Mutex
	var last uint64
	var wg sync.WaitGroup
	for range 64 {
		wg.Go(func() {
			_, gen, release := b.BeginTurn(context.Background(), "c")
			defer release()
			for range 8 {
				done, ok := b.BeginWrite("c", gen)
				if !ok {
					return
				}
				time.Sleep(10 * time.Microsecond)
				mu.Lock()
				if gen < last {
					t.Errorf("save for generation %d followed generation %d", gen, last)
				}
				last = gen
				mu.Unlock()
				done()
			}
		})
	}
	wg.Wait()
	b.mu.Lock()
	defer b.mu.Unlock()
	if n := len(b.convs["c"].writes); n != 0 {
		t.Errorf("%d saves still registered", n)
	}
}
