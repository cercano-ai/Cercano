package conversation

import (
	"context"
	"errors"
	"time"
)

// ForegroundAccounting is local accounting only. The original context and
// store still have to authorize every operation. Nested admissions replace it.
type ForegroundAccounting struct {
	Fail          func(error)
	BeginCallback func() (func(), error)
	BeginWrite    func(WritePolicy) (func(StorageResult) error, error)
	BeginRequired func() (func(), error)
}
type foregroundAccountingKey struct{}

func WithForegroundAccounting(ctx context.Context, a *ForegroundAccounting) context.Context {
	return context.WithValue(ctx, foregroundAccountingKey{}, a)
}
func ForegroundAccount(ctx context.Context) *ForegroundAccounting {
	a, _ := ctx.Value(foregroundAccountingKey{}).(*ForegroundAccounting)
	return a
}

// requiredWriteTimeout exceeds SQLite's five-second writer wait.
const requiredWriteTimeout = 10 * time.Second

// foregroundWrite has no retry producer: a required write refused because its
// client went away would stay pending on the sealed scope and block release
// forever. Such a write therefore runs on a bounded context that keeps ctx's
// ownership capability but not its cancellation. Its result is still accounted
// exactly as reported, so other refusals and unknown outcomes keep blocking.
// Policies that may abandon a refused write still observe cancellation.
func foregroundWrite(ctx context.Context, policy WritePolicy, legacy func(context.Context) error, result func(context.Context) StorageResult) error {
	a := ForegroundAccount(ctx)
	if a == nil {
		return legacy(ctx)
	}
	record, err := a.BeginWrite(policy)
	if err != nil {
		a.Fail(err)
		return err
	}
	if policy == RequireWrite {
		var cancel context.CancelFunc
		ctx, cancel = context.WithTimeout(context.WithoutCancel(ctx), requiredWriteTimeout)
		defer cancel()
	}
	r := result(ctx)
	if err := record(r); err != nil {
		a.Fail(err)
		return err
	}
	d := policy.Disposition(r)
	if d == WriteAbandoned {
		return nil
	}
	if r.Err == nil && d != WriteFulfilled {
		r.Err = errors.New("foreground storage result is not confirmed")
	}
	if r.Err != nil {
		a.Fail(r.Err)
	}
	return r.Err
}
func ForegroundEnsure(ctx context.Context, s Store, id, dir, model string) error {
	legacy := func(ctx context.Context) error { return s.EnsureConversation(ctx, id, dir, model) }
	return foregroundWrite(ctx, RequireWrite, legacy, func(ctx context.Context) StorageResult {
		if v, ok := s.(interface {
			EnsureConversationResult(context.Context, string, string, string) StorageResult
		}); ok {
			return v.EnsureConversationResult(ctx, id, dir, model)
		}
		return NewStorageResult(OutcomeUnknown, legacy(ctx))
	})
}
func ForegroundDevWorkDir(ctx context.Context, s Store, id, dir string) error {
	legacy := func(ctx context.Context) error { return s.SetDevWorkDir(ctx, id, dir) }
	return foregroundWrite(ctx, RequireWrite, legacy, func(ctx context.Context) StorageResult {
		if v, ok := s.(interface {
			SetDevWorkDirResult(context.Context, string, string) StorageResult
		}); ok {
			return v.SetDevWorkDirResult(ctx, id, dir)
		}
		return NewStorageResult(OutcomeUnknown, legacy(ctx))
	})
}
func ForegroundAppend(ctx context.Context, s Store, t Turn, allowCanceledInput bool) error {
	_, err := ForegroundAppendWithCommit(ctx, s, t, allowCanceledInput)
	return err
}

// ForegroundAppendWithCommit reports positive commit evidence from an accounted
// append. The unaccounted legacy path does not supply evidence.
func ForegroundAppendWithCommit(ctx context.Context, s Store, t Turn, allowCanceledInput bool) (committed bool, err error) {
	policy := RequireWrite
	if allowCanceledInput {
		policy = AbandonCanceledInput
	}
	legacy := func(ctx context.Context) error { return s.Append(ctx, t) }
	err = foregroundWrite(ctx, policy, legacy, func(ctx context.Context) StorageResult {
		if v, ok := s.(interface {
			AppendResult(context.Context, Turn) StorageResult
		}); ok {
			r := v.AppendResult(ctx, t)
			committed = r.Evidence() == OutcomeCommitted
			return r
		}
		err := legacy(ctx)
		if e, ok := err.(*TurnWriteRefused); ok && e != nil {
			return NewStorageResult(OutcomeNotEntered, err)
		}
		return NewStorageResult(OutcomeUnknown, err)
	})
	return committed && err == nil, err
}

// ForegroundRequired keeps a failed required handoff distinct from an unknown write.
func ForegroundRequired(ctx context.Context, run func() error) error {
	a := ForegroundAccount(ctx)
	if a == nil {
		return run()
	}
	complete, err := a.BeginRequired()
	if err != nil {
		a.Fail(err)
		return err
	}
	if err = run(); err == nil {
		complete()
	} else {
		a.Fail(err)
	}
	return err
}
