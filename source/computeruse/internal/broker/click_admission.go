package broker

import (
	"context"
	"fmt"
	"io"
	"time"

	"cercano/source/computeruse/authorization"
)

type clickDelivery uint8

const (
	clickBackground clickDelivery = iota + 1
	clickForeground
)

// clickIntent identifies one pixel click, not a request to bring a window
// forward separately. The capture binds the exact session, process, window and
// image dimensions. No caller-chosen scope or approval assertion is accepted.
type clickIntent struct {
	attachment *Attachment
	operation  [32]byte
	capture    clickCapture
	x, y       float64
	delivery   clickDelivery
}

func (clickIntent) Format(s fmt.State, _ rune) {
	_, _ = io.WriteString(s, "broker.clickIntent{redacted}")
}

// Checking before conversion also excludes NaN, infinities and int64 overflow,
// without rounding potentially large integer image dimensions to float64.
func inImage(p float64, size int64) bool { return p >= 0 && p < 0x1p63 && int64(p) < size }

// syntheticClickAuthority is an optional, package-private capability of the
// attachment's trusted authority. There are no production implementations.
// Read under mu: bounded, nonblocking, memory-only, no core reentry. Evaluate
// current operation approval for this intent, and return independently verified
// target/actionability and operator evidence, never copied from caller claims.
// Serialize invalidations with ChangeBatch for all affected attachments.
type syntheticClickAuthority interface {
	clickSnapshot(clickIntent) clickSnapshot
}

type clickSnapshot struct {
	authority authorization.Input
	// One combined operator decision for the exact foreground operation. Zero
	// means no approval. OperationApproved is still the current policy gate;
	// it does not signify a second foreground prompt or authorize on its own.
	foregroundApproval clickIntent
	// Current trusted evidence for this actionable target, point and route.
	// Zero means unavailable/nonactionable. The producer establishes that the
	// current window is really the captured one (not just reused numeric IDs)
	// and supplies its freshness deadline. The core chooses no time window.
	actionable      clickIntent
	actionableUntil time.Time
}

func (clickSnapshot) Format(s fmt.State, _ rune) {
	_, _ = io.WriteString(s, "broker.clickSnapshot{redacted}")
}

// admitSyntheticClick models the dispatch-admission boundary without dispatching
// anything. It returns only an idempotent completion for synthetic in-flight
// work, never a dispatch capability, request translation or executor callback.
// The caller completes it when simulated work actually ends, not on cancellation.
func (c *Core) admitSyntheticClick(ctx context.Context, lease Lease, intent clickIntent) (complete func(), status Status, err error) {
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.draining {
		return nil, 0, ErrDraining
	}
	a := intent.attachment
	if !c.active(a) {
		return nil, 0, ErrDenied
	}
	if intent.operation == ([32]byte{}) {
		return nil, 0, ErrInvalid
	}
	if r := a.records[intent.operation]; r != nil {
		return nil, c.status(r), nil
	}
	var required authorization.Scope
	switch intent.delivery {
	case clickBackground:
		required = authorization.ClickBackgroundInput
	case clickForeground:
		required = authorization.ClickBackgroundInput | authorization.BringWindowsForward
	default:
		return nil, 0, ErrInvalid
	}
	m := intent.capture
	if !m.valid(c.limits.ClickCaptureLabelBytes) || !inImage(intent.x, m.width) || !inImage(intent.y, m.height) {
		return nil, 0, ErrInvalid
	}
	source, ok := a.authority.(syntheticClickAuthority)
	if !ok {
		return nil, 0, ErrDenied
	}
	snapshot := source.clickSnapshot(intent)
	snapshot.authority.Requested = required
	if authorization.Evaluate(snapshot.authority).Allowed != required ||
		(intent.delivery == clickForeground && snapshot.foregroundApproval != intent) ||
		snapshot.actionable != intent {
		return nil, 0, ErrDenied
	}
	// Use one admission-time clock sample for all freshness gates. Checking a
	// lease here doesn't opportunistically update or replace an expired lease.
	now := c.runtime.Now()
	l := c.lease
	if l == nil || l.attachment != a || lease.marker != l.marker ||
		!now.Before(l.status.ExpiresAt) || !now.Before(l.status.TenureEndsAt) ||
		snapshot.actionableUntil.IsZero() || !now.Before(snapshot.actionableUntil) {
		return nil, 0, ErrDenied
	}
	if c.executions != 0 || !c.blockers.HelpersQuiescent || c.blockers.Leases != 0 || c.blockers.OtherActivity != 0 {
		return nil, 0, ErrBusy
	}
	if c.operations >= c.limits.Operations || len(a.records) >= c.limits.OperationsPerAttachment {
		return nil, 0, ErrCapacity
	}
	if err := c.consumeClickCaptureLocked(ctx, a, m, now); err != nil {
		return nil, 0, err
	}

	// Commit the permanent operation fence and actual in-flight count with the
	// consumption. There is no Admitted observation ticket and no fallible step.
	work, cancel := context.WithCancel(ctx)
	r := &record{status: Dispatched, cancel: cancel}
	a.records[intent.operation] = r
	c.operations++
	c.executions++
	c.updateIdle()
	stop := context.AfterFunc(work, func() {
		c.mu.Lock()
		defer c.mu.Unlock()
		if r.status == Dispatched {
			c.terminal(r, Unknown)
		}
	})
	finished := false // serialized by mu, independent of record status/expiry
	return func() {
		c.mu.Lock()
		defer c.mu.Unlock()
		if finished {
			return
		}
		finished = true
		stop()
		// There is no effect or delivery evidence in this fixture. Model an
		// ambiguous outcome; neither capture nor operation can be retried.
		if r.status == Dispatched {
			c.terminal(r, Unknown)
		}
		c.executions--
		c.updateIdle()
	}, Dispatched, nil
}
