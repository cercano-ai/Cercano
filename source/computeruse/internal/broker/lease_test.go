package broker

import (
	"context"
	"fmt"
	"strings"
	"testing"
	"time"
)

func leaseCore(t *testing.T, f backendFunc) (*Core, *Attachment, *fakeRuntime) {
	t.Helper()
	old, _, clock := withClock(t, f)
	l := old.limits
	l.LeaseDuration, l.LeaseMaxTenure = 2*time.Second, 5*time.Second
	c, err := NewWithRuntime(l, f, old.payloads, clock)
	if err != nil {
		t.Fatal(err)
	}
	a, err := c.Attach(id(1), trusted(), development(t))
	if err != nil {
		t.Fatal(err)
	}
	quiet(t, c, LifecycleBlockers{HelpersQuiescent: true})
	return c, a, clock
}
func acquire(t *testing.T, c *Core, a *Attachment) Lease {
	t.Helper()
	token, err := c.AcquireLease(a)
	if err != nil {
		t.Fatal(err)
	}
	return token
}
func TestLeaseConfiguration(t *testing.T) {
	c, a, _ := withClock(t, func(context.Context, Request) ([]byte, error) { return nil, nil })
	if _, e := c.AcquireLease(a); e != ErrUnavailable {
		t.Fatal(e)
	}
	for _, pair := range [][2]time.Duration{{-1, 1}, {0, 1}, {1, 0}, {2, 1}, {1, -1}} {
		l := c.limits
		l.LeaseDuration, l.LeaseMaxTenure = pair[0], pair[1]
		if _, e := NewWithRuntime(l, c.backend, c.payloads, c.runtime); e != ErrInvalid {
			t.Fatal(pair, e)
		}
	}
}
func TestLeaseCapabilitiesAndInvalidation(t *testing.T) {
	c, a, _ := leaseCore(t, func(context.Context, Request) ([]byte, error) { return nil, nil })
	b, e := c.Attach(id(2), trusted(), development(t))
	if e != nil {
		t.Fatal(e)
	}
	foreign, fa, _ := leaseCore(t, func(context.Context, Request) ([]byte, error) { return nil, nil })
	token := acquire(t, c, a)
	copyToken := token
	if _, e = c.AcquireLease(b); e != ErrBusy {
		t.Fatal(e)
	}
	if _, e = c.AcquireLease(a); e != ErrBusy {
		t.Fatal(e)
	}
	copiedAttachment := *a
	for _, bad := range []struct {
		core  *Core
		a     *Attachment
		token Lease
	}{{c, a, Lease{}}, {c, b, token}, {foreign, fa, token}, {c, &copiedAttachment, token}, {c, a, Lease{marker: &leaseMarker{live: 1}}}} {
		if bad.core.ValidateLease(bad.a, bad.token) != ErrDenied {
			t.Fatal("invalid accepted")
		}
		if bad.core.ReleaseLease(bad.a, bad.token) != ErrDenied {
			t.Fatal("invalid released")
		}
		if _, e := bad.core.RenewLease(bad.a, bad.token); e != ErrDenied {
			t.Fatal("invalid renewed")
		}
	}
	if e = c.ValidateLease(a, copyToken); e != nil {
		t.Fatal(e)
	}
	quiet(t, c, LifecycleBlockers{HelpersQuiescent: true})
	if _, e = c.AcquireLease(b); e != ErrBusy {
		t.Fatal("snapshot erased lease", e)
	}
	if e = c.ReleaseLease(a, copyToken); e != nil {
		t.Fatal(e)
	}
	successor := acquire(t, c, b)
	if c.ReleaseLease(a, token) != ErrDenied || c.ValidateLease(b, successor) != nil {
		t.Fatal("stale token affected successor")
	}
	if e = c.ChangeBatch([]*Attachment{a, b, a}, func() {}); e != nil {
		t.Fatal(e)
	}
	if c.ValidateLease(b, successor) != ErrDenied {
		t.Fatal("change retained lease")
	}
	token = acquire(t, c, a)
	if e = c.Detach(a); e != nil {
		t.Fatal(e)
	}
	if c.ValidateLease(a, token) != ErrDenied {
		t.Fatal("detach retained lease")
	}
	acquire(t, c, b)
}
func TestLeaseExactDeadlines(t *testing.T) {
	c, a, clock := leaseCore(t, func(context.Context, Request) ([]byte, error) { return nil, nil })
	token := acquire(t, c, a)
	original, e := c.LeaseStatus(a, token)
	if e != nil {
		t.Fatal(e)
	}
	for i := 0; i < 4; i++ {
		clock.advance(time.Second)
		s, e := c.RenewLease(a, token)
		if e != nil {
			t.Fatal(e)
		}
		if s.TenureEndsAt != original.TenureEndsAt || s.ExpiresAt.After(original.TenureEndsAt) {
			t.Fatal(s)
		}
	}
	clock.advance(time.Second - time.Nanosecond)
	if c.ValidateLease(a, token) != nil {
		t.Fatal("early expiry")
	}
	clock.advance(time.Nanosecond)
	if _, e = c.RenewLease(a, token); e != ErrDenied {
		t.Fatal("max tenure revived", e)
	}
	successor := acquire(t, c, a)
	if c.ReleaseLease(a, token) != ErrDenied {
		t.Fatal("stale release")
	}
	clock.advance(2*time.Second - time.Nanosecond)
	if c.ValidateLease(a, successor) != nil {
		t.Fatal("early expiry")
	}
	clock.advance(time.Nanosecond)
	if c.ValidateLease(a, successor) != ErrDenied {
		t.Fatal("exact expiry")
	}
	if len(clock.callbacks) != 0 {
		t.Fatal("lease scheduled timer")
	}
	acquire(t, c, a)
}
func TestLeaseBlockedActualExecution(t *testing.T) {
	for _, detach := range []bool{false, true} {
		entered, release := make(chan struct{}), make(chan struct{})
		c, a, clock := leaseCore(t, func(context.Context, Request) ([]byte, error) { close(entered); <-release; return nil, nil })
		b, e := c.Attach(id(2), trusted(), development(t))
		if e != nil {
			t.Fatal(e)
		}
		token := acquire(t, c, a)
		ticket := admit(t, c, a, 1)
		done := make(chan struct{})
		go func() { c.Dispatch(context.Background(), ticket); close(done) }()
		<-entered
		c.Cancel(a, id(1))
		if detach {
			c.Detach(a)
		} else {
			c.ReleaseLease(a, token)
		}
		clock.advance(time.Hour)
		c.Status(a, id(1)) // terminal detail expiry is not actual completion
		quiet(t, c, LifecycleBlockers{HelpersQuiescent: true})
		if _, e = c.AcquireLease(b); e != ErrBusy {
			t.Fatal("cancel/detach hid execution", e)
		}
		close(release)
		<-done
		quiet(t, c, LifecycleBlockers{})
		if _, e = c.AcquireLease(b); e != ErrBusy {
			t.Fatal("unknown helper", e)
		}
		for _, block := range []LifecycleBlockers{{HelpersQuiescent: true, Leases: 1}, {HelpersQuiescent: true, OtherActivity: 1}} {
			quiet(t, c, block)
			if _, e = c.AcquireLease(b); e != ErrBusy {
				t.Fatal(e)
			}
		}
		quiet(t, c, LifecycleBlockers{HelpersQuiescent: true})
		acquire(t, c, b)
	}
}
func TestLeaseIdleDrainRace(t *testing.T) {
	for i := 0; i < 50; i++ {
		c, a, clock := leaseCore(t, func(context.Context, Request) ([]byte, error) { return nil, nil })
		token := acquire(t, c, a)
		clock.advance(time.Hour)
		drainWant(t, c, false) // attachment still active after expiry
		start := make(chan struct{})
		done := make(chan struct{})
		go func() { <-start; c.Detach(a); close(done) }()
		close(start)
		_, e := c.RenewLease(a, token)
		if e != ErrDenied {
			t.Fatal(e)
		}
		<-done
		clock.advance(time.Second)
		drainWant(t, c, true)
		if _, e := c.AcquireLease(a); e != ErrDraining {
			t.Fatal(e)
		}
	}
}
func TestLeaseFormatting(t *testing.T) {
	c, a, _ := leaseCore(t, func(context.Context, Request) ([]byte, error) { return nil, nil })
	token := acquire(t, c, a)
	for _, v := range []any{token, &token, Lease{}} {
		for _, verb := range []string{"%v", "%+v", "%#v", "%s", "%q", "%x", "%X"} {
			got := fmt.Sprintf(verb, v)
			if got != "broker.Lease{redacted}" || strings.Contains(got, "0x") {
				t.Fatal(got)
			}
		}
	}
}

