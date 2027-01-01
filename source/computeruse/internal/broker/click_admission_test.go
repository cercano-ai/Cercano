package broker

import (
	"context"
	"math"
	"sync"
	"testing"
	"time"

	"cercano/source/computeruse/authorization"
)

type syntheticAuthority struct {
	*auth
	snapshot clickSnapshot
	onRead   func()
}

func (a *syntheticAuthority) clickSnapshot(clickIntent) clickSnapshot {
	if a.onRead != nil {
		a.onRead()
	}
	return a.snapshot
}

type clickFixture struct {
	*Core
	clock  *fakeRuntime
	owner  *Attachment
	source *syntheticAuthority
	intent clickIntent
	lease  Lease
}

func newClickFixture(t *testing.T) clickFixture {
	t.Helper()
	backend := backendFunc(func(context.Context, Request) ([]byte, error) {
		t.Error("synthetic click called observation backend")
		return nil, nil
	})
	base, _, policy := setup(t, backend, 2, time.Second)
	l := base.limits
	l.LeaseDuration, l.LeaseMaxTenure = time.Second, time.Second
	l.ClickCaptures, l.ClickCaptureLabelBytes = 8, 32
	clock := &fakeRuntime{now: time.Unix(100, 0)}
	c, err := NewWithRuntime(l, backend, base.payloads, clock)
	if err != nil {
		t.Fatal(err)
	}
	source := &syntheticAuthority{auth: policy}
	a, err := c.Attach(id(1), source, development(t))
	if err != nil {
		t.Fatal(err)
	}
	if err := c.SetLifecycleBlockers(LifecycleBlockers{HelpersQuiescent: true}); err != nil {
		t.Fatal(err)
	}
	lease, err := c.AcquireLease(a)
	if err != nil {
		t.Fatal(err)
	}
	f := clickFixture{Core: c, clock: clock, owner: a, source: source, lease: lease,
		intent: clickIntent{attachment: a, operation: id(1), capture: testClick, x: 10.25, y: 20.75, delivery: clickForeground}}
	f.setEvidence(f.intent)
	f.publish(t, testClick, 3*time.Second)
	return f
}

func (f clickFixture) setEvidence(i clickIntent) {
	in := f.source.in
	in.LocalPolicy, in.OS.Available = authorization.ApprovedDesktop, authorization.ApprovedDesktop
	f.source.snapshot = clickSnapshot{authority: in, foregroundApproval: i, actionable: i, actionableUntil: f.clock.Now().Add(3 * time.Second)}
}

func (f clickFixture) publish(t *testing.T, capture clickCapture, ttl time.Duration) {
	t.Helper()
	start := f.clock.Now()
	if err := registerClick(f.Core, f.owner, capture, start, start.Add(ttl)); err != nil {
		t.Fatal(err)
	}
}

func (f clickFixture) begin(t *testing.T, ctx context.Context) func() {
	t.Helper()
	complete, status, err := f.admitSyntheticClick(ctx, f.lease, f.intent)
	if complete == nil || status != Dispatched || err != nil {
		t.Fatalf("synthetic admission: completion=%t status=%v err=%v", complete != nil, status, err)
	}
	return complete
}

func (f clickFixture) deny(t *testing.T, ctx context.Context, want error) {
	t.Helper()
	complete, status, err := f.admitSyntheticClick(ctx, f.lease, f.intent)
	if complete != nil || status != 0 || err != want {
		t.Fatalf("expected %v; completion=%t status=%v err=%v", want, complete != nil, status, err)
	}
}

func (f clickFixture) untouched(t *testing.T) {
	t.Helper()
	if f.operations != 0 || len(f.owner.records) != 0 || f.executions != 0 || f.clickCaptures[testClickKey(testClick)] == nil {
		t.Fatal("denial consumed a live capture, reserved an operation or registered work")
	}
	if _, err := f.Fetch(f.owner, f.intent.operation); err != ErrUnavailable {
		t.Fatal("denial produced a payload", err)
	}
}

