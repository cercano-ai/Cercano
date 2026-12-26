package recap

import (
	"context"
	"errors"
	"sync/atomic"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
)

type scopedRecap struct {
	scope *broker.OperationScope
	root  *broker.ScopeJoin
	// A panic or fenced registration cannot certify a clean producer return.
	blocked atomic.Bool
}

func (r *scopedRecap) write(store func() conversation.StorageResult) error {
	// Generated recaps and titles are optional. Report a missed save to the
	// caller, but only an unknown outcome must hold up release.
	const policy = conversation.AbandonIfNotApplied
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
	if result.Err == nil && policy.Disposition(result) != conversation.WriteFulfilled {
		return errors.New("recap write not confirmed")
	}
	return result.Err
}

// save lets a save started while live finish. One already canceled keeps its
// context, so the store itself refuses it and proves that.
func (r *scopedRecap) save(ctx context.Context, store func(context.Context) conversation.StorageResult) error {
	return r.write(func() conversation.StorageResult {
		if ctx.Err() == nil {
			var cancel context.CancelFunc
			ctx, cancel = conversation.BackgroundSaveContext(ctx)
			defer cancel()
		}
		return store(ctx)
	})
}
func (r *scopedRecap) unknown(err error) {
	_ = r.write(func() conversation.StorageResult {
		return conversation.NewStorageResult(conversation.OutcomeUnknown, err)
	})
}
func (r *scopedRecap) finish(execErr error) error {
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
