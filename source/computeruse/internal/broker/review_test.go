package broker

import (
	"cercano/source/computeruse/payloads"
	"context"
	"fmt"
	"sync"
	"testing"
	"time"
)

func TestReviewSharedAuthority(t *testing.T) {
	entered, release := make(chan struct{}), make(chan struct{})
	calls := 0
	c, a, authority := setup(t, func(context.Context, Request) ([]byte, error) {
		calls++
		if calls == 2 {
			close(entered)
			<-release
		}
		return []byte("secret"), nil
	}, 8, time.Second)
	b, _ := c.Attach(id(2), authority, development(t))
	c.Dispatch(context.Background(), admit(t, c, b, 1))
	ticket := admit(t, c, b, 2)
	done := make(chan Status, 1)
	go func() { s, _ := c.Dispatch(context.Background(), ticket); done <- s }()
	<-entered
	c.ChangeBatch([]*Attachment{a, b}, func() { authority.in.OperationApproved = false })
	if _, err := c.Fetch(b, id(1)); err != ErrUnavailable {
		t.Error("shared stored payload remains Fetch-able")
	}
	close(release)
	if s := <-done; s != Unknown {
		t.Errorf("shared in-flight publication: got %v want Unknown", s)
	}
}

type fakeTimer struct{}

func (*fakeTimer) Stop() bool { return true }

type fakeRuntime struct {
	mu        sync.Mutex
	now       time.Time
	callbacks []func()
}

func (f *fakeRuntime) Now() time.Time { f.mu.Lock(); defer f.mu.Unlock(); return f.now }
func (f *fakeRuntime) AfterFunc(_ time.Duration, cb func()) payloads.Timer {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.callbacks = append(f.callbacks, cb)
	return &fakeTimer{}
}
func (f *fakeRuntime) advance(d time.Duration) {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.now = f.now.Add(d)
}
func (f *fakeRuntime) callback(n int) func() { f.mu.Lock(); defer f.mu.Unlock(); return f.callbacks[n] }
func withClock(t *testing.T, backend backendFunc) (*Core, *Attachment, *fakeRuntime) {
	t.Helper()
	c, a, _ := setup(t, backend, 8, time.Second)
	clock := &fakeRuntime{now: time.Unix(100, 0)}
	replacement, err := NewWithRuntime(c.limits, backend, c.payloads, clock)
	if err != nil {
		t.Fatal(err)
	}
	a, err = replacement.Attach(id(1), trusted(), development(t))
	if err != nil {
		t.Fatal(err)
	}
	return replacement, a, clock
}
func TestReviewWithheldTimer(t *testing.T) {
	for _, path := range []string{"Status", "Admit", "Dispatch", "late"} {
		t.Run(path, func(t *testing.T) {
			entered, release := make(chan struct{}), make(chan struct{})
			c, a, clock := withClock(t, func(context.Context, Request) ([]byte, error) {
				if path == "late" {
					close(entered)
					<-release
				}
				return []byte("secret"), nil
			})
			ticket := admit(t, c, a, 1)
			done := make(chan Status, 1)
			if path == "late" {
				go func() { s, _ := c.Dispatch(context.Background(), ticket); done <- s }()
				<-entered
				c.Cancel(a, id(1))
			} else {
				c.Dispatch(context.Background(), ticket)
			}
			clock.advance(time.Second - time.Nanosecond)
			if s, _ := c.Status(a, id(1)); s == Expired {
				t.Fatal("early expiry")
			}
			clock.advance(time.Nanosecond)
			var s Status
			switch path {
			case "Status":
				s, _ = c.Status(a, id(1))
			case "Admit":
				var ticket *Ticket
				ticket, s, _ = c.Admit(a, id(1), Request{})
				if ticket != nil {
					t.Fatal("replay")
				}
			case "Dispatch":
				s, _ = c.Dispatch(context.Background(), ticket)
			case "late":
				close(release)
				s = <-done
			}
			if s != Expired {
				t.Fatalf("exact deadline: %v", s)
			}
			clock.callback(0)() // stopped callback may still execute
			if a.records[id(1)].timer != nil {
				t.Fatal("retained timer")
			}
			if ticket, s, e := c.Admit(a, id(1), Request{}); ticket != nil || s != Expired || e != nil {
				t.Fatal("lost fence")
			}
		})
	}
}
func TestReviewActiveCleanupAndStaleCallback(t *testing.T) {
	c, a, clock := withClock(t, func(context.Context, Request) ([]byte, error) { return nil, nil })
	c.Dispatch(context.Background(), admit(t, c, a, 1))
	old := clock.callback(0)
	clock.advance(time.Second)
	old() // no status API traffic
	if a.records[id(1)].status != Expired || a.records[id(1)].timer != nil {
		t.Fatal("no active cleanup")
	}
	c.Dispatch(context.Background(), admit(t, c, a, 2))
	old()
	if a.records[id(2)].status != Observed {
		t.Fatal("stale callback touched other record")
	}
}