func TestSyntheticClickApprovalBinding(t *testing.T) {
	for name, substitute := range map[string]func(*clickIntent){
		"attachment": func(i *clickIntent) { i.attachment = &Attachment{} },
		"operation":  func(i *clickIntent) { i.operation = id(2) },
		"session":    func(i *clickIntent) { i.capture.session += " " },
		"process":    func(i *clickIntent) { i.capture.process++ },
		"window":     func(i *clickIntent) { i.capture.window++ },
		"capture":    func(i *clickIntent) { i.capture.id += " " },
		"dimensions": func(i *clickIntent) { i.capture.width++ },
		"x":          func(i *clickIntent) { i.x += .25 },
		"y":          func(i *clickIntent) { i.y += .25 },
		"delivery":   func(i *clickIntent) { i.delivery = clickBackground },
	} {
		t.Run(name, func(t *testing.T) {
			f := newClickFixture(t)
			substitute(&f.source.snapshot.foregroundApproval)
			f.deny(t, context.Background(), ErrDenied)
			f.untouched(t)
			f.source.snapshot.foregroundApproval = f.intent
			f.begin(t, context.Background())()
		})
	}
	// The approval never migrates to a replacement attachment even if its
	// trusted provider, peer client and target are the same.
	f := newClickFixture(t)
	b, err := f.Attach(id(1), f.source, development(t))
	if err != nil {
		t.Fatal(err)
	}
	if err := f.ReleaseLease(f.owner, f.lease); err != nil {
		t.Fatal(err)
	}
	f.lease, err = f.AcquireLease(b)
	if err != nil {
		t.Fatal(err)
	}
	f.intent.attachment, f.intent.capture.id = b, "replacement"
	f.source.snapshot.actionable = f.intent
	if err := registerClick(f.Core, b, f.intent.capture, f.clock.Now(), f.clock.Now().Add(time.Second)); err != nil {
		t.Fatal(err)
	}
	// Match everything but the attachment, including a valid fresh capture.
	f.source.snapshot.foregroundApproval.capture = f.intent.capture
	f.deny(t, context.Background(), ErrDenied)
	f.untouched(t)
	f.source.snapshot.foregroundApproval = f.intent
	f.begin(t, context.Background())()
}

func TestSyntheticClickScopesAndCurrentAuthority(t *testing.T) {
	for name, change := range map[string]func(*clickSnapshot){
		"click absent":      func(s *clickSnapshot) { s.authority.LocalPolicy &^= authorization.ClickBackgroundInput },
		"foreground absent": func(s *clickSnapshot) { s.authority.OS.Available &^= authorization.BringWindowsForward },
		"unknown scope":     func(s *clickSnapshot) { s.authority.OS.Available |= 1 << 63 },
		"not approved":      func(s *clickSnapshot) { s.authority.OperationApproved = false },
		"no decision":       func(s *clickSnapshot) { s.foregroundApproval = clickIntent{} },
		"stale grant":       func(s *clickSnapshot) { s.authority.Authority.GrantGeneration++ },
		"wrong session":     func(s *clickSnapshot) { s.authority.Runtime.Session += " " },
		"not actionable":    func(s *clickSnapshot) { s.actionable = clickIntent{} },
		"wrong live window": func(s *clickSnapshot) { s.actionable.capture.window++ },
		"wrong live route":  func(s *clickSnapshot) { s.actionable.delivery = clickBackground },
		"no deadline":       func(s *clickSnapshot) { s.actionableUntil = time.Time{} },
	} {
		t.Run(name, func(t *testing.T) {
			f := newClickFixture(t)
			change(&f.source.snapshot)
			f.deny(t, context.Background(), ErrDenied)
			f.untouched(t)
		})
	}
	f := newClickFixture(t)
	f.intent.delivery = clickBackground
	// Background requires click only, but a different route's evidence does not
	// authorize it or permit an implicit fallback to foreground.
	f.deny(t, context.Background(), ErrDenied)
	f.setEvidence(f.intent)
	f.source.snapshot.foregroundApproval = clickIntent{}
	f.source.snapshot.authority.LocalPolicy = authorization.ClickBackgroundInput
	f.source.snapshot.authority.OS.Available = authorization.ClickBackgroundInput
	f.source.snapshot.authority.OperationApproved = false
	f.deny(t, context.Background(), ErrDenied)
	f.untouched(t)
	f.source.snapshot.authority.OperationApproved = true
	f.begin(t, context.Background())()
}

