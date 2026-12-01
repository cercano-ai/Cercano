package taskrun

import (
	"context"
	"errors"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
)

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
		_ = e.scope.Finalize(runErr)
	} else if e.ticket != nil && e.persistErr == nil {
		_ = e.ticket.Complete()
	}
}

// A fence can refuse new registration while the old ticket still exists.
// Never finalize away a required handoff solely because registration failed.
func (e *execution) registerHandoff(kind broker.JoinKind) (*broker.ScopeJoin, error) {
	j, err := e.scope.RegisterJoin(kind)
	if err != nil {
		_ = e.ticket.PersistenceFailed(broker.CauseScheduling)
	}
	return j, err
}

// The write is settled, but its ordinary error prevents publication. Keep the
// missing handoff separate from the storage result; do not retry either one.
func (e *execution) failedHandoff(kind broker.JoinKind, cause error) error {
	if e.scope != nil {
		j, err := e.registerHandoff(kind)
		if err != nil {
			return errors.Join(cause, err)
		}
		if err = j.Joined(cause); err != nil {
			return errors.Join(cause, err)
		}
	}
	return cause
}

func (m *Manager) insertTask(ctx context.Context, t conversation.TaskRecord, e *execution) error {
	store, ok := m.store.(taskStorageResults)
	if !ok {
		err := m.store.InsertTask(ctx, t)
		if err != nil && e.ticket != nil {
			// Error-only adapters cannot exclude an insert that committed.
			e.persistErr = err
			_ = e.ticket.PersistenceFailed(broker.CauseWrite)
		}
		return err
	}
	if err := e.beginScope(t.ID); err != nil {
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
		if err := attempt.Record(r); err != nil {
			return errors.Join(r.Err, err)
		}
	}
	if r.Err == nil && r.Evidence() != conversation.OutcomeCommitted {
		return errors.New("task acceptance was not confirmed")
	}
	if r.Err != nil && r.Evidence() == conversation.OutcomeCommitted {
		return e.failedHandoff(broker.JoinRequiredHandoff, r.Err)
	}
	return r.Err
}

// persistTerminal is used by both executor completion and inactive Stop.
// A required terminal result cannot be abandoned even when non-commit is known.
func (m *Manager) persistTerminal(ctx context.Context, t conversation.TaskRecord, e *execution) error {
	if e.ticket != nil {
		_ = e.ticket.Advance(broker.PersistenceWork)
	}
	if store, ok := m.store.(taskStorageResults); ok {
		if err := e.beginScope(t.ID); err != nil {
			return err
		}
		var attempt *broker.WriteAttempt
		if e.scope != nil {
			var err error
			attempt, err = e.scope.RegisterWrite(conversation.RequireWrite)
			if err != nil {
				_ = e.ticket.PersistenceFailed(broker.CauseTerminalStorage)
				return err
			}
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
			if err := attempt.Record(r); err != nil {
				return errors.Join(r.Err, err)
			}
		}
		if r.Err != nil {
			if confirmed {
				return e.failedHandoff(broker.JoinCallback, r.Err)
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
