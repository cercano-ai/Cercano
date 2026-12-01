package server

import (
	"context"
	"errors"
	"testing"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/compactiongen"
	"cercano/source/server/internal/compactor"
	"cercano/source/server/internal/conversation"
	persistsvc "cercano/source/server/internal/hostsvc/persistence"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/recap"
)

type recapWriteBarrier struct {
	conversation.Store
	entered chan struct{}
	finish  <-chan struct{}
}

func (s recapWriteBarrier) UpdateRecap(ctx context.Context, id, text string) error {
	// Commit on SQLite, then hold and lose the response. The production recap
	// scheduler must retain its accepted job despite the cancellation-shaped error.
	if err := s.Store.UpdateRecap(ctx, id, text); err != nil {
		return err
	}
	close(s.entered)
	<-s.finish
	return context.Canceled
}

func TestPhase4PostAppendRecapRefusal(t *testing.T) {
	for _, mode := range []string{"refused", "independent-unknown", "accepted", "compaction-refused"} {
		t.Run(mode, func(t *testing.T) {
			h := newPhase1CloseHarness(t)
			st := h.a.coexistence.store
			ag := agent.NewAgent(nil, nil, agent.WithPersistentStore(st))
			h.a.agent = ag
			h.a.persistSvc = persistsvc.New(ag, nil, nil, nil, nil, nil, nil, nil)
			cleanup := make(chan struct{})
			h.a.coexistence.options.Cleanup = func(context.Context, broker.Owner) error { close(cleanup); return nil }
			entered := make(chan struct{})
			allowWrite, finishWrite := phase1Barrier()
			h.a.installPreparedScheduling(ag, func(st conversation.Store) (*recap.Generator, *compactiongen.Generator) {
				var rs recap.Store = st
				if mode == "accepted" {
					rs = recapWriteBarrier{Store: st, entered: entered, finish: allowWrite}
				}
				r := recap.New(rs, func(context.Context, string) (string, error) { return "saved recap", nil }, 0, 10)
				if mode != "accepted" {
					r.Fence()
				}
				if mode == "compaction-refused" {
					c := compactiongen.New(st, nil, compactor.Config{}, nil, 0)
					c.Fence()
					return r, c
				}
				return r, nil
			})
			h.serve(t)
			defer func() {
				finishWrite()
				h.a.preparedScheduling.close()
				h.a.coexistence.mu.Lock()
				h.a.coexistence.mu.Unlock()
			}()
			ctx, w, err := h.a.beginForegroundTurn(foregroundBinding(h.ctx, h.old), h.old.Conversation)
			if err != nil {
				t.Fatal(err)
			}
			// Retain the bounded persistence callback even if terminal close cancels
			// the foreground transport. Keep the test deadline for all explicit waits.
			ctx = context.WithoutCancel(ctx)
			if mode != "accepted" && mode != "compaction-refused" {
				h.closeTerminal(t)
			}
			if mode == "independent-unknown" {
				persistsvc.ReportWriteFailure(ctx, errors.New("independent response lost"))
			}
			const reply = "saved assistant reply"
			h.a.persistTurn(ctx, h.old.Conversation, llm.Message{Role: llm.RoleAssistant, Blocks: []llm.Block{{Type: llm.BlockText, Text: reply}}})
			if mode == "accepted" {
				phase1Wait(t, h.ctx, entered, "accepted recap reached writeback")
			}
			// Quit suppresses new compaction. Exercise the independent scheduler
			// refusal while it is still required, then close with the ticket held.
			if mode == "accepted" || mode == "compaction-refused" {
				h.closeTerminal(t)
			}
			gate := w.check()
			w.finish()
			turns, err := h.b.coexistence.store.GetTurns(h.ctx, h.old.Conversation)
			if err != nil || len(turns) != 1 || turns[0].Content != reply || turns[0].Role != "assistant" {
				t.Fatalf("saved reply: %+v %v", turns, err)
			}
			d := w.ticket.Diagnostic()
			if mode == "refused" && d.Scope.PendingHandoffs != 0 {
				// Before the fix, confirm the durable blocked release, not just a
				// response-gate error that might otherwise coexist with release.
				h.resume(t, true)
				t.Fatalf("committed reply blocked by pre-admission recap refusal: gate=%v, scope=%+v", gate, d.Scope)
			}
			wantUnknown, wantPending := 0, 0
			if mode == "independent-unknown" {
				wantUnknown = 1
			}
			if mode == "compaction-refused" {
				wantPending = 1
			}
			if !d.Scope.Sealed || d.Scope.PendingHandoffs != wantPending || d.Scope.UnknownWrites != wantUnknown || (gate != nil) != (wantUnknown+wantPending != 0) {
				t.Fatalf("foreground outcome: gate=%v scope=%+v", gate, d.Scope)
			}
			if mode == "refused" {
				phase1Wait(t, h.ctx, cleanup, "terminal release")
				// Cleanup runs after SQLite release/unlock. Join the lifecycle
				// critical section so the release ticket has completed as well.
				h.a.coexistence.mu.Lock()
				h.a.coexistence.mu.Unlock()
				h.durable(t, "released", h.old.Host, h.old.Epoch)
				h.resume(t, false) // Exercises stale-writer refusal and fresh-owner append.
				turns, err := h.b.coexistence.store.GetTurns(h.ctx, h.old.Conversation)
				if err != nil || len(turns) != 2 || turns[0].Content != reply || turns[0].Role != "assistant" {
					t.Fatalf("reply after resume: %+v %v", turns, err)
				}
				return
			}
			h.resume(t, true)
			if mode == "accepted" {
				finishWrite()
				h.a.preparedScheduling.close()
				snap := h.a.coexistence.admission.Snapshot(h.old)
				if snap.UnresolvedWork != 1 {
					t.Fatalf("accepted recap failure lost: %+v", snap)
				}
				info, err := h.b.coexistence.store.Get(h.ctx, h.old.Conversation)
				if err != nil || info.Recap != "saved recap" {
					t.Fatalf("recap write did not precede response loss: %+v %v", info, err)
				}
				h.resume(t, true)
			}
		})
	}
}