func TestReviewValueFormatting(t *testing.T) {
	c, a, _ := setup(t, func(context.Context, Request) ([]byte, error) { return nil, nil }, 2, time.Second)
	ticket := admit(t, c, a, 1)
	for _, v := range []any{ticket, *ticket, a, *a, c, *c} {
		for _, verb := range []string{"%+v", "%#v", "%v"} {
			got := fmt.Sprintf(verb, v)
			if got != "broker.Ticket{redacted}" && got != "broker.Attachment{redacted}" && got != "broker.Core{redacted}" {
				t.Errorf("unsafe format %s: %s", verb, got)
			}
		}
	}
}

func TestReviewInvalidBatchAndForeignCapabilities(t *testing.T) {
	backend := backendFunc(func(context.Context, Request) ([]byte, error) { return []byte("private"), nil })
	c, a, _ := setup(t, backend, 8, time.Second)
	foreign, b, _ := setup(t, backend, 8, time.Second)
	detached, _ := c.Attach(id(3), trusted(), development(t))
	c.Detach(detached)
	ticket := admit(t, c, a, 1)
	c.Dispatch(context.Background(), ticket)
	pending := admit(t, c, a, 2)
	for _, list := range [][]*Attachment{nil, {a, nil}, {a, b}, {a, detached}} {
		called := false
		if err := c.ChangeBatch(list, func() { called = true }); err != ErrDenied || called {
			t.Fatal("invalid batch mutated", err)
		}
		if s, _ := c.Status(a, id(2)); s != Admitted {
			t.Fatal("partial invalidation")
		}
		if _, err := c.Fetch(a, id(1)); err != nil {
			t.Fatal("partial payload deletion")
		}
	}
	if err := c.ChangeBatch([]*Attachment{a}, nil); err != ErrDenied {
		t.Fatal(err)
	}
	if _, _, err := foreign.Admit(a, id(3), Request{}); err != ErrDenied {
		t.Fatal(err)
	}
	if _, err := foreign.Dispatch(context.Background(), pending); err != ErrDenied {
		t.Fatal(err)
	}
	if _, err := foreign.Status(a, id(1)); err != ErrDenied {
		t.Fatal(err)
	}
	if _, err := foreign.Fetch(a, id(1)); err != ErrDenied {
		t.Fatal(err)
	}
	if err := foreign.ACK(a, id(1)); err != ErrDenied {
		t.Fatal(err)
	}
	if err := foreign.Cancel(a, id(2)); err != ErrDenied {
		t.Fatal(err)
	}
	if err := foreign.Detach(a); err != ErrDenied {
		t.Fatal(err)
	}
	if err := foreign.Change(a, func() { t.Error("foreign mutation") }); err != ErrDenied {
		t.Fatal(err)
	}
	calls := 0
	if err := c.ChangeBatch([]*Attachment{a, a}, func() { calls++ }); err != nil || calls != 1 {
		t.Fatal("duplicate batch", err, calls)
	}
	if s, _ := c.Dispatch(context.Background(), pending); s != NotDispatched {
		t.Fatal(s)
	}
}
func TestReviewPayloadPublicationCapacity(t *testing.T) {
	calls := 0
	data := make([]byte, 1025)
	data[0] = 42
	c, a, _ := setup(t, func(context.Context, Request) ([]byte, error) { calls++; return data, nil }, 2, time.Second)
	ticket := admit(t, c, a, 1)
	if s, e := c.Dispatch(context.Background(), ticket); s != Unknown || e != nil {
		t.Fatal(s, e)
	}
	if _, e := c.Fetch(a, id(1)); e != ErrUnavailable {
		t.Fatal(e)
	}
	if ticket, s, e := c.Admit(a, id(1), Request{}); ticket != nil || s != Unknown || e != nil {
		t.Fatal("lost publication fence")
	}
	c.Dispatch(context.Background(), ticket)
	if calls != 1 {
		t.Fatal("redispatched")
	}
	for _, b := range data {
		if b != 0 {
			t.Fatal("uncleared buffer")
		}
	}
}