func TestSyntheticClickFinalFreshnessAndCancellation(t *testing.T) {
	for _, gate := range []string{"lease", "capture", "capture age cap", "target", "cancellation"} {
		t.Run(gate, func(t *testing.T) {
			f := newClickFixture(t)
			ctx, cancel := context.WithCancel(context.Background())
			defer cancel()
			want := ErrDenied
			switch gate {
			case "lease":
				f.source.onRead = func() { f.clock.advance(time.Second) }
			case "capture":
				f.intent.capture.id = "short"
				f.publish(t, f.intent.capture, time.Millisecond)
				f.setEvidence(f.intent)
				f.source.onRead = func() { f.clock.advance(time.Millisecond) }
			case "capture age cap":
				f.intent.capture.id = "delayed"
				now := f.clock.Now()
				start := now.Add(-20*time.Second + time.Millisecond)
				if err := registerClick(f.Core, f.owner, f.intent.capture, start, start.Add(time.Minute)); err != nil {
					t.Fatal(err)
				}
				f.setEvidence(f.intent)
				f.source.onRead = func() { f.clock.advance(time.Millisecond) }
			case "target":
				f.source.snapshot.actionableUntil = f.clock.Now().Add(time.Millisecond)
				f.source.onRead = func() { f.clock.advance(time.Millisecond) }
			case "cancellation":
				f.source.onRead = cancel
				want = context.Canceled
			}
			// Expire at equality (cleanup timers deliberately not run), or cancel
			// during authority evaluation so an early-only check cannot pass.
			f.deny(t, ctx, want)
			f.untouched(t)
			if gate == "capture" && f.clickCaptures[testClickKey(f.intent.capture)] != nil {
				t.Fatal("expired metadata was not retired")
			}
			if gate == "cancellation" {
				f.source.onRead = nil
				f.begin(t, context.Background())()
			}
		})
	}
	f := newClickFixture(t)
	for _, point := range []float64{math.NaN(), math.Inf(1), -1, float64(testClick.width)} {
		f.intent.x = point
		f.deny(t, context.Background(), ErrInvalid)
	}
	f.untouched(t)
}

func TestSyntheticClickConcurrentReuseAndAmbiguousCompletion(t *testing.T) {
	f := newClickFixture(t)
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	var wg sync.WaitGroup
	winners := make(chan func(), 32)
	for range cap(winners) {
		wg.Go(func() {
			complete, status, err := f.admitSyntheticClick(ctx, f.lease, f.intent)
			if status != Dispatched || err != nil {
				t.Errorf("unexpected admission: %v %v", status, err)
			}
			if complete != nil {
				winners <- complete
			}
		})
	}
	wg.Wait()
	if len(winners) != 1 || f.executions != 1 || f.operations != 1 {
		t.Fatal("concurrent admission did not select exactly one attempt")
	}
	complete := <-winners
	if ticket, s, err := f.Admit(f.owner, f.intent.operation, Request{}); ticket != nil || s != Dispatched || err != nil {
		t.Fatal("observation admission opened a synthetic operation", s, err)
	}
	cancel()
	if err := f.Cancel(f.owner, f.intent.operation); err != nil {
		t.Fatal(err)
	}
	if s, _ := f.Status(f.owner, f.intent.operation); s != Unknown {
		t.Fatal("missing ambiguous outcome", s)
	}
	if err := f.ReleaseLease(f.owner, f.lease); err != nil {
		t.Fatal(err)
	}
	f.clock.advance(time.Second)
	if _, err := f.AcquireLease(f.owner); err != ErrBusy {
		t.Fatal("cancellation/expiry released actual in-flight count", err)
	}
	wg.Go(complete)
	wg.Go(complete)
	wg.Wait()
	var err error
	f.lease, err = f.AcquireLease(f.owner)
	if err != nil || f.executions != 0 {
		t.Fatal("completion failed to release accounting exactly once", err)
	}
	if finish, s, err := f.admitSyntheticClick(context.Background(), f.lease, f.intent); finish != nil || s != Expired || err != nil {
		t.Fatal("expired operation retried", s, err)
	}
	f.intent.operation = id(2)
	f.setEvidence(f.intent)
	f.deny(t, context.Background(), ErrDenied) // New operation, consumed capture.
	f.intent.operation, f.intent.capture.id = id(1), "fresh"
	f.publish(t, f.intent.capture, time.Second)
	f.setEvidence(f.intent)
	if finish, s, err := f.admitSyntheticClick(context.Background(), f.lease, f.intent); finish != nil || s != Expired || err != nil {
		t.Fatal("fresh capture reopened operation", s, err)
	}
	if f.clickCaptures[testClickKey(f.intent.capture)] == nil || f.operations != 1 {
		t.Fatal("duplicate or capture denial mutated admission state")
	}
}

