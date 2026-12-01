package taskrun

import (
	"context"
	"errors"
	"path/filepath"
	"testing"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
)

// Keep task data in memory. Only the owner capability uses disposable SQLite.
// A contradictory answer never actually writes the advertised task state;
// normal acceptance uses the in-memory store when testing executor completion.
type typedTaskReplyStore struct {
	*preparedTaskStore
	accept      bool
	insert      conversation.StorageResult
	finish      conversation.StorageResult
	bits        conversation.TaskFinishOutcome
	beforeReply func()
}

func (s typedTaskReplyStore) InsertTaskResult(ctx context.Context, row conversation.TaskRecord) conversation.StorageResult {
	if s.accept {
		if err := s.InsertTask(ctx, row); err != nil {
			return conversation.NewStorageResult(conversation.OutcomeUnknown, err)
		}
		return conversation.NewStorageResult(conversation.OutcomeCommitted, nil)
	}
	s.beforeReply()
	return s.insert
}

func (s typedTaskReplyStore) FinishTaskResult(context.Context, conversation.TaskRecord) (conversation.TaskFinishOutcome, conversation.StorageResult) {
	s.beforeReply()
	return s.bits, s.finish
}

type legacyTaskReplyStore struct {
	*preparedTaskStore
	insertErr error
}

func (s legacyTaskReplyStore) InsertTask(ctx context.Context, t conversation.TaskRecord) error {
	if err := s.preparedTaskStore.InsertTask(ctx, t); err != nil {
		return err
	}
	return s.insertErr
}
func (s legacyTaskReplyStore) FinishTaskWithOutcome(context.Context, conversation.TaskRecord) (conversation.TaskFinishOutcome, error) {
	return conversation.TaskFinishOutcome{Applied: true, AlreadyTerminal: true}, nil
}

