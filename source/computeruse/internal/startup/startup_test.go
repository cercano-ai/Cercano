package startup

import (
	"context"
	"errors"
	"sync"
	"testing"
	"time"
)

var secret = errors.New("sensitive platform diagnostics")
var first = Incarnation{1}

// The shared channel models interprocess exclusion, not a coordinator-local lock.
// Reservation is shared and remains even after a failed launch or caller exit.
type fake struct {
	mu                                                               sync.Mutex
	gate                                                             chan struct{}
	current                                                          Observation
	recheck                                                          *Observation
	next                                                             *Observation
	scopeErr, probeErr, exclusionErr, recheckErr, launchErr, waitErr error
	launches, probes, waits, releases                                int
	beforeLaunch                                                     func()
	afterLaunch                                                      func()
	waitHook                                                         func(context.Context)
}

func newFake(o Observation) *fake                   { return &fake{gate: make(chan struct{}, 1), current: o} }
func (f *fake) ValidateScope(context.Context) error { return f.scopeErr }
func (f *fake) Probe(context.Context) (Observation, error) {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.probes++
	return f.current, f.probeErr
}
func (f *fake) Exclude(ctx context.Context) (Exclusion, error) {
	if f.exclusionErr != nil {
		return nil, f.exclusionErr
	}
	select {
	case f.gate <- struct{}{}:
		return &fakeGuard{f}, nil
	case <-ctx.Done():
		return nil, ctx.Err()
	}
}
func (f *fake) Wait(ctx context.Context, id Incarnation) (Observation, error) {
	if f.waitHook != nil {
		f.waitHook(ctx)
	}
	f.mu.Lock()
	defer f.mu.Unlock()
	f.waits++
	if f.next != nil {
		return *f.next, f.waitErr
	}
	f.current = Observation{ReadyCompatible, id}
	return f.current, f.waitErr
}

type fakeGuard struct{ f *fake }

func (g *fakeGuard) Probe(context.Context) (Observation, error) {
	f := g.f
	f.mu.Lock()
	defer f.mu.Unlock()
	if f.beforeLaunch != nil {
		f.beforeLaunch()
	}
	if f.recheck != nil {
		f.current = *f.recheck
	}
	return f.current, f.recheckErr
}
func (g *fakeGuard) LaunchDetached(ctx context.Context) (Incarnation, error) {
	f := g.f
	f.mu.Lock()
	defer f.mu.Unlock()
	if ctx.Err() != nil {
		return Incarnation{}, ctx.Err()
	}
	f.launches++
	f.current = Observation{Starting, first} // reservation precedes spawn, even on error
	if f.afterLaunch != nil {
		f.afterLaunch()
	}
	return first, f.launchErr
}
func (g *fakeGuard) Release() { g.f.mu.Lock(); g.f.releases++; g.f.mu.Unlock(); <-g.f.gate }
func coordinator(t *testing.T, f *fake) *Coordinator {
	t.Helper()
	c, err := New(f, Limits{time.Second, 8})
	if err != nil {
		t.Fatal(err)
	}
	return c
}

// Force all callers to observe absence before any may acquire exclusion.
type racingPlatform struct {
	*fake
	observed sync.WaitGroup
	proceed  chan struct{}
}

func (p *racingPlatform) Probe(ctx context.Context) (Observation, error) {
	o, err := p.fake.Probe(ctx)
	p.observed.Done()
	select {
	case <-p.proceed:
		return o, err
	case <-ctx.Done():
		return Observation{}, ctx.Err()
	}
}

func TestConcurrentSharedExclusion(t *testing.T) {
	f := newFake(Observation{Outcome: Absent})
	p := &racingPlatform{fake: f, proceed: make(chan struct{})}
	p.observed.Add(32)
	var wg sync.WaitGroup
	for i := 0; i < 32; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			c, err := New(p, Limits{time.Second, 8})
			if err != nil {
				t.Error(err)
				return
			}
			o, err := c.Ensure(context.Background())
			if err != nil || o.Outcome != ReadyCompatible {
				t.Errorf("outcome=%v err=%v", o, err)
			}
		}()
	}
	p.observed.Wait()
	close(p.proceed)
	wg.Wait()
	if f.launches != 1 {
		t.Fatalf("launches=%d", f.launches)
	}
}

