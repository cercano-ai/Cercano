package server

import (
	"cercano/source/server/internal/routingwire"
	"cercano/source/server/pkg/proto"
	"context"

	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
	pb "google.golang.org/protobuf/proto"
)

// UpdateRoutingAssignments atomically saves a complete routing draft. Absence
// preserves existing assignments; a present empty draft explicitly clears them.
func (s *Server) UpdateRoutingAssignments(ctx context.Context, req *proto.UpdateRoutingAssignmentsRequest) (*proto.UpdateRoutingAssignmentsResponse, error) {
	return s.updateRoutingAssignments(ctx, nil, req.GetAssignments())
}

func (s *Server) CompareAndUpdateRouting(ctx context.Context, req *proto.CompareAndUpdateRoutingRequest) (*proto.UpdateRoutingAssignmentsResponse, error) {
	if req.GetExpected() == nil || req.GetAssignments() == nil {
		return nil, status.Error(codes.InvalidArgument, "expected and assignments are required")
	}
	return s.updateRoutingAssignments(ctx, req.Expected, req.Assignments)
}

func (s *Server) updateRoutingAssignments(ctx context.Context, expected, assignments *proto.RoutingAssignments) (*proto.UpdateRoutingAssignmentsResponse, error) {
	s.configApplyMu.Lock()
	defer s.configApplyMu.Unlock()
	ctx, work, err := s.beginOrdinaryServiceWork(ctx, "")
	if err != nil {
		return nil, err
	}
	defer work.finish()
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	if assignments == nil {
		return &proto.UpdateRoutingAssignmentsResponse{Ok: true}, nil
	}
	candidate := s.cfgSvc.Get()
	if expected != nil && !pb.Equal(expected, routingwire.Assignments(candidate)) {
		return nil, status.Error(codes.Aborted, "routing assignments changed; refresh before retrying")
	}
	routingwire.ApplyAssignments(&candidate, assignments)
	if err := candidate.ValidateRouting(); err != nil {
		return &proto.UpdateRoutingAssignmentsResponse{Error: err.Error()}, nil
	}
	if err := s.cfgSvc.SaveAndSet(candidate); err != nil {
		return &proto.UpdateRoutingAssignmentsResponse{Error: err.Error()}, nil
	}
	response := &proto.UpdateRoutingAssignmentsResponse{Ok: true}
	if err := s.rebuildCloud(); err != nil {
		response.Warning = err.Error()
	}
	s.broadcastConfigChanged("routing_assignments", "")
	return response, nil
}
