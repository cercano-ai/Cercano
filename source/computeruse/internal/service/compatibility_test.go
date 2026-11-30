package service

import (
	"context"
	"errors"
	"fmt"
	"sync/atomic"
	"testing"
	"time"

	pb "cercano/source/computeruse/gen/development"
	"cercano/source/computeruse/internal/broker"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

func TestResolverIncompatibilityAllRPCs(t *testing.T) {
	var dispatched atomic.Int32
	good, core, a := setup(t, func(context.Context, broker.Request) ([]byte, error) {
		dispatched.Add(1)
		return []byte("private payload"), nil
	}, 2, time.Minute)
	if _, err := good.Observe(ctx(a), &pb.ObserveRequest{OperationId: id(1)}); err != nil {
		t.Fatal(err)
	}
	// Resolver errors take precedence over even valid attachments and malformed IDs.
	for _, test := range []struct {
		name    string
		err     error
		code    codes.Code
		message string
	}{
		{"incompatible", fmt.Errorf("resolver-secret: %w", broker.ErrIncompatible), codes.FailedPrecondition, "incompatible development contract"},
		{"unauthenticated", errors.Join(broker.ErrIncompatible, ErrUnauthenticated), codes.Unauthenticated, "authentication required"},
		{"denied", errors.Join(broker.ErrIncompatible, ErrDenied), codes.PermissionDenied, "access denied"},
		{"broker-denied", errors.Join(broker.ErrIncompatible, broker.ErrDenied), codes.PermissionDenied, "access denied"},
	} {
		t.Run(test.name, func(t *testing.T) {
			bad, err := New(core, func(context.Context) (*broker.Attachment, error) { return a, test.err }, Config{MaxTargetBytes: 16})
			if err != nil {
				t.Fatal(err)
			}
			for _, op := range [][]byte{nil, id(1), id(2)} {
				for _, err := range calls(bad, context.Background(), op) {
					check(t, err, test.code)
					if status.Convert(err).Message() != test.message {
						t.Fatal("unsanitized resolution error")
					}
				}
			}
			if dispatched.Load() != 1 {
				t.Fatal("resolver error dispatched backend")
			}
			st, err := good.GetStatus(ctx(a), &pb.OperationRequest{OperationId: id(1)})
			if err != nil || st.GetStatus() != pb.ObservationStatus_OBSERVATION_STATUS_OBSERVED {
				t.Fatal("existing status changed", err)
			}
			data, err := good.Fetch(ctx(a), &pb.OperationRequest{OperationId: id(1)})
			if err != nil || string(data.GetEnvelope()) != "private payload" {
				t.Fatal("existing payload changed", err)
			}
		})
	}
	// Failed RPCs reserved no operation fence or capacity and did not detach peers.
	b, err := core.Attach([32]byte{2}, trusted(), development(t))
	if err != nil {
		t.Fatal(err)
	}
	if _, err = good.Observe(ctx(b), &pb.ObserveRequest{OperationId: id(2)}); err != nil {
		t.Fatal(err)
	}
	if dispatched.Load() != 2 {
		t.Fatal("next compatible client unusable")
	}
}
