package broker

import (
	"context"
	"errors"
	"testing"
	"testing/synctest"
	"time"
)

// stuckSave admits a save whose storage call ignores its own deadline. It
// returns only when unblock is called; saved closes once it is unregistered.
func stuckSave(t *testing.T, b *Broker, conv string, gen uint64) (unblock func(), saved <-chan struct{}) {
	t.Helper()
	done, ok := b.BeginWrite(conv, gen)
	if !ok {
		t.Fatal("live save refused")
	}
	gate, finished := make(chan struct{}), make(chan struct{})
	go func() {
		defer close(finished)
		defer done()
		_, cancel := context.WithTimeout(context.Background(), 10*time.Second)
		defer cancel()
		<-gate // deliberately not selecting on the deadline
	}()
	return func() { close(gate) }, finished
}

// returned reports whether BeginTurn has returned once every goroutine is idle.
func returned(ch <-chan begunTurn) (begunTurn, bool) {
	synctest.Wait()
	select {
	case turn := <-ch:
		return turn, true
	default:
		return begunTurn{}, false
	}
}

func TestBeginTurnBoundsWaitForStuckSave(t *testing.T) {
	for _, tc := range []struct {
		name string
		end  func(b *Broker, cancel context.CancelFunc) // nil waits out the budget
	}{
		{name: "budget"},
		{name: "canceled", end: func(_ *Broker, cancel context.CancelFunc) { cancel() }},
		{name: "turn-canceled", end: func(b *Broker, _ context.CancelFunc) { b.CancelTurn("c") }},
	} {
		t.Run(tc.name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				b := New()
				_, gen, release := b.BeginTurn(t.Context(), "c")
				defer release()
				unblock, saved := stuckSave(t, b, "c", gen)

				ctx, cancel := context.WithCancel(t.Context())
				defer cancel()
				next := beginAsync(b, ctx, "c")
				time.Sleep(10*time.Second - time.Nanosecond)
				if _, ok := returned(next); ok {
					t.Fatal("successor did not wait for the earlier save")
				}
				if tc.end != nil {
					tc.end(b, cancel)
				} else {
					time.Sleep(time.Nanosecond)
				}
				turn, ok := returned(next)
				if !ok {
					t.Error("successor is still waiting for a save that ignores its deadline")
					unblock()
					turn = <-next
					turn.release()
					return
				}
				if turn.ctx.Err() == nil {
					t.Error("successor may run while the earlier save is outstanding")
				}
				if _, ok := b.BeginWrite("c", turn.gen); ok {
					t.Error("successor may save ahead of the earlier save")
				}
				if !errors.Is(context.Cause(turn.ctx), ErrSaveOutstanding) {
					t.Errorf("refusal cause = %v", context.Cause(turn.ctx))
				}
				turn.release()
				if b.HasActiveTurn("c") {
					t.Error("refused turn still holds the conversation")
				}

				// Refusal must not forget the save: a background claim is denied
				// after its own wait, and a later turn still waits its turn.
				if _, _, _, ok := b.TryBeginTurn(t.Context(), "c"); ok {
					t.Error("background claim granted while the earlier save is outstanding")
				}
				if b.HasActiveTurn("c") {
					t.Error("denied claim still holds the conversation")
				}
				retry := beginAsync(b, t.Context(), "c")
				if _, ok := returned(retry); ok {
					t.Fatal("retry did not wait for the earlier save")
				}
				unblock()
				<-saved
				last := <-retry
				defer last.release()
				done, ok := b.BeginWrite("c", last.gen)
				if !ok || last.ctx.Err() != nil {
					t.Fatalf("retry unusable after the save finished: %v", last.ctx.Err())
				}
				done()
			})
		})
	}
}
