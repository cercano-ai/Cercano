package taskrun

import (
	"context"
	"errors"

	"cercano/source/server/internal/conversation"
)

// Start evidence is independently optional; hiding it behind an error-only
// adapter must not change the adapter's existing execution-error path.
type taskStartResults interface {
	StartTaskResult(context.Context, string, string) conversation.StorageResult
}

func (m *Manager) startTask(ctx context.Context, t conversation.TaskRecord, e *execution) error {
	store, ok := m.store.(taskStartResults)
	if !ok || e.scope == nil {
		return m.store.StartTask(ctx, t.ParentID, t.ID)
	}
	// Start is not retried. A proven non-application can be abandoned in
	// favor of the already-reserved failed terminal write; unknown evidence
	// must stay on this ticket even when the terminal write and callback settle.
	attempt, err := e.scope.RegisterWrite(conversation.AbandonIfNotApplied)
	if err != nil {
		return err
	}
	returned := false
	defer func() {
		if !returned {
			// No reply can confirm whether START applied. Settle the attempt
			// without recovering the panic; run owns execution recovery.
			_ = attempt.Record(conversation.NewStorageResult(conversation.OutcomeUnknown, nil))
		}
	}()
	r := store.StartTaskResult(ctx, t.ParentID, t.ID)
	returned = true
	recordErr := attempt.Record(r)
	if r.Err != nil {
		return r.Err
	}
	if recordErr != nil {
		return recordErr
	}
	if r.Evidence() != conversation.OutcomeCommitted {
		return errors.New("task start was not confirmed")
	}
	return nil
}
