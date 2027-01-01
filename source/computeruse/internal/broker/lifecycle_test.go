package broker

import (
	"context"
	"testing"
	"time"
)

func drainWant(t *testing.T, c *Core, want bool) {
	t.Helper()
	got, err := c.TryBeginIdleDrain(time.Second)
	if err != nil || got != want {
		t.Fatalf("drain = %v, %v; want %v", got, err, want)
	}
}
func quiet(t *testing.T, c *Core, b LifecycleBlockers) {
	t.Helper()
	if err := c.SetLifecycleBlockers(b); err != nil {
		t.Fatal(err)
	}
}
func TestIdleBoundaryAndBlockers(t *testing.T) {
	for _, b := range []LifecycleBlockers{{}, {HelpersQuiescent: true, Leases: 1}, {HelpersQuiescent: true, OtherActivity: 1}} {
		c, a, clock := withClock(t, func(context.Context, Request) ([]byte, error) { return nil, nil })
		c.Detach(a)
		clock.advance(time.Hour)
		drainWant(t, c, false) // default helper knowledge is unknown
		quiet(t, c, LifecycleBlockers{HelpersQuiescent: true})
		clock.advance(time.Second - time.Nanosecond)
		drainWant(t, c, false)
		quiet(t, c, b)
		clock.advance(time.Hour)
		drainWant(t, c, false)
		quiet(t, c, LifecycleBlockers{HelpersQuiescent: true})
		for _, invalid := range []LifecycleBlockers{{Leases: -1}, {OtherActivity: -1}} {
			if c.SetLifecycleBlockers(invalid) != ErrInvalid {
				t.Fatal("negative accepted")
			}
		}
		for _, d := range []time.Duration{0, -1} {
			if _, e := c.TryBeginIdleDrain(d); e != ErrInvalid {
				t.Fatal(e)
			}
		}
		clock.advance(time.Second - time.Nanosecond)
		quiet(t, c, LifecycleBlockers{HelpersQuiescent: true}) // identical update does not refresh
		c.Detach(a)                                            // repeated detach does not refresh
		drainWant(t, c, false)
		clock.advance(time.Nanosecond)
		drainWant(t, c, true)
		drainWant(t, c, true)
		if c.SetLifecycleBlockers(b) != ErrDraining {
			t.Fatal("update after drain")
		}
		if _, e := c.Attach(id(2), trusted(), development(t)); e != ErrDraining {
			t.Fatal(e)
		}
		if _, _, e := c.Admit(a, id(2), Request{}); e != ErrDraining {
			t.Fatal(e)
		}
		if _, e := c.Dispatch(context.Background(), nil); e != ErrDraining {
			t.Fatal(e)
		}
	}
}
func TestIdleBlockedExecutionSurvivesTerminalStatus(t *testing.T) {
	for _, expire := range []bool{false, true} {
		entered, release := make(chan struct{}), make(chan struct{})
		data := []byte("private result")
		c, a, clock := withClock(t, func(context.Context, Request) ([]byte, error) { close(entered); <-release; return data, nil })
		quiet(t, c, LifecycleBlockers{HelpersQuiescent: true})
		ticket := admit(t, c, a, 1)
		done := make(chan Status, 1)
		go func() { s, _ := c.Dispatch(context.Background(), ticket); done <- s }()
		<-entered
		if s, e := c.Dispatch(context.Background(), ticket); s != Dispatched || e != nil {
			t.Fatal(s, e)
		}
		c.Cancel(a, id(1))
		if expire {
			clock.advance(time.Second)
			if s, _ := c.Status(a, id(1)); s != Expired {
				t.Fatal(s)
			}
		}
		c.Detach(a)
		c.Detach(a)
		clock.advance(time.Hour)
		drainWant(t, c, false)
		if c.executions != 1 || c.activeAttachments != 0 {
			t.Fatal("incorrect accounting")
		}
		close(release)
		<-done
		for _, v := range data {
			if v != 0 {
				t.Fatal("late buffer not cleared")
			}
		}
		if _, e := c.payloads.Get(key(a, id(1))); e == nil {
			t.Fatal("late publication")
		}
		if c.executions != 0 {
			t.Fatal("execution retained")
		}
		drainWant(t, c, false)
		quiet(t, c, LifecycleBlockers{})
		clock.advance(time.Hour)
		drainWant(t, c, false) // returned Observe is not helper confirmation
		quiet(t, c, LifecycleBlockers{HelpersQuiescent: true})
		clock.advance(time.Second)
		drainWant(t, c, true)
	}
}
func TestIdleTwoClientsAndTerminalReads(t *testing.T) {
	c, a, clock := withClock(t, func(context.Context, Request) ([]byte, error) { return []byte("result"), nil })
	b, e := c.Attach(id(2), trusted(), development(t))
	if e != nil {
		t.Fatal(e)
	}
	quiet(t, c, LifecycleBlockers{HelpersQuiescent: true})
	ticket := admit(t, c, b, 1)
	c.Dispatch(context.Background(), ticket)
	c.Dispatch(context.Background(), ticket)
	c.Detach(a)
	clock.advance(time.Hour)
	c.Status(b, id(1))
	c.ACK(b, id(1))
	drainWant(t, c, false)
	c.Detach(b)
	since := c.idleSince
	clock.advance(time.Second)
	c.Status(b, id(1))
	c.ACK(b, id(1))
	c.Admit(b, id(1), Request{})
	c.Dispatch(context.Background(), ticket)
	if c.idleSince != since || c.operations != 1 || len(b.records) != 1 || c.executions != 0 {
		t.Fatal("reads/fences changed activity")
	}
	drainWant(t, c, true)
	if len(b.records) != 1 || len(c.attachments) != 2 {
		t.Fatal("drain deleted fences")
	}
}
func TestIdleAttachDrainRace(t *testing.T) {
	for i := 0; i < 100; i++ {
		c, a, clock := withClock(t, func(context.Context, Request) ([]byte, error) { return nil, nil })
		c.Detach(a)
		quiet(t, c, LifecycleBlockers{HelpersQuiescent: true})
		clock.advance(time.Second)
		start := make(chan struct{})
		attached := make(chan error, 1)
		drained := make(chan bool, 1)
		go func() { <-start; _, e := c.Attach(id(2), trusted(), development(t)); attached <- e }()
		go func() {
			<-start
			ok, e := c.TryBeginIdleDrain(time.Second)
			if e != nil {
				t.Error(e)
			}
			drained <- ok
		}()
		close(start)
		e, ok := <-attached, <-drained
		if (ok && e != ErrDraining) || (!ok && e != nil) {
			t.Fatalf("attach %v drain %v", e, ok)
		}
	}
}
