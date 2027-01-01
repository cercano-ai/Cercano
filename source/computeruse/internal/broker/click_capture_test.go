package broker

import (
	"context"
	"crypto/sha256"
	"fmt"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

func clickCore(t *testing.T, count, labelBytes int) (*Core, *Attachment, *fakeRuntime) {
	t.Helper()
	backend := backendFunc(func(context.Context, Request) ([]byte, error) {
		t.Error("capture seam called observation backend")
		return nil, nil
	})
	base, _, _ := setup(t, backend, 2, time.Second)
	limits := base.limits
	limits.ClickCaptures, limits.ClickCaptureLabelBytes = count, labelBytes
	clock := &fakeRuntime{now: time.Unix(100, 0)}
	c, err := NewWithRuntime(limits, backend, base.payloads, clock)
	if err != nil {
		t.Fatal(err)
	}
	a, err := c.Attach(id(1), trusted(), development(t))
	if err != nil {
		t.Fatal(err)
	}
	return c, a, clock
}

var testClick = clickCapture{id: "private-id", session: "private-session", process: 1234, window: 5678, width: 60, height: 50}

func testClickKey(m clickCapture) [32]byte { return sha256.Sum256([]byte(m.id)) }

// Test-only wrappers provide the lock normally owned by trusted composition.
func registerClick(c *Core, a *Attachment, m clickCapture, startedAt, deadline time.Time) error {
	c.mu.Lock()
	defer c.mu.Unlock()
	return c.registerClickCaptureLocked(a, m, startedAt, deadline)
}

func consumeClick(c *Core, ctx context.Context, a *Attachment, m clickCapture) error {
	c.mu.Lock()
	defer c.mu.Unlock()
	return c.consumeClickCaptureLocked(ctx, a, m, c.runtime.Now())
}

func TestClickCaptureRequestStartValidation(t *testing.T) {
	for _, tc := range []struct {
		name  string
		delay time.Duration
		start func(time.Time) time.Time
		want  error
	}{
		{name: "zero start", start: func(time.Time) time.Time { return time.Time{} }, want: ErrInvalid},
		{name: "future start", start: func(now time.Time) time.Time { return now.Add(time.Nanosecond) }, want: ErrInvalid},
		{name: "start equals now"},
		{name: "just before cap", delay: 20*time.Second - time.Nanosecond},
		{name: "at cap", delay: 20 * time.Second, want: ErrInvalid},
		{name: "after cap", delay: 20*time.Second + time.Nanosecond, want: ErrInvalid},
	} {
		t.Run(tc.name, func(t *testing.T) {
			c, a, clock := clickCore(t, 1, 16)
			start := clock.Now()
			if tc.start != nil {
				start = tc.start(start)
			}
			clock.advance(tc.delay)
			if err := registerClick(c, a, testClick, start, clock.Now().Add(time.Minute)); err != tc.want {
				t.Fatalf("publication: got %v want %v", err, tc.want)
			}
			if tc.want != nil && (len(c.clickCaptures) != 0 || len(clock.callbacks) != 0) {
				t.Fatal("invalid publication retained a fence or scheduled cleanup")
			}
		})
	}
}

func TestClickCaptureEffectiveDeadline(t *testing.T) {
	for _, tc := range []struct {
		name     string
		producer time.Duration
		expires  time.Duration
	}{
		{name: "age cap", producer: time.Minute, expires: 20 * time.Second},
		{name: "earlier producer deadline", producer: 12 * time.Second, expires: 12 * time.Second},
	} {
		t.Run(tc.name, func(t *testing.T) {
			c, a, clock := clickCore(t, 3, 32)
			start := clock.Now()
			const publicationDelay = 10 * time.Second
			clock.advance(publicationDelay)
			before, at, cleanup := testClick, testClick, testClick
			before.id, at.id, cleanup.id = "before", "at", "cleanup"
			for _, m := range []clickCapture{before, at, cleanup} {
				if err := registerClick(c, a, m, start, start.Add(tc.producer)); err != nil {
					t.Fatal(err)
				}
			}
			clock.advance(tc.expires - publicationDelay - time.Nanosecond)
			if err := consumeClick(c, context.Background(), a, before); err != nil {
				t.Fatalf("admission 1ns before expiry: %v", err)
			}
			clock.advance(time.Nanosecond)
			if err := consumeClick(c, context.Background(), a, at); err != ErrDenied {
				t.Fatalf("admission at expiry with delayed cleanup: %v", err)
			}
			clock.callback(1)() // Delayed callback after admission retired the details.
			clock.callback(2)() // Active cleanup at expiry with no admission attempt.
			for _, m := range []clickCapture{before, at, cleanup} {
				if c.clickCaptures[testClickKey(m)] != nil {
					t.Fatal("retired capture retained live details")
				}
				fresh := clock.Now()
				if err := registerClick(c, a, m, fresh, fresh.Add(time.Minute)); err != ErrDenied {
					t.Fatalf("retired ID reopened: %v", err)
				}
			}
		})
	}
}

func TestClickCaptureConcurrentAttemptsAndReplay(t *testing.T) {
	c, a, clock := clickCore(t, 2, 16)
	start := clock.Now()
	deadline := start.Add(time.Second)
	if err := registerClick(c, a, testClick, start, deadline); err != nil {
		t.Fatal(err)
	}
	if err := registerClick(c, a, testClick, start, deadline); err != ErrDenied {
		t.Fatalf("duplicate publication: %v", err)
	}
	var won atomic.Int32
	var wg sync.WaitGroup
	for range 40 {
		wg.Go(func() {
			switch err := consumeClick(c, context.Background(), a, testClick); err {
			case nil:
				won.Add(1)
			case ErrDenied:
			default:
				t.Errorf("attempt: %v", err)
			}
		})
	}
	wg.Wait()
	if won.Load() != 1 {
		t.Fatalf("admitted %d attempts", won.Load())
	}
	clock.advance(time.Second)
	clock.callback(0)() // A delayed/stopped callback cannot erase the fence.
	if err := registerClick(c, a, testClick, clock.Now(), clock.Now().Add(time.Second)); err != ErrDenied {
		t.Fatalf("republication after consumption and expiry: %v", err)
	}
}

func TestClickCaptureCancellation(t *testing.T) {
	c, a, clock := clickCore(t, 1, 16)
	if err := registerClick(c, a, testClick, clock.Now(), clock.Now().Add(time.Second)); err != nil {
		t.Fatal(err)
	}
	ctx, cancel := context.WithCancel(context.Background())
	started, done := make(chan struct{}), make(chan error, 1)
	c.mu.Lock()
	go func() {
		close(started)
		done <- consumeClick(c, ctx, a, testClick)
	}()
	<-started
	cancel()
	c.mu.Unlock()
	if err := <-done; err != context.Canceled {
		t.Fatalf("cancellation before admission: %v", err)
	}
	work, stop := context.WithCancel(context.Background())
	defer stop()
	if err := consumeClick(c, work, a, testClick); err != nil {
		t.Fatalf("previous cancellation consumed capture: %v", err)
	}
	stop() // No outcome is reported; cancellation cannot restore the capture.
	if err := consumeClick(c, context.Background(), a, testClick); err != ErrDenied {
		t.Fatalf("retry after admission and cancellation: %v", err)
	}
}

func TestClickCaptureScopeAndInvalidation(t *testing.T) {
	c, a, clock := clickCore(t, 3, 16)
	b, err := c.Attach(id(1), trusted(), development(t)) // Same client, different attachment.
	if err != nil {
		t.Fatal(err)
	}
	foreign, outside, _ := clickCore(t, 1, 16)
	start := clock.Now()
	deadline := start.Add(time.Second)
	if err := registerClick(c, outside, testClick, start, deadline); err != ErrDenied {
		t.Fatalf("foreign publication: %v", err)
	}
	if err := registerClick(c, a, testClick, start, deadline); err != nil {
		t.Fatal(err)
	}
	if err := registerClick(c, b, testClick, start, deadline); err != ErrDenied {
		t.Fatalf("publication under another attachment: %v", err)
	}
	ctx := context.Background()
	if err := consumeClick(foreign, ctx, a, testClick); err != ErrDenied {
		t.Fatalf("foreign core: %v", err)
	}
	for _, owner := range []*Attachment{nil, b, outside} {
		if err := consumeClick(c, ctx, owner, testClick); err != ErrDenied {
			t.Fatalf("wrong attachment: %v", err)
		}
	}
	for _, mutate := range []func(*clickCapture){
		func(m *clickCapture) { m.id += " " },
		func(m *clickCapture) { m.session += " " },
		func(m *clickCapture) { m.process++ },
		func(m *clickCapture) { m.window++ },
		func(m *clickCapture) { m.width++ },
		func(m *clickCapture) { m.height++ },
	} {
		wrong := testClick
		mutate(&wrong)
		if err := consumeClick(c, ctx, a, wrong); err != ErrDenied {
			t.Fatalf("wrong scope %v: %v", wrong, err)
		}
	}
	if err := consumeClick(c, ctx, a, testClick); err != nil {
		t.Fatalf("mismatches consumed capture: %v", err)
	}
	x, y := testClick, testClick
	x.id, y.id = "change-id", "detach-id"
	if err := registerClick(c, a, x, start, deadline); err != nil {
		t.Fatal(err)
	}
	if err := registerClick(c, b, y, start, deadline); err != nil {
		t.Fatal(err)
	}
	if err := c.ChangeBatch([]*Attachment{a, a}, func() {}); err != nil {
		t.Fatal(err)
	}
	if err := consumeClick(c, ctx, a, x); err != ErrDenied {
		t.Fatalf("capture survived authority change: %v", err)
	}
	if err := registerClick(c, b, x, start, deadline); err != ErrDenied {
		t.Fatalf("authority change removed fence: %v", err)
	}
	if len(c.clickCaptures) != 3 || c.clickCaptures[testClickKey(y)] == nil {
		t.Fatal("authority change retired unrelated capture")
	}
	if err := c.Detach(b); err != nil {
		t.Fatal(err)
	}
	if err := consumeClick(c, ctx, b, y); err != ErrDenied {
		t.Fatalf("detached attempt: %v", err)
	}
	if c.clickCaptures[testClickKey(y)] != nil || registerClick(c, a, y, start, deadline) != ErrDenied {
		t.Fatal("detach did not retire details and preserve fence")
	}
}

func TestClickCaptureBoundsExpiryAndRedaction(t *testing.T) {
	c, a, clock := clickCore(t, 2, 16)
	for _, pair := range [][2]int{{-1, 16}, {2, -1}, {0, 16}, {2, 0}} {
		l := c.limits
		l.ClickCaptures, l.ClickCaptureLabelBytes = pair[0], pair[1]
		if _, err := NewWithRuntime(l, c.backend, c.payloads, clock); err != ErrInvalid {
			t.Fatalf("accepted invalid limits %v: %v", pair, err)
		}
	}
	disabled, other, _ := clickCore(t, 0, 0)
	start := clock.Now()
	deadline := start.Add(time.Second)
	if err := registerClick(disabled, other, testClick, start, deadline); err != ErrUnavailable {
		t.Fatalf("zero limits: %v", err)
	}
	for _, label := range []string{strings.Repeat("é", 9), "\xff", " \t"} {
		for _, bad := range []clickCapture{
			{id: label, session: testClick.session, process: 1, window: 1, width: 1, height: 1},
			{id: testClick.id, session: label, process: 1, window: 1, width: 1, height: 1},
		} {
			if err := registerClick(c, a, bad, start, deadline); err != ErrInvalid {
				t.Fatalf("invalid label: %v", err)
			}
		}
	}
	for _, invalid := range []time.Time{{}, clock.Now()} {
		if err := registerClick(c, a, testClick, start, invalid); err != ErrInvalid {
			t.Fatalf("invalid deadline: %v", err)
		}
	}
	if err := registerClick(c, a, testClick, start, deadline); err != nil {
		t.Fatal(err)
	}
	otherClick := testClick
	otherClick.id = strings.Repeat("é", 8)
	if err := registerClick(c, a, otherClick, start, deadline); err != nil {
		t.Fatal(err)
	}
	for _, format := range []string{"%v", "%+v", "%#v", "%s", "%q", "%x"} {
		for _, value := range []any{testClick, &testClick, c.clickCaptures[testClickKey(testClick)], c, a} {
			out := fmt.Sprintf(format, value)
			if !strings.Contains(out, "redacted") || strings.Contains(out, "private") || strings.Contains(out, "1234") {
				t.Fatal("capture formatting is not redacted")
			}
		}
	}
	clock.advance(time.Second)
	clock.callback(0)() // Active cleanup without admission traffic.
	if c.clickCaptures[testClickKey(testClick)] != nil {
		t.Fatal("expiry callback retained capture details")
	}
	if err := consumeClick(c, context.Background(), a, otherClick); err != ErrDenied {
		t.Fatalf("admission at deadline with delayed timer: %v", err)
	}
	if c.clickCaptures[testClickKey(otherClick)] != nil {
		t.Fatal("expiry check retained capture details")
	}
	clock.callback(1)()
	for _, expired := range []clickCapture{testClick, otherClick} {
		if err := registerClick(c, a, expired, clock.Now(), clock.Now().Add(time.Second)); err != ErrDenied {
			t.Fatalf("expired ID reopened: %v", err)
		}
	}
	newClick := testClick
	newClick.id = "new-id"
	if err := registerClick(c, a, newClick, clock.Now(), clock.Now().Add(time.Second)); err != ErrCapacity {
		t.Fatalf("lifetime capacity did not fail closed: %v", err)
	}
	if len(c.clickCaptures) != 2 || len(clock.callbacks) != 2 {
		t.Fatal("rejected publications allocated retained state or timers")
	}
}
