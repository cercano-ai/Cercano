// Package startup coordinates detached first-client startup through trusted platform seams.
package startup

import (
	"context"
	"errors"
	"fmt"
	"io"
	"time"
)

var (
	ErrInvalid  = errors.New("startup: invalid configuration")
	ErrScope    = errors.New("startup: scope not validated")
	ErrPlatform = errors.New("startup: platform outcome uncertain")
	ErrStopped  = errors.New("startup: caller wait ended")
	ErrLimit    = errors.New("startup: observation limit reached")
)

type Outcome uint8

const (
	Uncertain Outcome = iota
	Absent
	Starting
	ReadyCompatible
	Incompatible
	Unsafe
)

// Incarnation is an opaque trusted-platform identity, never a wire authority assertion.
type Incarnation [32]byte

func (Incarnation) Format(s fmt.State, _ rune) {
	_, _ = io.WriteString(s, "startup.Incarnation{redacted}")
}

type Observation struct {
	Outcome     Outcome
	Incarnation Incarnation
}

// Platform is bound by trusted composition to ONE selected runtime scope, not
// caller labels. ValidateScope must establish its native authority. All methods
// must honor context promptly; Release must be bounded. Implementations must be
// concurrency safe. Errors are never propagated verbatim.
//
// Probe/Wait must authenticate readiness, bind it to the scope and incarnation,
// and negotiate compatibility. Connection/authentication failure is NOT Absent.
// Absent requires positive platform evidence of no live owner AND no outstanding
// launch reservation. Wait waits for a change (or revalidates readiness), not a
// busy poll. No endpoint, credential or process handle crosses this boundary.
type Platform interface {
	ValidateScope(context.Context) error
	Probe(context.Context) (Observation, error)
	Exclude(context.Context) (Exclusion, error)
	Wait(context.Context, Incarnation) (Observation, error)
}

// Exclusion is interprocess and scope-bound, not a per-client Go mutex.
// Probe rechecks authoritative discovery while exclusion is held.
// LaunchDetached atomically reserves an incarnation BEFORE attempting spawn.
// Reservation must be continuous while ANY launch-capable continuation or broker
// can publish/serve, including across release, cancellation and launcher death.
// Selected Darwin mechanism: inherited kernel lifetime flock, not durable orphan
// records. A broker adopts ownership before publishing and retains it until exit.
// Pre-fork launcher death with no surviving continuation may release kernel
// ownership. Spawn/endpoint errors alone NEVER prove absence. Trusted native
// evidence must establish no owner and no launch-capable continuation.
// Context bounds admission/wait only: it must NEVER own the child lifetime.
// Release drops startup exclusion only, never reservation or broker ownership.
type Exclusion interface {
	Probe(context.Context) (Observation, error)
	LaunchDetached(context.Context) (Incarnation, error)
	Release()
}

type Limits struct {
	Timeout      time.Duration
	Observations int
}

type Coordinator struct {
	platform Platform
	limits   Limits
}

// New requires explicit caller-wait bounds, not broker idle or recovery timings.
func New(p Platform, limits Limits) (*Coordinator, error) {
	if p == nil || limits.Timeout <= 0 || limits.Timeout > 5*time.Minute || limits.Observations < 1 || limits.Observations > 1024 {
		return nil, ErrInvalid
	}
	return &Coordinator{p, limits}, nil
}

// Ensure makes at most one launch attempt. Once any candidate has been seen,
// disappearance is uncertain, never permission to launch a replacement.
// Result is the last classification; ReadyCompatible is not attachment or consent.
func (c *Coordinator) Ensure(parent context.Context) (Observation, error) {
	ctx, cancel := context.WithTimeout(parent, c.limits.Timeout)
	defer cancel()
	unknown := Observation{Outcome: Uncertain}
	if ctx.Err() != nil {
		return unknown, ErrStopped
	}
	if err := c.platform.ValidateScope(ctx); err != nil {
		return unknown, ErrScope
	}
	if ctx.Err() != nil {
		return unknown, ErrStopped
	}
	o, err := c.platform.Probe(ctx)
	if ctx.Err() != nil {
		return unknown, ErrStopped
	}
	if err != nil || !valid(o) {
		return unknown, ErrPlatform
	}
	if o.Outcome == Absent {
		o, err = c.start(ctx)
		if err != nil {
			return o, err
		}
	}
	expected := o.Incarnation
	for n := 0; ; n++ {
		if ctx.Err() != nil {
			return o, ErrStopped
		}
		if o.Outcome != Starting {
			return o, nil
		}
		if n >= c.limits.Observations {
			return o, ErrLimit
		}
		next, err := c.platform.Wait(ctx, expected)
		if ctx.Err() != nil {
			return o, ErrStopped
		}
		if err != nil || !valid(next) || next.Outcome == Absent || (next.Incarnation != (Incarnation{}) && next.Incarnation != expected) {
			return unknown, ErrPlatform
		}
		o = next
	}
}

func (c *Coordinator) start(ctx context.Context) (Observation, error) {
	unknown := Observation{Outcome: Uncertain}
	guard, err := c.platform.Exclude(ctx)
	if guard != nil {
		defer guard.Release()
	}
	if ctx.Err() != nil {
		return unknown, ErrStopped
	}
	if err != nil || guard == nil {
		return unknown, ErrPlatform
	}
	o, err := guard.Probe(ctx)
	if ctx.Err() != nil {
		return unknown, ErrStopped
	}
	if err != nil || !valid(o) {
		return unknown, ErrPlatform
	}
	if o.Outcome != Absent {
		return o, nil
	}
	// No retry, including an error after a possibly successful spawn.
	id, err := guard.LaunchDetached(ctx)
	if err != nil || id == (Incarnation{}) {
		return unknown, ErrPlatform
	}
	o = Observation{Outcome: Starting, Incarnation: id}
	if ctx.Err() != nil {
		return o, ErrStopped
	}
	return o, nil
}

func valid(o Observation) bool {
	switch o.Outcome {
	case Absent:
		return o.Incarnation == (Incarnation{})
	case Starting, ReadyCompatible, Incompatible:
		return o.Incarnation != (Incarnation{})
	case Uncertain, Unsafe:
		return true
	default:
		return false
	}
}
