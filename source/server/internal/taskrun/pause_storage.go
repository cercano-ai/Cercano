package taskrun

import (
	"context"
	"encoding/json"
	"errors"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
)

type pauseResults interface {
	CommitSafePauseResult(context.Context, string, string, json.RawMessage, json.RawMessage, json.RawMessage) (bool, conversation.StorageResult)
}
type claimResults interface {
	ClaimSafePauseResult(context.Context, string, string, json.RawMessage, json.RawMessage) (bool, conversation.StorageResult)
}

// This adapter sits below envelope validation, directly around the conditional
// mutation. It neither loads a replacement envelope nor retries the operation.
type scopedPauseStore struct {
	conversation.SafePauseStore
	scope      *broker.OperationScope
	execution  *execution        // manager lock held throughout the call
	handoff    *broker.ScopeJoin // a clean commit leaves this for the caller to fulfill
	diagnostic func()            // one conditional write; delivered after the manager unlock
}

func (s *scopedPauseStore) deliverDiagnostic() {
	if s.diagnostic != nil {
		s.diagnostic()
	}
}

func (s *scopedPauseStore) CommitSafePause(ctx context.Context, p, id string, old, next, partial json.RawMessage) (bool, error) {
	store, ok := s.SafePauseStore.(pauseResults)
	if !ok || s.scope == nil {
		return s.SafePauseStore.CommitSafePause(ctx, p, id, old, next, partial)
	}
	return s.write(func() (bool, conversation.StorageResult) {
		return store.CommitSafePauseResult(ctx, p, id, old, next, partial)
	})
}
func (s *scopedPauseStore) ClaimSafePause(ctx context.Context, p, id string, old, next json.RawMessage) (bool, error) {
	store, ok := s.SafePauseStore.(claimResults)
	if !ok || s.scope == nil {
		return s.SafePauseStore.ClaimSafePause(ctx, p, id, old, next)
	}
	return s.write(func() (bool, conversation.StorageResult) { return store.ClaimSafePauseResult(ctx, p, id, old, next) })
}

var errBudgetUncertain = errors.New("budget continuation unavailable; execution fenced")

func (s *scopedPauseStore) completeHandoff() {
	if s.handoff != nil {
		_ = s.handoff.Joined(nil)
		s.handoff = nil
	}
}

func (s *scopedPauseStore) write(call func() (bool, conversation.StorageResult)) (bool, error) {
	// Reserve the conditional handoff on the writer's scope before entering
	// storage. A fence may reject new registrations while the reply is in flight.
	handoff, err := s.scope.RegisterJoin(broker.JoinRequiredHandoff)
	if err != nil {
		return false, err
	}
	attempt, err := s.scope.RegisterWrite(conversation.AbandonIfNotApplied)
	if err != nil {
		_ = handoff.Joined(nil)
		return false, err
	}
	var result conversation.StorageResult
	defer func() {
		switch result.Evidence() {
		case conversation.OutcomeCommitted:
			if result.Err != nil {
				// Storage is settled; this reply cannot transfer a continuation.
				s.execution.budgetFenced = true
				_ = handoff.Joined(result.Err)
			} else {
				s.handoff = handoff
			}
		case conversation.OutcomeUnknown:
			// Missing or inconsistent replies (including panic) leave only
			// the independent write obligation; no transfer was confirmed.
			s.execution.budgetFenced = true
			_ = handoff.Joined(nil)
		default:
			_ = handoff.Joined(nil)
		}
		s.diagnostic, _ = attempt.RecordDeferred(result)
	}()
	applied, result := call()
	if applied != (result.Evidence() == conversation.OutcomeCommitted) {
		result = conversation.NewStorageResult(conversation.OutcomeUnknown, result.Err)
	}
	if result.Err != nil {
		return false, result.Err
	}
	if result.Evidence() == conversation.OutcomeUnknown {
		return false, errBudgetUncertain
	}
	return applied, nil
}
