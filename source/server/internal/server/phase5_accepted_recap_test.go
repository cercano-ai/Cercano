package server

import (
	"context"
	"testing"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/compactiongen"
	"cercano/source/server/internal/conversation"
	persistsvc "cercano/source/server/internal/hostsvc/persistence"
	"cercano/source/server/internal/recap"
)

type acceptedRecapStore struct {
	conversation.Store
	callbackLost, titleLost bool
	entered                 chan struct{}
	proceed                 <-chan struct{}
}

func (s acceptedRecapStore) UpdateRecapResult(ctx context.Context, id, text string) conversation.StorageResult {
	return s.Store.(interface {
		UpdateRecapResult(context.Context, string, string) conversation.StorageResult
	}).UpdateRecapResult(ctx, id, text)
}
func (s acceptedRecapStore) SetGeneratedTitle(ctx context.Context, id, text string) error {
	return s.SetGeneratedTitleResult(ctx, id, text).Err
}
func (s acceptedRecapStore) SetGeneratedTitleResult(ctx context.Context, id, text string) conversation.StorageResult {
	r := s.Store.(interface {
		SetGeneratedTitleResult(context.Context, string, string) conversation.StorageResult
	}).SetGeneratedTitleResult(ctx, id, text)
	if r.Err != nil {
		return r
	}
	// Report after title entry but before terminal close.
	if s.callbackLost {
		if err := s.Store.Append(ctx, conversation.Turn{ConversationID: id, Role: "assistant", Content: "callback"}); err != nil {
			return conversation.NewStorageResult(conversation.OutcomeUnknown, err)
		}
		persistsvc.ReportWriteFailure(ctx, context.Canceled, broker.CauseTurnWrite)
	}
	if s.titleLost {
		r = conversation.NewStorageResult(conversation.OutcomeUnknown, context.Canceled)
	}
	close(s.entered)
	<-s.proceed
	return r
}
func TestPhase5InstalledAcceptedRecap(t *testing.T) {
	for _, mode := range []string{"clean", "callback-only", "title-only", "two-unknown"} {
		t.Run(mode, func(t *testing.T) {
			h := newPhase1CloseHarness(t)
			st := h.a.coexistence.store
			id := h.old.Conversation
			if err := st.Append(h.stale, conversation.Turn{ConversationID: id, Role: "user", Content: "seed"}); err != nil {
				t.Fatal(err)
			}
			ag := agent.NewAgent(nil, nil, agent.WithPersistentStore(st))
			h.a.agent = ag
			h.a.persistSvc = persistsvc.New(ag, nil, nil, nil, nil, nil, nil, nil)
			cleanup := make(chan struct{})
			h.a.coexistence.options.Cleanup = func(context.Context, broker.Owner) error { close(cleanup); return nil }
			entered := make(chan struct{})
			proceed, finish := phase1Barrier()
			h.a.installPreparedScheduling(ag, func(st conversation.Store) (*recap.Generator, *compactiongen.Generator) {
				return recap.New(acceptedRecapStore{Store: st, callbackLost: mode == "callback-only" || mode == "two-unknown", titleLost: mode == "title-only" || mode == "two-unknown", entered: entered, proceed: proceed}, func(context.Context, string) (string, error) { return "saved", nil }, 0, 10), nil
			})
			h.serve(t)
			defer func() { finish(); h.a.preparedScheduling.close() }()
			ctx := WithPreparedTaskOwnership(h.ctx, h.old, h.a.coexistence.owners[id])
			if err := ag.ScheduleRecapContext(ctx, id); err != nil {
				t.Fatal(err)
			}
			phase1Wait(t, h.ctx, entered, "title callback")
			h.closeTerminal(t)
			h.durable(t, "owned", h.old.Host, h.old.Epoch)
			finish()
			h.a.preparedScheduling.close()
			info, err := h.b.coexistence.store.Get(h.ctx, id)
			if err != nil || info.Recap != "saved" || info.Title != "saved" {
				t.Fatalf("durable output %+v %v", info, err)
			}
			if mode == "clean" {
				phase1Wait(t, h.ctx, cleanup, "cleanup")
				h.a.coexistence.mu.Lock()
				h.a.coexistence.mu.Unlock()
				h.durable(t, "released", h.old.Host, h.old.Epoch)
				h.resume(t, false)
				return
			}
			turns, err := st.GetTurns(h.ctx, id)
			wantTurns, wantUnknown := 2, 1
			if mode == "title-only" {
				wantTurns = 1
			}
			if mode == "two-unknown" {
				wantUnknown = 2
			}
			if err != nil || len(turns) != wantTurns || (wantTurns == 2 && turns[1].Content != "callback") {
				t.Fatalf("callback append: %+v %v", turns, err)
			}
			snap := h.a.coexistence.admission.Snapshot(h.old)
			if len(snap.Tickets) != 1 || snap.Tickets[0].OriginalOwner != h.old || !snap.Tickets[0].Scope.Sealed || snap.Tickets[0].Scope.UnknownWrites != wantUnknown {
				t.Fatalf("want %d independent unknown writes on sealed exact recap ticket: %+v", wantUnknown, snap.Tickets)
			}
			h.resume(t, true)
		})
	}
}
