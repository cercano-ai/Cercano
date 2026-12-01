package server

import (
	"context"
	"errors"
	"testing"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	persistsvc "cercano/source/server/internal/hostsvc/persistence"
	"cercano/source/server/internal/recap"
)

// This test uses the owned adapter, disposable SQLite, and loopback terminal
// release/resume. Faults are injected at the producer's store boundary.
func TestOwnedRecapInitialReadRelease(t *testing.T) {
	lostAck := errors.New("injected lost write acknowledgement")
	for _, tc := range []struct {
		name, read, write string
		independent       bool
		wantRecap         string
		wantCalls         int
		wantErr           error
		wantCause         broker.FailureCause
	}{
		{name: "get", read: "info", wantErr: phase1ReadErr},
		{name: "get-turns", read: "turns", wantErr: phase1ReadErr},
		{name: "read-with-independent-uncertainty", read: "turns", independent: true, wantErr: phase1ReadErr, wantCause: broker.CauseTurnWrite},
		{name: "recap-lost-ack", write: "recap", wantRecap: "new recap", wantCalls: 1, wantErr: lostAck, wantCause: broker.CauseExecution},
		{name: "title-lost-ack-canceled", write: "title", wantRecap: "new recap", wantCalls: 2, wantErr: context.Canceled, wantCause: broker.CauseExecution},
	} {
		t.Run(tc.name, func(t *testing.T) {
			h := newPhase1CloseHarness(t)
			st := h.a.coexistence.store
			if err := st.Append(h.stale, conversation.Turn{ConversationID: h.old.Conversation, Role: "user", Content: "seed"}); err != nil {
				t.Fatal(err)
			}
			before, err := st.Get(h.ctx, h.old.Conversation)
			if err != nil {
				t.Fatal(err)
			}
			cleanup := make(chan struct{})
			h.a.coexistence.options.Cleanup = func(context.Context, broker.Owner) error {
				close(cleanup)
				return nil
			}
			h.serve(t)
			proceed, finish := phase1Barrier()
			entered := make(chan struct{})
			fault := &ownedRecapFaultStore{Store: st, read: tc.read, write: tc.write, writeErr: tc.wantErr, entered: entered, proceed: proceed}
			if tc.independent {
				fault.independent = lostAck
			}
			calls := 0
			g := recap.New(fault, func(context.Context, string) (string, error) {
				calls++
				if calls == 1 {
					return "new recap", nil
				}
				return "new title", nil
			}, 0, 10)
			defer func() {
				finish()
				_ = g.Close(context.Background())
			}()
			work, err := persistsvc.ScheduleOwnedRecap(h.ctx, g, h.old, h.a.BeginRetainedWork)
			if err != nil {
				t.Fatal(err)
			}
			phase1Wait(t, h.ctx, entered, "recap fault boundary")
			h.closeTerminal(t)
			h.durable(t, "owned", h.old.Host, h.old.Epoch)
			pending := h.a.coexistence.admission.Snapshot(h.old)
			if !pending.Draining || pending.UnresolvedWork != 0 || len(pending.Tickets) != 1 || pending.Tickets[0].OriginalOwner != h.old {
				t.Fatalf("pending exact recap work: %+v", pending)
			}
			finish()
			phase1Wait(t, h.ctx, work.Done, "recap join")
			if !errors.Is(work.Err, tc.wantErr) || work.Warning != nil || calls != tc.wantCalls {
				t.Fatalf("diagnostic=%v warning=%v calls=%d", work.Err, work.Warning, calls)
			}
			if tc.independent && !errors.Is(work.JoinErr, lostAck) {
				t.Fatalf("independent uncertainty lost: %v", work.JoinErr)
			}
			info, err := h.b.coexistence.store.Get(h.ctx, h.old.Conversation)
			wantTitle := before.Title
			if tc.write == "title" {
				wantTitle = "new title"
			}
			if err != nil || info.Recap != tc.wantRecap || info.Title != wantTitle {
				t.Fatalf("durable recap=%q title=%q err=%v", info.Recap, info.Title, err)
			}
			if tc.independent {
				turns, err := h.b.coexistence.store.GetTurns(h.ctx, h.old.Conversation)
				if err != nil || len(turns) != 2 || turns[1].Content != "independent write" {
					t.Fatalf("independent durable write: %v %v", turns, err)
				}
			}
			if tc.wantCause != "" {
				snap := h.a.coexistence.admission.Snapshot(h.old)
				if !errors.Is(work.JoinErr, tc.wantErr) || !errors.Is(work.JoinErr, broker.ErrAdmissionBusy) || !snap.Draining || snap.UnresolvedWork != 1 || len(snap.Tickets) != 1 || snap.Tickets[0].OriginalOwner != h.old || snap.Tickets[0].FirstUnresolvedReason != tc.wantCause {
					t.Fatalf("uncertainty must retain exact owner: %v %+v", work.JoinErr, snap)
				}
				h.resume(t, true)
				return
			}
			if work.JoinErr != nil {
				t.Fatalf("joined pre-write failure blocked release: %v", work.JoinErr)
			}
			phase1Wait(t, h.ctx, cleanup, "release cleanup")
			// Synchronize with the end of commitRelinquishLocked before reopening.
			h.a.coexistence.mu.Lock()
			snap := h.a.coexistence.admission.Snapshot(h.old)
			h.a.coexistence.mu.Unlock()
			if snap.Retained || len(snap.Tickets) != 0 || snap.HostWork[broker.PersistenceWork] != 0 {
				t.Fatalf("old owner did not drain: %+v", snap)
			}
			h.durable(t, "released", h.old.Host, h.old.Epoch)
			h.resume(t, false) // Checks fresh exact epoch, old-write fence and fresh write.
		})
	}
}

