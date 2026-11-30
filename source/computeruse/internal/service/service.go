// Package service adapts the unstable development observation API to broker.
// It provides no listener, registration or transport implementation. The optional
// localauth bridge consumes server handshake evidence; authorization is injected.
package service

import (
	"context"
	"errors"
	"unicode/utf8"

	pb "cercano/source/computeruse/gen/development"
	"cercano/source/computeruse/internal/broker"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

// AttachmentResolver is supplied by trusted composition. It MUST authenticate
// context and return its trusted attachment, never trust metadata, caller labels,
// or request fields as identity. This adapter does not authenticate transport.
// Return ErrUnauthenticated for missing authentication, ErrDenied for a denied
// identity. Authenticate before compatibility admission through Core.Attach with
// connection-bound development metadata; never return a bypass attachment.
// Return broker.ErrIncompatible for stale/missing development metadata. It maps
// to FailedPrecondition, not authentication success or desktop authority. Other
// errors are treated as internal failures and always redacted.
type AttachmentResolver func(context.Context) (*broker.Attachment, error)

var (
	ErrUnauthenticated = errors.New("service: authentication required")
	ErrDenied          = errors.New("service: identity denied")
	ErrConfig          = errors.New("service: invalid configuration")
)

// Config has no defaults. MaxTargetBytes is an explicit positive byte cap;
// target syntax/selector semantics belong to the backend, not this adapter.
type Config struct{ MaxTargetBytes int }

type Server struct {
	pb.UnimplementedDevelopmentObservationServiceServer
	core           *broker.Core
	resolve        AttachmentResolver
	maxTargetBytes int
}

var _ pb.DevelopmentObservationServiceServer = (*Server)(nil)

// New requires a core constructed by broker.New, NewWithRuntime or NewWithReadiness.
func New(core *broker.Core, resolve AttachmentResolver, cfg Config) (*Server, error) {
	if core == nil || resolve == nil || cfg.MaxTargetBytes <= 0 {
		return nil, ErrConfig
	}
	return &Server{core: core, resolve: resolve, maxTargetBytes: cfg.MaxTargetBytes}, nil
}

func (s *Server) identity(ctx context.Context) (*broker.Attachment, error) {
	a, err := s.resolve(ctx)
	switch {
	case errors.Is(err, ErrUnauthenticated):
		return nil, status.Error(codes.Unauthenticated, "authentication required")
	case errors.Is(err, ErrDenied), errors.Is(err, broker.ErrDenied):
		return nil, status.Error(codes.PermissionDenied, "access denied")
	case errors.Is(err, broker.ErrIncompatible):
		return nil, status.Error(codes.FailedPrecondition, "incompatible development contract")
	case err != nil:
		return nil, status.Error(codes.Internal, "identity resolution failed")
	case a == nil:
		return nil, status.Error(codes.Unauthenticated, "authentication required")
	default:
		return a, nil
	}
}

func operationID(raw []byte) ([32]byte, error) {
	var id [32]byte
	if len(raw) != len(id) {
		return id, status.Error(codes.InvalidArgument, "invalid operation ID")
	}
	nonzero := false
	for _, b := range raw {
		nonzero = nonzero || b != 0
	}
	if !nonzero {
		return id, status.Error(codes.InvalidArgument, "invalid operation ID")
	}
	copy(id[:], raw)
	return id, nil
}

func coreError(err error) error {
	switch {
	case err == nil:
		return nil
	case errors.Is(err, broker.ErrInvalid):
		return status.Error(codes.InvalidArgument, "invalid request")
	case errors.Is(err, broker.ErrDenied):
		return status.Error(codes.PermissionDenied, "access denied")
	case errors.Is(err, broker.ErrCapacity):
		return status.Error(codes.ResourceExhausted, "capacity exhausted")
	case errors.Is(err, broker.ErrUnavailable):
		return status.Error(codes.NotFound, "unavailable")
	default:
		return status.Error(codes.Internal, "operation failed")
	}
}

func operationStatus(st broker.Status, err error) (*pb.OperationStatus, error) {
	if err != nil {
		return nil, coreError(err)
	}
	var wire pb.ObservationStatus
	switch st {
	case broker.Admitted:
		wire = pb.ObservationStatus_OBSERVATION_STATUS_ADMITTED
	case broker.Dispatched:
		wire = pb.ObservationStatus_OBSERVATION_STATUS_DISPATCHED
	case broker.Observed:
		wire = pb.ObservationStatus_OBSERVATION_STATUS_OBSERVED
	case broker.Unknown:
		wire = pb.ObservationStatus_OBSERVATION_STATUS_UNKNOWN
	case broker.NotDispatched:
		wire = pb.ObservationStatus_OBSERVATION_STATUS_NOT_DISPATCHED
	case broker.Expired:
		wire = pb.ObservationStatus_OBSERVATION_STATUS_EXPIRED
	default:
		return nil, status.Error(codes.Internal, "invalid operation state")
	}
	return &pb.OperationStatus{Status: wire}, nil
}

func (s *Server) Observe(ctx context.Context, req *pb.ObserveRequest) (*pb.OperationStatus, error) {
	a, err := s.identity(ctx)
	if err != nil {
		return nil, err
	}
	id, err := operationID(req.GetOperationId())
	if err != nil {
		return nil, err
	}
	target := req.GetTarget()
	if len(target) > s.maxTargetBytes || !utf8.ValidString(target) {
		return nil, status.Error(codes.InvalidArgument, "invalid target")
	}
	ticket, st, err := s.core.Admit(a, id, broker.Request{Target: target})
	if err == nil && ticket != nil {
		st, err = s.core.Dispatch(ctx, ticket)
	}
	return operationStatus(st, err)
}

func (s *Server) operation(ctx context.Context, req *pb.OperationRequest) (*broker.Attachment, [32]byte, error) {
	a, err := s.identity(ctx)
	if err != nil {
		return nil, [32]byte{}, err
	}
	id, err := operationID(req.GetOperationId())
	return a, id, err
}
func (s *Server) GetStatus(ctx context.Context, req *pb.OperationRequest) (*pb.OperationStatus, error) {
	a, id, err := s.operation(ctx, req)
	if err != nil {
		return nil, err
	}
	return operationStatus(s.core.Status(a, id))
}

// Fetch transfers owned envelope bytes to the response. They must not be cleared
// before serialization. The caller/transport owns subsequent retention, disposal,
// and any copies; broker ACK/expiry cannot erase this returned copy.
func (s *Server) Fetch(ctx context.Context, req *pb.OperationRequest) (*pb.ObservationPayload, error) {
	a, id, err := s.operation(ctx, req)
	if err != nil {
		return nil, err
	}
	data, err := s.core.Fetch(a, id)
	if err != nil {
		return nil, coreError(err)
	}
	return &pb.ObservationPayload{Envelope: data}, nil
}

// Acknowledge releases only existing payload, not future publication.
func (s *Server) Acknowledge(ctx context.Context, req *pb.OperationRequest) (*pb.OperationReceipt, error) {
	a, id, err := s.operation(ctx, req)
	if err != nil {
		return nil, err
	}
	if err = s.core.ACK(a, id); err != nil {
		return nil, coreError(err)
	}
	return &pb.OperationReceipt{}, nil
}

// Cancel is advisory: its receipt does not assert that backend work stopped.
// Status remains the broker's honest NotDispatched/Unknown/terminal outcome.
func (s *Server) Cancel(ctx context.Context, req *pb.OperationRequest) (*pb.OperationReceipt, error) {
	a, id, err := s.operation(ctx, req)
	if err != nil {
		return nil, err
	}
	if err = s.core.Cancel(a, id); err != nil {
		return nil, coreError(err)
	}
	return &pb.OperationReceipt{}, nil
}

// GetReadiness authenticates before reading informational, non-authorizing state.
func (s *Server) GetReadiness(ctx context.Context, _ *pb.ReadinessRequest) (*pb.ObservationReadiness, error) {
	a, err := s.identity(ctx)
	if err != nil {
		return nil, err
	}
	readiness, err := s.core.GetReadiness(a)
	if err != nil {
		return nil, coreError(err)
	}
	return readiness, nil
}