func TestSyntheticClickContextCancellationAlone(t *testing.T) {
	f := newClickFixture(t)
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	finish, _, err := f.admitSyntheticClick(ctx, f.lease, f.intent)
	if err != nil || finish == nil {
		t.Fatal("admission failed", err)
	}
	defer finish()
	cancel() // No Core.Cancel: the context callback alone must terminalize the record.
	deadline := time.Now().Add(2 * time.Second)
	for {
		s, err := f.Status(f.owner, f.intent.operation)
		if err != nil {
			t.Fatal(err)
		}
		if s == Unknown {
			break
		}
		if time.Now().After(deadline) {
			t.Fatal("context cancellation did not terminalize record", s)
		}
		time.Sleep(time.Millisecond)
	}
	if f.executions != 1 {
		t.Fatal("cancellation claimed execution stopped")
	}
}

func TestSyntheticClickAuthorityChangeOrder(t *testing.T) {
	for _, before := range []bool{true, false} {
		f := newClickFixture(t)
		change := func() {
			if err := f.Change(f.owner, func() { f.source.snapshot.foregroundApproval = clickIntent{} }); err != nil {
				t.Fatal(err)
			}
		}
		if before {
			change()
		}
		finish, _, err := f.admitSyntheticClick(context.Background(), f.lease, f.intent)
		if before {
			if finish != nil || err != ErrDenied || f.executions != 0 || f.operations != 0 {
				t.Fatal("invalidated approval admitted")
			}
			continue
		}
		if err != nil || finish == nil {
			t.Fatal("expected admission", err)
		}
		change()
		if s, _ := f.Status(f.owner, f.intent.operation); s != Unknown || f.executions != 1 {
			t.Fatal("invalidation lost actual execution", s)
		}
		finish()
	}
}

func TestSyntheticClickChangeRaceAndCapacity(t *testing.T) {
	for range 20 {
		f := newClickFixture(t)
		start := make(chan struct{})
		var wg sync.WaitGroup
		var complete func()
		var err error
		wg.Go(func() {
			<-start
			complete, _, err = f.admitSyntheticClick(context.Background(), f.lease, f.intent)
		})
		wg.Go(func() {
			<-start
			if err := f.Change(f.owner, func() { f.source.snapshot.foregroundApproval = clickIntent{} }); err != nil {
				t.Error(err)
			}
		})
		close(start)
		wg.Wait()
		if complete == nil {
			if err != ErrDenied || f.operations != 0 || f.executions != 0 {
				t.Fatal("pre-admission invalidation failed closed", err)
			}
		} else {
			if s, _ := f.Status(f.owner, f.intent.operation); s != Unknown || f.executions != 1 {
				t.Fatal("post-admission invalidation lost execution accounting", s)
			}
			complete()
		}
		if f.clickCaptures[testClickKey(testClick)] != nil || f.Core.lease != nil {
			t.Fatal("invalidation failed to retire capture or lease")
		}
	}

	f := newClickFixture(t)
	admit(t, f.Core, f.owner, 1)
	admit(t, f.Core, f.owner, 2)
	if finish, s, err := f.admitSyntheticClick(context.Background(), f.lease, f.intent); finish != nil || s != Admitted || err != nil {
		t.Fatal("click upgraded existing observation", s, err)
	}
	f.intent.operation = id(3)
	f.setEvidence(f.intent)
	f.deny(t, context.Background(), ErrCapacity)
	if f.operations != 2 || f.executions != 0 || f.clickCaptures[testClickKey(testClick)] == nil {
		t.Fatal("replay or capacity denial mutated admission state")
	}
}
