package compactiongen

import (
	"context"
	"errors"
	"sync/atomic"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
)

// ScopedWrite records evidence for exactly one synchronous store operation.
type ScopedWrite func(conversation.WritePolicy, func() conversation.StorageResult) error
type ScopedBinding func(context.Context, func(error), ScopedWrite) context.Context

type scopedCompaction struct {
	scope *broker.OperationScope
	root  *broker.ScopeJoin
	// A panic or fenced registration cannot certify a clean producer return.
	blocked atomic.Bool
}

func (r *scopedCompaction) write(policy conversation.WritePolicy, store func() conversation.StorageResult) error {
	w, err := r.scope.RegisterWrite(policy)
	if err != nil {
		r.blocked.Store(true)
		return err
	}
	result := store()
	if err := w.Record(result); err != nil {
		r.blocked.Store(true)
		return errors.Join(result.Err, err)
	}
	if result.Err == nil && policy.Disposition(result) == conversation.WriteUncertain {
		return errors.New("compaction write not confirmed")
	}
	return result.Err
}
func (r *scopedCompaction) unknown(err error) {
	_ = r.write(conversation.RequireWrite, func() conversation.StorageResult {
		return conversation.NewStorageResult(conversation.OutcomeUnknown, err)
	})
}
func (r *scopedCompaction) finish(execErr error) error {
	var joinErr error
	if r.blocked.Load() {
		joinErr = broker.ErrAdmissionBusy
	}
	if err := r.root.Joined(joinErr); err != nil {
		return err
	}
	if err := r.scope.Finalize(execErr); err != nil {
		return err
	}
	select {
	case <-r.scope.Done():
		return nil
	default:
		return broker.ErrAdmissionBusy
	}
}