func TestContradictoryTaskStorageRetainsObligation(t *testing.T) {
	original := errors.New("custom store error")
	for _, tc := range []struct {
		name     string
		insert   bool
		execute  bool
		legacy   bool
		handoff  bool
		bits     conversation.TaskFinishOutcome
		proof    conversation.MutationEvidence
		storeErr error
	}{
		{name: "legacy-insert-then-error", legacy: true, insert: true, storeErr: original},
		{name: "legacy-both-bits", legacy: true, execute: true},
		{name: "insert-commit-error", insert: true, handoff: true, proof: conversation.OutcomeCommitted, storeErr: original},
		{name: "executor-applied-error", execute: true, handoff: true, bits: conversation.TaskFinishOutcome{Applied: true}, proof: conversation.OutcomeCommitted, storeErr: original},
		{name: "stop-noop-error", handoff: true, bits: conversation.TaskFinishOutcome{AlreadyTerminal: true}, proof: conversation.OutcomeNoOp, storeErr: original},
		{name: "new-insert-no-op", insert: true, proof: conversation.OutcomeNoOp},
		{name: "new-insert-no-op-with-error", insert: true, proof: conversation.OutcomeNoOp, storeErr: original},
		{name: "executor-both-bits-committed", execute: true, bits: conversation.TaskFinishOutcome{Applied: true, AlreadyTerminal: true}, proof: conversation.OutcomeCommitted},
		{name: "neither-bit-committed", proof: conversation.OutcomeCommitted},
		{name: "both-bits-committed", bits: conversation.TaskFinishOutcome{Applied: true, AlreadyTerminal: true}, proof: conversation.OutcomeCommitted},
		{name: "both-bits-committed-with-error", bits: conversation.TaskFinishOutcome{Applied: true, AlreadyTerminal: true}, proof: conversation.OutcomeCommitted, storeErr: original},
		{name: "already-terminal-committed", bits: conversation.TaskFinishOutcome{AlreadyTerminal: true}, proof: conversation.OutcomeCommitted},
		{name: "already-terminal-committed-with-error", bits: conversation.TaskFinishOutcome{AlreadyTerminal: true}, proof: conversation.OutcomeCommitted, storeErr: original},
		{name: "neither-bit-no-op", proof: conversation.OutcomeNoOp},
		{name: "both-bits-no-op", bits: conversation.TaskFinishOutcome{Applied: true, AlreadyTerminal: true}, proof: conversation.OutcomeNoOp},
		{name: "applied-no-op", bits: conversation.TaskFinishOutcome{Applied: true}, proof: conversation.OutcomeNoOp},
		{name: "applied-rolled-back", bits: conversation.TaskFinishOutcome{Applied: true}, proof: conversation.OutcomeRolledBack, storeErr: original},
	} {
		t.Run(tc.name, func(t *testing.T) {
			ctx := deadline(t)
			must := func(err error) {
				t.Helper()
				if err != nil {
					t.Fatal(err)
				}
			}
			path := filepath.Join(t.TempDir(), "owners.db")
			must(conversation.PrepareCoexistence(ctx, path))
			db, err := conversation.OpenCoexistence(ctx, path, conversation.CurrentCoexistenceDeclaration())
			must(err)
			defer db.Close()
			spec := taskSpec()
			cap, err := conversation.AcquireOwnership(ctx, db, spec.ConversationID, "A")
			must(err)
			defer cap.Close()
			owner := broker.Owner{Conversation: spec.ConversationID, Host: "A", Epoch: cap.Epoch()}
			admission := broker.NewAdmission(owner.Host)
			must(admission.RegisterOwner(owner))

			row := conversation.TaskRecord{ID: "recovered", ParentID: owner.Conversation, Status: "accepted"}
			mem := &preparedTaskStore{rows: make(map[string]conversation.TaskRecord)}
			replies := 0
			store := typedTaskReplyStore{
				preparedTaskStore: mem,
				accept:            tc.execute,
				beforeReply: func() {
					replies++
					// Prove this is a registered obligation transitioning from
					// unreported to unknown (or to a separate handoff blocker).
					tickets := admission.Snapshot(owner).Tickets
					if len(tickets) != 1 {
						t.Errorf("at storage boundary: expected one ticket, got %d", len(tickets))
						return
					}
					s := tickets[0].Scope
					wantJoins := 1 // completion handoff
					if tc.insert {
						wantJoins++ // terminal branch not entered yet
					}
					if s.Sealed || s.UnreportedWrites != 1 || s.UnknownWrites != 0 || s.RequiredWritesPending != 0 || s.OutstandingJoins != wantJoins {
						t.Errorf("at storage boundary: unexpected write or completion reservation: %+v", s)
					}
				},
			}
			if tc.insert {
				store.insert = conversation.NewStorageResult(tc.proof, tc.storeErr)
			} else {
				if !tc.execute {
					must(mem.InsertTask(ctx, row))
				}
				store.finish = conversation.NewStorageResult(tc.proof, tc.storeErr)
				store.bits = tc.bits
			}
			var boundary conversation.TaskStore = store
			if tc.legacy {
				boundary = legacyTaskReplyStore{mem, tc.storeErr}
			}
			m, err := NewPreparedOwnedCompletion(boundary, func(context.Context, dispatch.Spec) (dispatch.Result, error) {
				if !tc.execute {
					t.Error("unexpected execution")
				}
				return dispatch.Result{}, nil
			}, func(context.Context, broker.Owner, string) error {
				t.Error("unexpected completion callback")
				return nil
			}, admission, func(context.Context, string) (*conversation.Ownership, error) { return cap, nil })
			must(err)
			m.mu.Lock()
			wake := m.registerWaitWakeLocked(owner.Conversation)
			m.mu.Unlock()
			defer m.unregisterWaitWake(owner.Conversation, wake)
			if tc.insert {
				var launched conversation.TaskRecord
				launched, err = m.Launch(ctx, spec)
				if launched.ID != "" || err == nil {
					t.Errorf("acceptance was not rejected: %+v, %v", launched, err)
				}
			} else if tc.execute {
				launched, launchErr := m.Launch(ctx, spec)
				must(launchErr)
				_, err = m.Wait(ctx, launched.ParentID, launched.ID)
				if tc.storeErr == nil && !errors.Is(err, ErrTerminalTransitionRejected) {
					t.Errorf("executor terminal transition was not rejected: %v", err)
				}
			} else {
				_, err = m.Stop(ctx, row.ParentID, row.ID)
				if tc.storeErr == nil && !errors.Is(err, ErrTerminalTransitionRejected) {
					t.Errorf("terminal transition was not rejected: %v", err)
				}
				if retained := m.UnresolvedTerminalOutcomes(row.ParentID)[row.ID]; retained == nil || retained != err {
					t.Errorf("unresolved terminal error = %v; Stop returned %v", retained, err)
				}
			}
			if tc.storeErr != nil && !errors.Is(err, tc.storeErr) {
				t.Errorf("original storage error identity lost: got %v, want %v", err, tc.storeErr)
			}
			must(m.Close(ctx))
			if !tc.legacy && replies != 1 {
				t.Errorf("expected one observed typed reply, got %d", replies)
			}
			select {
			case <-wake:
				t.Error("inconsistent write woke sibling waiter")
			default:
			}
			if tickets := admission.Snapshot(owner).Tickets; len(tickets) != 1 {
				t.Errorf("expected a retained write obligation, got %d tickets", len(tickets))
			} else if tc.handoff {
				if s := tickets[0].Scope; !s.Sealed || s.OutstandingJoins != 1 || s.UnknownWrites+s.RequiredWritesPending+s.UnreportedWrites != 0 {
					t.Errorf("missing lifetime-only blocker: %+v", s)
				}
			} else if s := tickets[0].Scope; !tc.legacy && (!s.Sealed || s.UnknownWrites != 1 || s.RequiredWritesPending != 0 || s.UnreportedWrites != 0 || s.OutstandingJoins != 0) {
				t.Errorf("expected a sealed scope with only one unknown write: %+v", s)
			}
			if _, err := admission.CloseOwner(owner, nil); !errors.Is(err, broker.ErrAdmissionBusy) {
				t.Errorf("inconsistent write allowed owner close: %v", err)
			}
		})
	}
}
