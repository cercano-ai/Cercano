package conversation

import (
	"context"
	"database/sql"
)

// Per-call seams for transaction acknowledgement tests. No store-wide state.
type mutationTxHooks struct {
	commit   func(*sql.Tx) error
	rollback func(*sql.Tx) error
}
type mutationTxHooksKey struct{}

func commitMutation(ctx context.Context, tx *sql.Tx, proof MutationEvidence) StorageResult {
	commit := (*sql.Tx).Commit
	if h, ok := ctx.Value(mutationTxHooksKey{}).(mutationTxHooks); ok && h.commit != nil {
		commit = h.commit
	}
	if err := commit(tx); err != nil {
		return NewStorageResult(OutcomeUnknown, err)
	}
	return NewStorageResult(proof, nil)
}

func abortMutation(ctx context.Context, tx *sql.Tx, original error) StorageResult {
	rollback := (*sql.Tx).Rollback
	if h, ok := ctx.Value(mutationTxHooksKey{}).(mutationTxHooks); ok && h.rollback != nil {
		rollback = h.rollback
	}
	if rollback(tx) != nil {
		return NewStorageResult(OutcomeUnknown, original)
	}
	return NewStorageResult(OutcomeRolledBack, original)
}

func notEntered(err error) StorageResult { return NewStorageResult(OutcomeNotEntered, err) }

// A successful predicate or INSERT OR IGNORE need not have applied anything.
func appliedRows(r sql.Result) MutationEvidence {
	if n, err := r.RowsAffected(); err == nil && n > 0 {
		return OutcomeCommitted
	}
	return OutcomeUnknown
}
