package taskrun

import (
	"context"
	"errors"
	"sync"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
)

// taskStorageLock keeps storage accounting under Manager.mu, but not its
// observer. release is the unwind fallback; on the normal path the observer
// runs at the unlocked boundary before the operation scope is finalized.
type taskStorageLock struct {
	mu         *sync.Mutex
	held       bool
	diagnostic func()
}

func (m *Manager) lockTaskStorage() *taskStorageLock {
	s := &taskStorageLock{mu: &m.mu}
	s.lock()
	return s
}

func (s *taskStorageLock) lock() {
	s.mu.Lock()
	s.held = true
}

func (s *taskStorageLock) unlock() {
	s.held = false
	s.mu.Unlock()
}

func (s *taskStorageLock) deliver() {
	if deliver := s.diagnostic; deliver != nil {
		s.diagnostic = nil // consume before invoking an observer that may panic
		deliver()
	}
}

func (s *taskStorageLock) release() {
	if s.held {
		s.unlock()
	}
	s.deliver()
}

// SQLite implements both boundaries. Legacy TaskStore adapters retain their
// original path; don't promote bool/error replies to transaction evidence.
type taskStorageResults interface {
	InsertTaskResult(context.Context, conversation.TaskRecord) conversation.StorageResult
	FinishTaskResult(context.Context, conversation.TaskRecord) (conversation.TaskFinishOutcome, conversation.StorageResult)
}

func (e *execution) beginScope(id string) error {
	if e.ticket == nil || e.scope != nil {
		return nil
	}
	e.ticket.SetDiagnosticOperation(id)
	var err error
	e.scope, err = e.ticket.OperationScope()
	return err
}

// finishOperation may invoke a drain callback. Call it outside the manager lock.
func (e *execution) finishOperation(runErr error) {
	if e.scope != nil {
		if e.terminal != nil {
			_ = e.terminal.Skip()
		}
		e.settleHandoff(nil)
		_ = e.scope.Finalize(runErr)
	} else if e.ticket != nil && e.persistErr == nil {
		_ = e.ticket.Complete()
	}
}

// Reserve both possible completion steps before inserting, installing a
// recovered waiter, or attempting an inactive Stop. A fence racing setup
// rejects the operation before it promises a transition.
func (m *Manager) reserveCompletion(e *execution, id string) error {
	if _, ok := m.store.(taskStorageResults); !ok || e.ticket == nil {
		return nil
	}
	if err := e.beginScope(id); err != nil {
		return err
	}
	var err error
	e.terminal, err = e.scope.ReserveWrite(conversation.RequireWrite)
	if err != nil {
		return err
	}
	e.handoff, err = e.scope.RegisterJoin(broker.JoinCallback)
	return err
}

func (e *execution) settleHandoff(err error) {
	if e.handoff != nil {
		_ = e.handoff.Joined(err)
		e.handoff = nil
	}
}

func (m *Manager) insertTask(ctx context.Context, t conversation.TaskRecord, e *execution, diagnostic *func()) error {
	store, ok := m.store.(taskStorageResults)
	if !ok {
		err := m.store.InsertTask(ctx, t)
		if err != nil && e.ticket != nil {
			// Error-only adapters cannot exclude an insert that committed.
			// This unscoped acceptance ticket is not eligible for a
			// persistence diagnostic; persistErr keeps it outstanding.
			e.persistErr = err
			_ = e.ticket.PersistenceFailed(broker.CauseWrite)
		}
		return err
	}
	if err := m.reserveCompletion(e, t.ID); err != nil {
		return err
	}
	// No execution or handle has been promised yet. A proven non-insert can
	// be abandoned; a lost acknowledgement cannot.
	const policy = conversation.AbandonIfNotApplied
	var attempt *broker.WriteAttempt
	if e.scope != nil {
		var err error
		attempt, err = e.scope.RegisterWrite(policy)
		if err != nil {
			return err
		}
	}
	r := store.InsertTaskResult(ctx, t)
	if r.Evidence() == conversation.OutcomeNoOp {
		// A fresh task ID has no pre-existing acceptance to verify.
		r = conversation.NewStorageResult(conversation.OutcomeUnknown, r.Err)
	}
	if attempt != nil {
		var err error
		*diagnostic, err = attempt.RecordDeferred(r)
		if err != nil {
			return errors.Join(r.Err, err)
		}
	}
	if r.Err == nil && r.Evidence() != conversation.OutcomeCommitted {
		return errors.New("task acceptance was not confirmed")
	}
	if r.Err != nil && r.Evidence() == conversation.OutcomeCommitted {
		e.settleHandoff(r.Err)
		return r.Err
	}
	return r.Err
}

// persistTerminal is used by both executor completion and inactive Stop.
// A required terminal result cannot be abandoned even when non-commit is known.
func (m *Manager) persistTerminal(ctx context.Context, t conversation.TaskRecord, e *execution, diagnostic *func()) error {
	if e.ticket != nil {
		_ = e.ticket.Advance(broker.PersistenceWork)
	}
	if store, ok := m.store.(taskStorageResults); ok {
		var attempt *broker.WriteAttempt
		if e.scope != nil {
			var err error
			attempt, err = e.terminal.Begin()
			if err != nil {
				return err
			}
			e.terminal = nil
		}
		outcome, r := store.FinishTaskResult(ctx, t)
		evidence := r.Evidence()
		confirmed := (outcome.Applied && !outcome.AlreadyTerminal && evidence == conversation.OutcomeCommitted) ||
			(outcome.AlreadyTerminal && !outcome.Applied && evidence == conversation.OutcomeNoOp)
		if !confirmed && (outcome.Applied || outcome.AlreadyTerminal ||
			evidence == conversation.OutcomeCommitted || evidence == conversation.OutcomeNoOp) {
			// Record contradictions as unknown, not as fulfillment or a known
			// rollback. Empty bits with known non-application stay pending.
			r = conversation.NewStorageResult(conversation.OutcomeUnknown, r.Err)
		}
		if attempt != nil {
			var err error
			*diagnostic, err = attempt.RecordDeferred(r)
			if err != nil {
				return errors.Join(r.Err, err)
			}
		}
		if r.Err != nil {
			if confirmed {
				e.settleHandoff(r.Err)
			}
			return r.Err
		}
		if confirmed {
			return nil
		}
		return ErrTerminalTransitionRejected
	}
	if store, ok := m.store.(conversation.TaskOutcomeStore); ok {
		outcome, err := store.FinishTaskWithOutcome(ctx, t)
		if outcome.Applied != outcome.AlreadyTerminal || err != nil {
			return err
		}
	} else {
		applied, err := m.store.FinishTask(ctx, t)
		if applied || err != nil {
			return err
		}
	}
	return ErrTerminalTransitionRejected
}