func TestClassificationsAndRecheck(t *testing.T) {
	for _, state := range []Outcome{Starting, ReadyCompatible, Incompatible, Uncertain, Unsafe} {
		for _, race := range []bool{false, true} {
			t.Run(stateName(state, race), func(t *testing.T) {
				o := Observation{state, first}
				f := newFake(o)
				if race {
					f.current = Observation{Outcome: Absent}
					f.recheck = &o
				}
				got, err := coordinator(t, f).Ensure(context.Background())
				want := state
				if state == Starting {
					want = ReadyCompatible
				}
				if err != nil || got.Outcome != want || f.launches != 0 {
					t.Fatalf("outcome=%v err=%v launches=%d", got, err, f.launches)
				}
			})
		}
	}
}
func stateName(s Outcome, race bool) string {
	names := map[Outcome]string{Starting: "starting", ReadyCompatible: "ready", Incompatible: "incompatible", Uncertain: "uncertain", Unsafe: "unsafe"}
	n := names[s]
	if race {
		n += "-recheck"
	}
	return n
}

func TestErrorsFailClosed(t *testing.T) {
	for _, stage := range []string{"scope", "probe", "exclude", "recheck", "launch", "wait"} {
		t.Run(stage, func(t *testing.T) {
			f := newFake(Observation{Outcome: Absent})
			want := ErrPlatform
			launches := 0
			switch stage {
			case "scope":
				f.scopeErr = secret
				want = ErrScope
			case "probe":
				f.probeErr = secret
			case "exclude":
				f.exclusionErr = secret
			case "recheck":
				f.recheckErr = secret
			case "launch":
				f.launchErr = secret
				launches = 1
			case "wait":
				f.waitErr = secret
				launches = 1
			}
			o, err := coordinator(t, f).Ensure(context.Background())
			if err != want || o.Outcome != Uncertain || f.launches != launches {
				t.Fatalf("outcome=%v err=%v launches=%d", o, err, f.launches)
			}
			if stage == "scope" && f.probes != 0 {
				t.Fatal("unvalidated discovery")
			}
			if stage == "launch" {
				// A second client sees the retained reservation, not absence. No retry.
				_, _ = coordinator(t, f).Ensure(context.Background())
				if f.launches != 1 {
					t.Fatal("ambiguous spawn retried")
				}
			}
		})
	}
}

func TestCancellation(t *testing.T) {
	for _, stage := range []string{"before", "excluded", "after", "waiting"} {
		t.Run(stage, func(t *testing.T) {
			ctx, cancel := context.WithCancel(context.Background())
			defer cancel()
			f := newFake(Observation{Outcome: Absent})
			wantLaunches := 0
			switch stage {
			case "before":
				cancel()
			case "excluded":
				f.beforeLaunch = cancel
			case "after":
				f.afterLaunch = cancel
				wantLaunches = 1
			case "waiting":
				f.waitHook = func(context.Context) { cancel() }
				wantLaunches = 1
			}
			_, err := coordinator(t, f).Ensure(ctx)
			if err != ErrStopped || f.launches != wantLaunches {
				t.Fatalf("err=%v launches=%d", err, f.launches)
			}
			if wantLaunches == 1 {
				f.afterLaunch = nil
				f.waitHook = nil
				got, err := coordinator(t, f).Ensure(context.Background())
				if err != nil || got.Outcome != ReadyCompatible || f.launches != 1 {
					t.Fatal("cancellation lost shared broker or retried")
				}
			}
		})
	}
}

func TestWaitTimeoutAndCap(t *testing.T) {
	f := newFake(Observation{Starting, first})
	f.waitHook = func(ctx context.Context) { <-ctx.Done() }
	c, err := New(f, Limits{time.Millisecond, 8})
	if err != nil {
		t.Fatal(err)
	}
	if _, err = c.Ensure(context.Background()); err != ErrStopped || f.launches != 0 {
		t.Fatalf("err=%v", err)
	}
	f = newFake(Observation{Starting, first})
	next := f.current
	f.next = &next
	c, _ = New(f, Limits{time.Second, 2})
	if _, err = c.Ensure(context.Background()); err != ErrLimit || f.waits != 2 || f.launches != 0 {
		t.Fatalf("err=%v waits=%d", err, f.waits)
	}
}

func TestDisappearanceAndIncarnationMismatch(t *testing.T) {
	for _, next := range []Observation{{Outcome: Absent}, {ReadyCompatible, Incarnation{2}}, {ReadyCompatible, Incarnation{}}, {Outcome: Outcome(255)}} {
		f := newFake(Observation{Starting, first})
		f.next = &next
		o, err := coordinator(t, f).Ensure(context.Background())
		if err != ErrPlatform || o.Outcome != Uncertain || f.launches != 0 {
			t.Fatalf("outcome=%v err=%v", o, err)
		}
	}
}
func TestLimits(t *testing.T) {
	f := newFake(Observation{})
	for _, limits := range []Limits{{}, {-1, 1}, {6 * time.Minute, 1}, {time.Second, 0}, {time.Second, 1025}} {
		if _, err := New(f, limits); err != ErrInvalid {
			t.Fatal("accepted invalid limits")
		}
	}
	if _, err := New(nil, Limits{time.Second, 1}); err != ErrInvalid {
		t.Fatal("accepted nil platform")
	}
}
