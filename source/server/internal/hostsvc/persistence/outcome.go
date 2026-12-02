package persistence

import (
	"context"
	"errors"
	"sync"
	"time"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/usage"
)

// IsUnsavedAssistantToolInput identifies only the proven pre-append outcome,
// not other failures carrying the same diagnostic category.
func IsUnsavedAssistantToolInput(err error) bool { return err == errUnsavedAssistantToolInput }

var errUnsavedAssistantToolInput = errors.New("assistant output was not saved (malformed tool input)")

type outcomeKey struct{}
type writeOutcome struct {
	// For recap callbacks without a result seam, account each report, not just the first.
	unknown func(error)
	mu      sync.Mutex
	err     error
	cause   broker.FailureCause
	failed  func(error, broker.FailureCause)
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
// The callback normally receives only the first failure. The exact unsaved tool
// input outcome is also delivered if it occurs later, without replacing that failure.
func WithWriteFailureCause(ctx context.Context, failed func(error, broker.FailureCause)) context.Context {
	return context.WithValue(conversation.WithForegroundAccounting(ctx, nil), outcomeKey{}, &writeOutcome{failed: failed})
}

// ReportWriteFailure makes legacy void persistence callbacks observable to
// their owner. Callers must suppress dependent success and wake publication.
func ReportWriteFailure(ctx context.Context, err error, cause ...broker.FailureCause) {
	if err == nil {
		return
	}
	if a := conversation.ForegroundAccount(ctx); a != nil {
		if record, e := a.BeginWrite(conversation.RequireWrite); e == nil {
			_ = record(conversation.NewStorageResult(conversation.OutcomeUnknown, err))
		}
	}
	reportFailure(ctx, true, err, cause...)
}

// ReportAccountedFailure gates the response without reclassifying a tracked operation.
func ReportAccountedFailure(ctx context.Context, err error, cause ...broker.FailureCause) {
	if err == nil {
		return
	}
	reportFailure(ctx, true, err, cause...)
}
func reportFailure(ctx context.Context, untracked bool, err error, cause ...broker.FailureCause) {
	o, _ := ctx.Value(outcomeKey{}).(*writeOutcome)
	if o == nil {
		return
	}
	if untracked && o.unknown != nil {
		// Preserve the originating diagnostic before recording a generic unknown,
		// including when an earlier report has already closed the publication gate.
		defer o.unknown(err)
	}
	o.mu.Lock()
	defer o.mu.Unlock()
	if o.err != nil {
		if IsUnsavedAssistantToolInput(err) && o.failed != nil {
			o.failed(err, broker.CauseTurnEncoding)
		}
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
	if IsUnsavedAssistantToolInput(err) {
		mutation = broker.MutationNeverEntered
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
