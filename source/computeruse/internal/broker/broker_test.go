package broker

import (
	"context"
	"errors"
	"fmt"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"cercano/source/computeruse/authorization"
	pb "cercano/source/computeruse/gen/development"
	"cercano/source/computeruse/identity"
	"cercano/source/computeruse/payloads"
)

type auth struct{ in authorization.Input }

func (a *auth) Snapshot(Request) authorization.Input { return a.in }
func trusted() *auth {
	b := authorization.Binding{Client: "trusted", Installation: "local"}
	return &auth{authorization.Input{
		Authority:   authorization.Authority{State: authorization.Usable, Binding: b, EnrollmentGeneration: 1, GrantGeneration: 1},
		Consent:     authorization.Consent{State: authorization.Usable, Binding: b, DecisionID: "consent", Scopes: authorization.ApprovedDesktop, EnrollmentGeneration: 1, GrantGeneration: 1},
		Grant:       authorization.Grant{State: authorization.Usable, Binding: b, ConsentID: "consent", Scopes: authorization.ApprovedDesktop, EnrollmentGeneration: 1, GrantGeneration: 1},
		Runtime:     authorization.Runtime{Installation: "local", Session: "session", Incarnation: "runtime"},
		Attachment:  authorization.Attachment{Validated: true, Binding: b, ID: "attachment", Session: "session", Incarnation: "runtime", EnrollmentGeneration: 1, GrantGeneration: 1},
		LocalPolicy: authorization.ScreenObservation, OS: authorization.Readiness{SessionReady: true, Available: authorization.ScreenObservation}, OperationApproved: true,
	}}
}

type backendFunc func(context.Context, Request) ([]byte, error)

