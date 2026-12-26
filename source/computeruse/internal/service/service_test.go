package service

import (
	"context"
	"errors"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"cercano/source/computeruse/authorization"
	pb "cercano/source/computeruse/gen/development"
	"cercano/source/computeruse/identity"
	"cercano/source/computeruse/internal/broker"
	"cercano/source/computeruse/payloads"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
	"google.golang.org/protobuf/proto"
)

type auth struct{ in authorization.Input }

func (a *auth) Snapshot(broker.Request) authorization.Input { return a.in }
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

type backendFunc func(context.Context, broker.Request) ([]byte, error)

func (f backendFunc) Observe(c context.Context, r broker.Request) ([]byte, error) { return f(c, r) }

type contextKey struct{}

func ctx(a *broker.Attachment) context.Context {
	return context.WithValue(context.Background(), contextKey{}, a)
}
func resolve(c context.Context) (*broker.Attachment, error) {
	a, _ := c.Value(contextKey{}).(*broker.Attachment)
	if a == nil {
		return nil, ErrUnauthenticated
	}
	return a, nil
}
func id(n byte) []byte { b := make([]byte, 32); b[0] = n; return b }
func setup(t *testing.T, f backendFunc, capacity int, ttl time.Duration) (pb.DevelopmentObservationServiceServer, *broker.Core, *broker.Attachment) {
	t.Helper()
	return setupReadiness(t, f, capacity, ttl, nil)
}
func setupReadiness(t *testing.T, f backendFunc, capacity int, ttl time.Duration, source broker.ReadinessSource) (pb.DevelopmentObservationServiceServer, *broker.Core, *broker.Attachment) {
	t.Helper()
	store, e := payloads.New(payloads.Limits{MaxPayloadBytes: 1024, MaxClientBytes: 2048, MaxTotalBytes: 4096, MaxClientEntries: 10, MaxTotalEntries: 20}, ttl, nil)
	if e != nil {
		t.Fatal(e)
	}
	t.Cleanup(func() { _ = store.Close() })
	c, e := broker.NewWithReadiness(broker.Limits{Attachments: 8, Operations: capacity, OperationsPerAttachment: capacity, DetailRetention: time.Minute}, f, store, nil, source)
	if e != nil {
		t.Fatal(e)
	}
	a, e := c.Attach([32]byte{1}, trusted(), development(t))
	if e != nil {
		t.Fatal(e)
	}
	s, e := New(c, resolve, Config{MaxTargetBytes: 16})
	if e != nil {
		t.Fatal(e)
	}
	t.Cleanup(func() { _ = c.Detach(a) })
	return s, c, a
}
func check(t *testing.T, e error, want codes.Code) {
	t.Helper()
	if status.Code(e) != want {
		t.Fatalf("code %v, want %v: %v", status.Code(e), want, e)
	}
}
func operationCalls(s pb.DevelopmentObservationServiceServer, c context.Context, b []byte) []error {
	_, a := s.Observe(c, &pb.ObserveRequest{OperationId: b})
	_, d := s.GetStatus(c, &pb.OperationRequest{OperationId: b})
	_, e := s.Fetch(c, &pb.OperationRequest{OperationId: b})
	_, f := s.Acknowledge(c, &pb.OperationRequest{OperationId: b})
	_, g := s.Cancel(c, &pb.OperationRequest{OperationId: b})
	return []error{a, d, e, f, g}
}
func calls(s pb.DevelopmentObservationServiceServer, c context.Context, b []byte) []error {
	errs := operationCalls(s, c, b)
	_, err := s.GetReadiness(c, nil)
	return append(errs, err)
}

