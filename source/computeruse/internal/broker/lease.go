package broker

import (
	"errors"
	"fmt"
	"io"
	"time"
)

// ErrBusy is coordination contention, not an authorization decision.
var ErrBusy = errors.New("broker: control busy")

// Lease is an opaque, copy-safe in-process capability. It is not a wire token,
// identity, permission, or desktop/action grant. The private nonzero-size marker
// provides unique identity while any copy exists, without retaining old records.
type Lease struct{ marker *leaseMarker }
type leaseMarker struct{ live byte }

func (Lease) Format(s fmt.State, _ rune) { _, _ = io.WriteString(s, "broker.Lease{redacted}") }

type leaseRecord struct {
	marker     *leaseMarker
	attachment *Attachment
	status     LeaseStatus
}

// LeaseStatus contains only deadlines for a validated lease, never owner labels.
// At either deadline the capability is invalid, including at exact equality.
type LeaseStatus struct {
	ExpiresAt, TenureEndsAt time.Time
}

// expireLease runs under mu. No timer is needed: all lease access checks time;
// a live lease always has an active attachment, which already blocks idle drain.
// Detach invalidates it synchronously. Expiry says nothing about stopped work.
func (c *Core) expireLease() {
	if c.lease != nil && !c.runtime.Now().Before(c.lease.status.ExpiresAt) {
		c.lease = nil
		c.updateIdle()
	}
}

// AcquireLease is opt-in trusted composition coordination only. No wait queue.
// Default helper knowledge is unknown: composition must confirm quiescence and
// register external activity BEFORE it starts. Observe execution accounting is
// independent of cancellation, terminal status, expiry and attachment lifetime.
func (c *Core) AcquireLease(a *Attachment) (Lease, error) {
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.draining {
		return Lease{}, ErrDraining
	}
	if !c.active(a) {
		return Lease{}, ErrDenied
	}
	if c.limits.LeaseDuration == 0 {
		return Lease{}, ErrUnavailable
	}
	c.expireLease()
	if c.lease != nil || c.executions != 0 || !c.blockers.HelpersQuiescent || c.blockers.Leases != 0 || c.blockers.OtherActivity != 0 {
		return Lease{}, ErrBusy
	}
	now := c.runtime.Now()
	marker := &leaseMarker{live: 1}
	c.lease = &leaseRecord{marker: marker, attachment: a, status: LeaseStatus{
		ExpiresAt: now.Add(c.limits.LeaseDuration), TenureEndsAt: now.Add(c.limits.LeaseMaxTenure),
	}}
	c.updateIdle()
	return Lease{marker: marker}, nil
}

func (c *Core) validLease(a *Attachment, token Lease) bool {
	c.expireLease()
	return c.active(a) && c.lease != nil && token.marker != nil &&
		c.lease.marker == token.marker && c.lease.attachment == a
}

// ValidateLease is a point-in-time coordination check, NOT dispatch admission.
// Future trusted action composition MUST under shared synchronization recheck
// lease and action authorization and register actual in-flight work BEFORE
// dispatch, retaining it until actual completion. A ValidateLease-then-dispatch
// sequence is unsafe. This observation-only core implements no action dispatch
// or native quiescence proof; leases do not change ScreenObservation policy.
func (c *Core) ValidateLease(a *Attachment, token Lease) error {
	_, err := c.LeaseStatus(a, token)
	return err
}

func (c *Core) LeaseStatus(a *Attachment, token Lease) (LeaseStatus, error) {
	c.mu.Lock()
	defer c.mu.Unlock()
	if !c.validLease(a, token) {
		return LeaseStatus{}, ErrDenied
	}
	return c.lease.status, nil
}

// RenewLease extends from now, capped at the ORIGINAL tenure deadline. It cannot
// revive an expired capability. Activity need not be quiescent for renewal of
// the same ownership; acquiring any new ownership always requires quiescence.
func (c *Core) RenewLease(a *Attachment, token Lease) (LeaseStatus, error) {
	c.mu.Lock()
	defer c.mu.Unlock()
	if !c.validLease(a, token) {
		return LeaseStatus{}, ErrDenied
	}
	deadline := c.runtime.Now().Add(c.limits.LeaseDuration)
	if deadline.After(c.lease.status.TenureEndsAt) {
		deadline = c.lease.status.TenureEndsAt
	}
	c.lease.status.ExpiresAt = deadline
	return c.lease.status, nil
}

// ReleaseLease relinquishes ownership only. It never clears execution counts or
// external blockers. Stale/foreign tokens cannot release a successor's lease.
func (c *Core) ReleaseLease(a *Attachment, token Lease) error {
	c.mu.Lock()
	defer c.mu.Unlock()
	if !c.validLease(a, token) {
		return ErrDenied
	}
	c.lease = nil
	c.updateIdle()
	return nil
}