func (f backendFunc) Observe(c context.Context, r Request) ([]byte, error) { return f(c, r) }
func id(n byte) [32]byte                                                   { return [32]byte{n} }
func setup(t *testing.T, f backendFunc, count int, ttl time.Duration) (*Core, *Attachment, *auth) {
	t.Helper()
	s, e := payloads.New(payloads.Limits{MaxPayloadBytes: 1024, MaxClientBytes: 2048, MaxTotalBytes: 4096, MaxClientEntries: 10, MaxTotalEntries: 20}, ttl, nil)
	if e != nil {
		t.Fatal(e)
	}
	t.Cleanup(func() { s.Close() })
	c, e := New(Limits{Attachments: 4, Operations: count, OperationsPerAttachment: count, DetailRetention: ttl}, f, s)
	if e != nil {
		t.Fatal(e)
	}
	a := trusted()
	h, e := c.Attach(id(1), a, development(t))
	if e != nil {
		t.Fatal(e)
	}
	return c, h, a
}
func admit(t *testing.T, c *Core, a *Attachment, n byte) *Ticket {
	t.Helper()
	ticket, _, e := c.Admit(a, id(n), Request{Target: "SECRET target"})
	if e != nil || ticket == nil {
		t.Fatalf("admit: %v", e)
	}
	return ticket
}
func TestConcurrentDuplicatesAndLostResponses(t *testing.T) {
	var calls atomic.Int32
	c, a, _ := setup(t, func(context.Context, Request) ([]byte, error) {
		calls.Add(1)
		return []byte("SECRET image metadata tree"), nil
	}, 20, time.Hour/100)
	var wg sync.WaitGroup
	for i := 0; i < 40; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			ticket, _, e := c.Admit(a, id(1), Request{})
			if e != nil {
				t.Error(e)
			}
			if ticket != nil {
				c.Dispatch(context.Background(), ticket)
			}
		}()
	}
	wg.Wait()
	if calls.Load() != 1 {
		t.Fatal(calls.Load())
	}
	p, e := c.Fetch(a, id(1))
	if e != nil || !strings.Contains(string(p), "metadata tree") {
		t.Fatal(string(p), e)
	}
	if e = c.ACK(a, id(1)); e != nil {
		t.Fatal(e)
	}
	c.ACK(a, id(1))
	if _, e = c.Fetch(a, id(1)); e != ErrUnavailable {
		t.Fatal(e)
	}
	ticket, s, e := c.Admit(a, id(1), Request{Target: "different"})
	if ticket != nil || s != Observed || e != nil {
		t.Fatal(s, e)
	}
	if strings.Contains(fmt.Sprintf("%+v %+v %+v", c, a, Request{Target: "SECRET"}), "SECRET") {
		t.Fatal("leak")
	}
}
func TestDeniedStaleCapacity(t *testing.T) {
	var calls int
	c, a, authority := setup(t, func(context.Context, Request) ([]byte, error) { calls++; return nil, nil }, 1, time.Second)
	authority.in.OperationApproved = false
	if _, _, e := c.Admit(a, id(1), Request{}); e != ErrDenied {
		t.Fatal(e)
	}
	authority.in.OperationApproved = true
	ticket := admit(t, c, a, 1)
	if _, _, e := c.Admit(a, id(2), Request{}); e != ErrCapacity {
		t.Fatal(e)
	}
	c.Change(a, func() { authority.in.Authority.GrantGeneration++ })
	if s, _ := c.Dispatch(context.Background(), ticket); s != NotDispatched {
		t.Fatal(s)
	}
	if _, _, e := c.Admit(a, id(3), Request{}); e != ErrDenied {
		t.Fatal(e)
	}
	if calls != 0 {
		t.Fatal(calls)
	}
}
func TestDetachBeforeAndDuringDispatchTwoClients(t *testing.T) {
	entered, release := make(chan struct{}), make(chan struct{})
	var calls atomic.Int32
	c, a, _ := setup(t, func(context.Context, Request) ([]byte, error) {
		if calls.Add(1) == 1 {
			close(entered)
			<-release
		}
		return []byte("private"), nil
	}, 10, time.Second)
	b, _ := c.Attach(id(2), trusted(), development(t))
	pending := admit(t, c, a, 1)
	running := admit(t, c, a, 2)
	done := make(chan Status, 1)
	go func() { s, _ := c.Dispatch(context.Background(), running); done <- s }()
	<-entered
	c.Detach(a)
	if _, e := c.Dispatch(context.Background(), pending); e != ErrDenied {
		t.Fatal(e)
	}
	close(release)
	if s := <-done; s != Unknown {
		t.Fatal(s)
	}
	if _, e := c.Fetch(a, id(2)); e != ErrDenied {
		t.Fatal(e)
	}
	if _, e := c.Fetch(b, id(2)); e != ErrUnavailable {
		t.Fatal(e)
	}
	if s, e := c.Dispatch(context.Background(), admit(t, c, b, 2)); s != Observed || e != nil {
		t.Fatal(s, e)
	}
	if p, e := c.Fetch(b, id(2)); string(p) != "private" || e != nil {
		t.Fatal(e)
	}
	if calls.Load() != 2 {
		t.Fatal(calls.Load())
	}
}
func TestFailureCancelAndExpiry(t *testing.T) {
	for _, mode := range []string{"failure", "cancel", "expiry"} {
		t.Run(mode, func(t *testing.T) {
			var calls atomic.Int32
			entered, release := make(chan struct{}), make(chan struct{})
			c, a, _ := setup(t, func(context.Context, Request) ([]byte, error) {
				calls.Add(1)
				if mode == "cancel" {
					close(entered)
					<-release
				}
				if mode == "failure" {
					return nil, errors.New("SECRET backend error")
				}
				return []byte("SECRET result"), nil
			}, 2, 20*time.Millisecond)
			ticket := admit(t, c, a, 1)
			if mode == "cancel" {
				done := make(chan struct{})
				go func() { c.Dispatch(context.Background(), ticket); close(done) }()
				<-entered
				c.Cancel(a, id(1))
				close(release)
				<-done
			} else {
				s, e := c.Dispatch(context.Background(), ticket)
				if e != nil {
					t.Fatal(e)
				}
				if mode == "failure" && s != Unknown {
					t.Fatal(s)
				}
			}
			deadline := time.Now().Add(time.Second)
			for {
				s, _ := c.Status(a, id(1))
				if s == Expired {
					break
				}
				if time.Now().After(deadline) {
					t.Fatal("expiry timeout")
				}
				time.Sleep(time.Millisecond)
			}
			if _, e := c.Fetch(a, id(1)); e != ErrUnavailable {
				t.Fatal(e)
			}
			if ticket, s, e := c.Admit(a, id(1), Request{}); ticket != nil || s != Expired || e != nil {
				t.Fatal(s, e)
			}
			if calls.Load() != 1 {
				t.Fatal(calls.Load())
			}
		})
	}
}
func TestContextCancellationAndAuthorityDuringDispatch(t *testing.T) {
	for _, change := range []bool{false, true} {
		entered, release := make(chan struct{}), make(chan struct{})
		c, a, authority := setup(t, func(context.Context, Request) ([]byte, error) {
			close(entered)
			<-release
			return []byte("SECRET"), nil
		}, 2, time.Second)
		ctx, cancel := context.WithCancel(context.Background())
		done := make(chan Status, 1)
		ticket := admit(t, c, a, 1)
		go func() { s, _ := c.Dispatch(ctx, ticket); done <- s }()
		<-entered
		if change {
			c.Change(a, func() { authority.in.OperationApproved = false })
		} else {
			cancel()
		}
		close(release)
		if s := <-done; s != Unknown {
			t.Fatal(s)
		}
		cancel()
		if _, e := c.Fetch(a, id(1)); e != ErrUnavailable {
			t.Fatal(e)
		}
		if ticket, _, _ := c.Admit(a, id(1), Request{}); ticket != nil {
			t.Fatal("retry")
		}
	}
}

func TestStoredPayloadDetachACKIsolationAndPermanentCapacity(t *testing.T) {
	c, a, _ := setup(t, func(context.Context, Request) ([]byte, error) { return []byte("private metadata"), nil }, 2, 20*time.Millisecond)
	b, _ := c.Attach(id(2), trusted(), development(t))
	c.Dispatch(context.Background(), admit(t, c, a, 1))
	c.Dispatch(context.Background(), admit(t, c, b, 1))
	if e := c.ACK(a, id(1)); e != nil {
		t.Fatal(e)
	}
	if _, e := c.Fetch(b, id(1)); e != nil {
		t.Fatal("cross-client ACK", e)
	}
	c.Detach(b)
	if _, e := c.payloads.Get(key(b, id(1))); e != payloads.ErrUnavailable {
		t.Fatal("detach retained payload", e)
	}
	time.Sleep(40 * time.Millisecond)
	if _, _, e := c.Admit(a, id(2), Request{}); e != ErrCapacity {
		t.Fatal("evicted fence", e)
	}
	if ticket, s, e := c.Admit(a, id(1), Request{}); ticket != nil || s != Expired || e != nil {
		t.Fatal(s, e)
	}
}

// development is test-only connection metadata, not authentication.
func development(t *testing.T) *pb.DevelopmentIdentity {
	t.Helper()
	peer, err := identity.Expected()
	if err != nil {
		t.Fatal(err)
	}
	return peer
}
