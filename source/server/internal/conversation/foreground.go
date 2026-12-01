package conversation

import (
	"context"
	"errors"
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

func foregroundWrite(ctx context.Context, policy WritePolicy, legacy func() error, result func() StorageResult) error {
	a := ForegroundAccount(ctx)
	if a == nil {
		return legacy()
	}
	record, err := a.BeginWrite(policy)
	if err != nil {
		a.Fail(err)
		return err
	}
	r := result()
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
	legacy := func() error { return s.EnsureConversation(ctx, id, dir, model) }
	return foregroundWrite(ctx, RequireWrite, legacy, func() StorageResult {
		if v, ok := s.(interface {
			EnsureConversationResult(context.Context, string, string, string) StorageResult
		}); ok {
			return v.EnsureConversationResult(ctx, id, dir, model)
		}
		return NewStorageResult(OutcomeUnknown, legacy())
	})
}
func ForegroundDevWorkDir(ctx context.Context, s Store, id, dir string) error {
	legacy := func() error { return s.SetDevWorkDir(ctx, id, dir) }
	return foregroundWrite(ctx, RequireWrite, legacy, func() StorageResult {
		if v, ok := s.(interface {
			SetDevWorkDirResult(context.Context, string, string) StorageResult
		}); ok {
			return v.SetDevWorkDirResult(ctx, id, dir)
		}
		return NewStorageResult(OutcomeUnknown, legacy())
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
	legacy := func() error { return s.Append(ctx, t) }
	err = foregroundWrite(ctx, policy, legacy, func() StorageResult {
		if v, ok := s.(interface {
			AppendResult(context.Context, Turn) StorageResult
		}); ok {
			r := v.AppendResult(ctx, t)
			committed = r.Evidence() == OutcomeCommitted
			return r
		}
		err := legacy()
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