type ownedRecapFaultStore struct {
	conversation.Store
	read, write           string
	independent, writeErr error
	entered               chan<- struct{}
	proceed               <-chan struct{}
}

func (s *ownedRecapFaultStore) wait(ctx context.Context) error {
	close(s.entered)
	select {
	case <-s.proceed:
		return nil
	case <-ctx.Done():
		return ctx.Err()
	}
}

func (s *ownedRecapFaultStore) Get(ctx context.Context, id string) (conversation.Info, error) {
	if s.read == "info" {
		if err := s.wait(ctx); err != nil {
			return conversation.Info{}, err
		}
		return conversation.Info{}, phase1ReadErr
	}
	return s.Store.Get(ctx, id)
}

func (s *ownedRecapFaultStore) GetTurns(ctx context.Context, id string) ([]conversation.Turn, error) {
	if s.read == "turns" {
		if err := s.wait(ctx); err != nil {
			return nil, err
		}
		if s.independent != nil {
			if err := s.Store.Append(ctx, conversation.Turn{ConversationID: id, Role: "assistant", Content: "independent write"}); err != nil {
				return nil, err
			}
			persistsvc.ReportWriteFailure(ctx, s.independent, broker.CauseTurnWrite)
		}
		return nil, phase1ReadErr
	}
	return s.Store.GetTurns(ctx, id)
}

func (s *ownedRecapFaultStore) UpdateRecap(ctx context.Context, id, value string) error {
	if err := s.Store.UpdateRecap(ctx, id, value); err != nil || s.write != "recap" {
		return err
	}
	if err := s.wait(ctx); err != nil {
		return err
	}
	return s.writeErr
}

func (s *ownedRecapFaultStore) SetGeneratedTitle(ctx context.Context, id, value string) error {
	if err := s.Store.SetGeneratedTitle(ctx, id, value); err != nil || s.write != "title" {
		return err
	}
	if err := s.wait(ctx); err != nil {
		return err
	}
	return s.writeErr
}