func TestLeaseConcurrentAcquisition(t *testing.T) {
	for i := 0; i < 100; i++ {
		c, a, _ := leaseCore(t, func(context.Context, Request) ([]byte, error) { return nil, nil })
		b, e := c.Attach(id(2), trusted(), development(t))
		if e != nil {
			t.Fatal(e)
		}
		start := make(chan struct{})
		results := make(chan error, 2)
		for _, owner := range []*Attachment{a, b} {
			go func() { <-start; _, e := c.AcquireLease(owner); results <- e }()
		}
		close(start)
		one, two := <-results, <-results
		if !((one == nil && two == ErrBusy) || (two == nil && one == ErrBusy)) {
			t.Fatal(one, two)
		}
	}
}
func TestLeaseGrantsNoObservationAuthority(t *testing.T) {
	c, _, _ := leaseCore(t, func(context.Context, Request) ([]byte, error) { t.Fatal("unauthorized backend"); return nil, nil })
	a, e := c.Attach(id(2), &auth{}, development(t))
	if e != nil {
		t.Fatal(e)
	}
	token := acquire(t, c, a)
	if c.ValidateLease(a, token) != nil {
		t.Fatal("coordination invalid")
	}
	if _, _, e := c.Admit(a, id(1), Request{}); e != ErrDenied {
		t.Fatal("lease granted observation", e)
	}
}