func TestBoundary(t *testing.T) {
	var count atomic.Int32
	s, c, a := setup(t, func(context.Context, broker.Request) ([]byte, error) { count.Add(1); return []byte("payload"), nil }, 20, time.Minute)
	for _, e := range calls(s, context.Background(), nil) {
		check(t, e, codes.Unauthenticated)
	}
	for _, b := range [][]byte{nil, {}, make([]byte, 31), make([]byte, 33), make([]byte, 32)} {
		for _, e := range operationCalls(s, ctx(a), b) {
			check(t, e, codes.InvalidArgument)
		}
	}
	for _, target := range []string{strings.Repeat("x", 17), string([]byte{255}), strings.Repeat("é", 9)} {
		_, e := s.Observe(ctx(a), &pb.ObserveRequest{OperationId: id(1), Target: target})
		check(t, e, codes.InvalidArgument)
	}
	_, _, foreign := setup(t, func(context.Context, broker.Request) ([]byte, error) { t.Error("foreign backend"); return nil, nil }, 20, time.Minute)
	for _, handle := range []*broker.Attachment{foreign, {}, a} {
		if handle == a {
			_ = c.Detach(a)
		}
		for _, e := range calls(s, ctx(handle), id(1)) {
			check(t, e, codes.PermissionDenied)
		}
	}
	if count.Load() != 0 {
		t.Fatal("backend dispatched")
	}
	for _, cfg := range []Config{{}, {MaxTargetBytes: -1}} {
		if _, e := New(c, resolve, cfg); e == nil {
			t.Fatal("config accepted")
		}
	}
	if _, e := New(nil, resolve, Config{1}); e == nil {
		t.Fatal("nil core")
	}
	if _, e := New(c, nil, Config{1}); e == nil {
		t.Fatal("nil resolver")
	}
}
func TestReplayIsolationOwnership(t *testing.T) {
	var count atomic.Int32
	s, c, a := setup(t, func(_ context.Context, r broker.Request) ([]byte, error) { count.Add(1); return []byte(r.Target), nil }, 100, time.Minute)
	var wg sync.WaitGroup
	for i := 0; i < 40; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			_, e := s.Observe(ctx(a), &pb.ObserveRequest{OperationId: id(1), Target: "first"})
			check(t, e, codes.OK)
		}()
	}
	wg.Wait()
	if count.Load() != 1 {
		t.Fatal(count.Load())
	}
	duplicate, err := s.Observe(ctx(a), &pb.ObserveRequest{OperationId: id(1), Target: "changed"})
	check(t, err, codes.OK)
	if duplicate.GetStatus() != pb.ObservationStatus_OBSERVATION_STATUS_OBSERVED || count.Load() != 1 {
		t.Fatal("changed target replayed")
	}
	req := &pb.OperationRequest{OperationId: id(1)}
	b, e := c.Attach([32]byte{2}, trusted(), development(t))
	if e != nil {
		t.Fatal(e)
	}
	t.Cleanup(func() { _ = c.Detach(b) })
	for _, f := range []func(context.Context, *pb.OperationRequest) error{
		func(c context.Context, r *pb.OperationRequest) error { _, e := s.GetStatus(c, r); return e }, func(c context.Context, r *pb.OperationRequest) error { _, e := s.Fetch(c, r); return e }, func(c context.Context, r *pb.OperationRequest) error { _, e := s.Cancel(c, r); return e }} {
		check(t, f(ctx(b), req), codes.NotFound)
	}
	// ACK is idempotent even for absent payload; it must not erase a's copy.
	_, e = s.Acknowledge(ctx(b), req)
	check(t, e, codes.OK)
	_, e = s.Observe(ctx(b), &pb.ObserveRequest{OperationId: id(1), Target: "second"})
	check(t, e, codes.OK)
	p, e := s.Fetch(ctx(a), req)
	check(t, e, codes.OK)
	q, e := s.Fetch(ctx(b), req)
	check(t, e, codes.OK)
	if string(p.Envelope) != "first" || string(q.Envelope) != "second" {
		t.Fatal("isolation")
	}
	p.Envelope[0] = 'F'
	fresh, e := s.Fetch(ctx(a), req)
	check(t, e, codes.OK)
	if string(fresh.Envelope) != "first" {
		t.Fatal("shared bytes")
	}
	_, e = s.Acknowledge(ctx(a), req)
	check(t, e, codes.OK)
	wire, e := proto.Marshal(fresh)
	if e != nil || !strings.Contains(string(wire), "first") {
		t.Fatal("payload cleared before serialization")
	}
	for i := 0; i < 2; i++ {
		r, e := s.Observe(ctx(a), &pb.ObserveRequest{OperationId: id(1), Target: "changed"})
		check(t, e, codes.OK)
		if r.GetStatus() != pb.ObservationStatus_OBSERVATION_STATUS_OBSERVED {
			t.Fatal(r)
		}
	}
	_, e = s.Fetch(ctx(a), req)
	check(t, e, codes.NotFound)
	if count.Load() != 2 {
		t.Fatal("replayed")
	}
}
func TestCancelAndCapacity(t *testing.T) {
	entered, release := make(chan struct{}), make(chan struct{})
	var count atomic.Int32
	s, c, a := setup(t, func(context.Context, broker.Request) ([]byte, error) {
		count.Add(1)
		close(entered)
		<-release
		return []byte("late"), nil
	}, 2, time.Minute)
	ticket, _, e := c.Admit(a, [32]byte{1}, broker.Request{})
	if e != nil {
		t.Fatal(e)
	}
	_, e = s.Cancel(ctx(a), &pb.OperationRequest{OperationId: id(1)})
	check(t, e, codes.OK)
	st, e := c.Dispatch(ctx(a), ticket)
	if e != nil || st != broker.NotDispatched {
		t.Fatal(st, e)
	}
	r, e := s.Observe(ctx(a), &pb.ObserveRequest{OperationId: id(1)})
	check(t, e, codes.OK)
	if r.GetStatus() != pb.ObservationStatus_OBSERVATION_STATUS_NOT_DISPATCHED {
		t.Fatal(r)
	}
	done := make(chan *pb.OperationStatus, 1)
	go func() {
		r, e := s.Observe(ctx(a), &pb.ObserveRequest{OperationId: id(2)})
		check(t, e, codes.OK)
		done <- r
	}()
	select {
	case <-entered:
	case <-time.After(time.Second):
		t.Fatal("backend did not enter")
	}
	_, e = s.Observe(ctx(a), &pb.ObserveRequest{OperationId: id(3)})
	check(t, e, codes.ResourceExhausted)
	_, e = s.Cancel(ctx(a), &pb.OperationRequest{OperationId: id(2)})
	check(t, e, codes.OK)
	r, e = s.GetStatus(ctx(a), &pb.OperationRequest{OperationId: id(2)})
	check(t, e, codes.OK)
	if r.GetStatus() != pb.ObservationStatus_OBSERVATION_STATUS_UNKNOWN {
		t.Fatal(r)
	}
	close(release)
	select {
	case r = <-done:
		if r.GetStatus() != pb.ObservationStatus_OBSERVATION_STATUS_UNKNOWN {
			t.Fatal(r)
		}
	case <-time.After(time.Second):
		t.Fatal("observe stuck")
	}
	_, e = s.Fetch(ctx(a), &pb.OperationRequest{OperationId: id(2)})
	check(t, e, codes.NotFound)
	if count.Load() != 1 {
		t.Fatal(count.Load())
	}
}
func TestDeniedAndRedacted(t *testing.T) {
	s, c, a := setup(t, func(context.Context, broker.Request) ([]byte, error) { return nil, errors.New("BACKEND SECRET") }, 10, time.Minute)
	r, e := s.Observe(ctx(a), &pb.ObserveRequest{OperationId: id(1)})
	check(t, e, codes.OK)
	if r.GetStatus() != pb.ObservationStatus_OBSERVATION_STATUS_UNKNOWN {
		t.Fatal(r)
	}
	denied := trusted()
	denied.in.OperationApproved = false
	b, e := c.Attach([32]byte{2}, denied, development(t))
	if e != nil {
		t.Fatal(e)
	}
	t.Cleanup(func() { _ = c.Detach(b) })
	_, e = s.Observe(ctx(b), &pb.ObserveRequest{OperationId: id(1)})
	check(t, e, codes.PermissionDenied)
	for _, tc := range []struct {
		err  error
		code codes.Code
	}{{ErrUnauthenticated, codes.Unauthenticated}, {ErrDenied, codes.PermissionDenied}, {broker.ErrDenied, codes.PermissionDenied}, {broker.ErrIncompatible, codes.FailedPrecondition}, {errors.New("RESOLVER SECRET"), codes.Internal}, {status.Error(codes.InvalidArgument, "RESOLVER SECRET"), codes.Internal}} {
		srv, e := New(c, func(context.Context) (*broker.Attachment, error) { return a, tc.err }, Config{16})
		if e != nil {
			t.Fatal(e)
		}
		for _, e := range calls(srv, ctx(a), nil) {
			check(t, e, tc.code)
			if strings.Contains(e.Error(), "SECRET") {
				t.Fatal("leaked error")
			}
		}
	}
	for _, st := range []broker.Status{0, 255} {
		_, e := operationStatus(st, nil)
		check(t, e, codes.Internal)
	}
	check(t, coreError(errors.New("SECRET")), codes.Internal)
}
func TestPayloadExpiryDoesNotReplay(t *testing.T) {
	var count atomic.Int32
	s, _, a := setup(t, func(context.Context, broker.Request) ([]byte, error) { count.Add(1); return []byte("payload"), nil }, 10, time.Millisecond)
	_, e := s.Observe(ctx(a), &pb.ObserveRequest{OperationId: id(1)})
	check(t, e, codes.OK)
	deadline := time.Now().Add(time.Second)
	for {
		_, e = s.Fetch(ctx(a), &pb.OperationRequest{OperationId: id(1)})
		if status.Code(e) == codes.NotFound {
			break
		}
		if time.Now().After(deadline) {
			t.Fatal("payload did not expire")
		}
		time.Sleep(time.Millisecond)
	}
	r, e := s.GetStatus(ctx(a), &pb.OperationRequest{OperationId: id(1)})
	check(t, e, codes.OK)
	if r.GetStatus() != pb.ObservationStatus_OBSERVATION_STATUS_OBSERVED {
		t.Fatal(r)
	}
	r, e = s.Observe(ctx(a), &pb.ObserveRequest{OperationId: id(1), Target: "changed"})
	check(t, e, codes.OK)
	if r.GetStatus() != pb.ObservationStatus_OBSERVATION_STATUS_OBSERVED || count.Load() != 1 {
		t.Fatal("replay")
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
