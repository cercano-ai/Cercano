package broker

import (
	"cercano/source/computeruse/authorization"
	pb "cercano/source/computeruse/gen/development"
	"context"
	"errors"
	"testing"
	"time"
)

type readinessFunc func() (pb.ObservationSupport, pb.ObservationAvailability, error)

func (f readinessFunc) ReadReadiness() (pb.ObservationSupport, pb.ObservationAvailability, error) {
	return f()
}
func TestReadinessBoundedSnapshot(t *testing.T) {
	c, a, _ := setup(t, func(context.Context, Request) ([]byte, error) { t.Error("backend called"); return nil, nil }, 1, time.Minute)
	other, foreign, _ := setup(t, func(context.Context, Request) ([]byte, error) { return nil, nil }, 1, time.Minute)
	_ = other
	for _, h := range []*Attachment{nil, {}, foreign} {
		if _, err := c.GetReadiness(h); !errors.Is(err, ErrDenied) {
			t.Fatal(err)
		}
	}
	r, e := c.GetReadiness(a)
	if e != nil || r.GetSupport() != 0 || r.GetAvailability() != 0 {
		t.Fatal(r, e)
	}
	beforeIdle, beforeEligible, beforeActive, beforeExecutions, beforeBlockers := c.idleSince, c.idleEligible, c.activeAttachments, c.executions, c.blockers
	for _, v := range []struct {
		s   pb.ObservationSupport
		a   pb.ObservationAvailability
		err error
		ws  pb.ObservationSupport
		wa  pb.ObservationAvailability
	}{
		{0, 0, nil, 0, 0}, {1, 1, nil, 1, 1}, {1, 2, nil, 1, 2}, {2, 2, nil, 2, 2}, {2, 1, nil, 0, 0}, {99, 1, nil, 0, 0}, {1, 99, nil, 0, 0}, {-1, 1, nil, 0, 0}, {1, -1, nil, 0, 0}, {0, 1, nil, 0, 1}, {1, 0, nil, 1, 0}, {1, 1, errors.New("PRIVATE diagnostic"), 0, 0},
	} {
		reads := 0
		c.readiness = readinessFunc(func() (pb.ObservationSupport, pb.ObservationAvailability, error) {
			reads++
			if c.mu.TryLock() {
				c.mu.Unlock()
				t.Fatal("source read outside core mutex")
			}
			return v.s, v.a, v.err
		})
		for _, h := range []*Attachment{nil, {}, foreign} {
			if _, err := c.GetReadiness(h); !errors.Is(err, ErrDenied) {
				t.Fatal(err)
			}
		}
		if reads != 0 {
			t.Fatal("source read before membership validation")
		}
		for i := 0; i < 5; i++ {
			r, e := c.GetReadiness(a)
			if e != nil || r.GetSupport() != v.ws || r.GetAvailability() != v.wa {
				t.Fatal(r, e, v)
			}
		}
		if reads != 5 {
			t.Fatal(reads)
		}
	}
	if beforeIdle != c.idleSince || beforeEligible != c.idleEligible || beforeActive != c.activeAttachments || beforeExecutions != c.executions || beforeBlockers != c.blockers || c.operations != 0 || len(a.records) != 0 {
		t.Fatal("readiness mutated state")
	}
	// Loss and recovery use the all-affected fence and never revive old tickets.
	ticket := admit(t, c, a, 1)
	if e := c.ChangeBatch([]*Attachment{a}, func() {
		c.readiness = readinessFunc(func() (pb.ObservationSupport, pb.ObservationAvailability, error) { return 1, 2, nil })
	}); e != nil {
		t.Fatal(e)
	}
	if e := c.ChangeBatch([]*Attachment{a}, func() {
		c.readiness = readinessFunc(func() (pb.ObservationSupport, pb.ObservationAvailability, error) { return 1, 1, nil })
	}); e != nil {
		t.Fatal(e)
	}
	st, e := c.Dispatch(context.Background(), ticket)
	if e != nil || st != NotDispatched {
		t.Fatal(st, e)
	}
	if e := c.Detach(a); e != nil {
		t.Fatal(e)
	}
	if _, e := c.GetReadiness(a); !errors.Is(e, ErrDenied) {
		t.Fatal(e)
	}
}

// Snapshot must never be queried with an invented target or operation approval.
type noReadinessAuthority struct{}

func (noReadinessAuthority) Snapshot(Request) authorization.Input {
	panic("readiness queried operation authority")
}
func TestReadinessDoesNotEvaluateOperationAuthority(t *testing.T) {
	c, _, _ := setup(t, func(context.Context, Request) ([]byte, error) { t.Fatal("backend"); return nil, nil }, 1, time.Minute)
	a, e := c.Attach([32]byte{9}, noReadinessAuthority{}, development(t))
	if e != nil {
		t.Fatal(e)
	}
	c.readiness = readinessFunc(func() (pb.ObservationSupport, pb.ObservationAvailability, error) { return 1, 1, nil })
	r, e := c.GetReadiness(a)
	if e != nil || r.GetSupport() != 1 || r.GetAvailability() != 1 {
		t.Fatal(r, e)
	}
}
