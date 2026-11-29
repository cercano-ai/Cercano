package persistence

import (
	"context"
	"sync"
	"time"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/usage"
)

type outcomeKey struct{}
type writeOutcome struct {
	mu     sync.Mutex
	err    error
	cause  broker.FailureCause
	failed func(error, broker.FailureCause)
}

// WithWriteFailure records the first failed durable write and notifies the
// admission owner. Install before execution; descendants share the outcome.
// The callback must not re-enter this outcome. There is no reconciliation API.
func WithWriteFailure(ctx context.Context, failed func(error)) context.Context {
	return WithWriteFailureCause(ctx, func(err error, _ broker.FailureCause) {
		if failed != nil {
			failed(err)
		}
	})
}

// WithWriteFailureCause preserves safe originating categories through reporting adapters.
func WithWriteFailureCause(ctx context.Context, failed func(error, broker.FailureCause)) context.Context {
	return context.WithValue(ctx, outcomeKey{}, &writeOutcome{failed: failed})
}

// ReportWriteFailure makes legacy void persistence callbacks observable to
// their owner. Callers must suppress dependent success and wake publication.
func ReportWriteFailure(ctx context.Context, err error, cause ...broker.FailureCause) {
	if err == nil {
		return
	}
	o, _ := ctx.Value(outcomeKey{}).(*writeOutcome)
	if o == nil {
		return
	}
	o.mu.Lock()
	defer o.mu.Unlock()
	if o.err != nil {
		return
	}
	o.err = err
	o.cause = broker.CauseUnknown
	if len(cause) > 0 {
		o.cause = broker.SafeFailureCause(cause[0])
	}
	mutation := broker.MutationUnknown
	switch err.(type) {
	case *conversation.CompactionWriteRefused, *conversation.TurnWriteRefused:
		mutation = broker.MutationNeverEntered
	case *conversation.MutationError:
		mutation = broker.MutationAttemptedUncertain
	}
	a, ok := usage.AttributionFromContext(ctx)
	id := ""
	if ok && a.Source == "compaction" {
		id = a.OperationID
	}
	broker.ReportFailure(ctx, broker.FailureDiagnostic{Phase: broker.PhasePersistenceCallback, Category: o.cause, Mutation: mutation, AuxiliaryOperationID: id})
	if o.failed != nil {
		o.failed(err, o.cause)
	}
}

func WriteFailure(ctx context.Context) error {
	o, _ := ctx.Value(outcomeKey{}).(*writeOutcome)
	if o == nil {
		return nil
	}
	o.mu.Lock()
	defer o.mu.Unlock()
	return o.err
}

// BoundedWriteContext preserves ownership and failure accounting after a
// transport disconnect. The caller must retain its work ticket until cancel
// AND the synchronous write/callback have finished, not merely until timeout.
func BoundedWriteContext(ctx context.Context, timeout time.Duration) (context.Context, context.CancelFunc) {
	return context.WithTimeout(context.WithoutCancel(ctx), timeout)
}

func WriteFailureCause(ctx context.Context) broker.FailureCause {
	o, _ := ctx.Value(outcomeKey{}).(*writeOutcome)
	if o == nil {
		return broker.CauseUnknown
	}
	o.mu.Lock()
	defer o.mu.Unlock()
	return broker.SafeFailureCause(o.cause)
}
