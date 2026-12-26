package service

import (
	pb "cercano/source/computeruse/gen/development"
	"cercano/source/computeruse/internal/broker"
	"context"
	"google.golang.org/grpc/codes"
	"testing"
	"time"
)

type readinessFunc func() (pb.ObservationSupport, pb.ObservationAvailability, error)

func (f readinessFunc) ReadReadiness() (pb.ObservationSupport, pb.ObservationAvailability, error) {
	return f()
}

func TestReadinessFreshIdentityAndNoAuthority(t *testing.T) {
	reads := 0
	source := readinessFunc(func() (pb.ObservationSupport, pb.ObservationAvailability, error) { reads++; return 1, 1, nil })
	s, c, a := setupReadiness(t, func(context.Context, broker.Request) ([]byte, error) { return []byte("payload"), nil }, 1, time.Minute, source)
	resolves := 0
	adapter, err := New(c, func(context.Context) (*broker.Attachment, error) { resolves++; return a, nil }, Config{16})
	if err != nil {
		t.Fatal(err)
	}
	for i := 0; i < 20; i++ {
		r, e := adapter.GetReadiness(context.Background(), nil)
		if e != nil || r.GetSupport() != 1 || r.GetAvailability() != 1 {
			t.Fatal(r, e)
		}
	}
	if reads != 20 || resolves != 20 {
		t.Fatal(reads, resolves)
	}
	// Readiness must not consume even the one operation slot or change payload.
	if _, e := s.Observe(ctx(a), &pb.ObserveRequest{OperationId: id(1)}); e != nil {
		t.Fatal(e)
	}
	for i := 0; i < 20; i++ {
		if _, e := s.GetReadiness(ctx(a), nil); e != nil {
			t.Fatal(e)
		}
	}
	p, e := s.Fetch(ctx(a), &pb.OperationRequest{OperationId: id(1)})
	if e != nil || string(p.GetEnvelope()) != "payload" {
		t.Fatal(p, e)
	}
	// Replace authority through the existing fence; available remains informational.
	if e := c.Change(a, func() {}); e != nil {
		t.Fatal(e)
	}
	r, e := s.GetReadiness(ctx(a), nil)
	if e != nil || r.GetAvailability() != 1 {
		t.Fatal(r, e)
	}
	denied, err := c.Attach([32]byte{2}, &auth{}, development(t))
	if err != nil {
		t.Fatal(err)
	}
	r, e = s.GetReadiness(ctx(denied), nil)
	if e != nil || r.GetAvailability() != 1 {
		t.Fatal(r, e)
	}
	_, e = s.Observe(ctx(denied), &pb.ObserveRequest{OperationId: id(2)})
	check(t, e, codes.PermissionDenied)
	if _, e = s.Fetch(ctx(a), &pb.OperationRequest{OperationId: id(1)}); e == nil {
		t.Fatal("revoked payload survived")
	}
}
