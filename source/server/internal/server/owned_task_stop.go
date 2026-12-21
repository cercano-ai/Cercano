package server

import (
	"cercano/source/server/internal/broker"
	"cercano/source/server/pkg/proto"
	"context"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/status"
	"strings"
)

func (s *Server) StopOwnedTask(ctx context.Context, req *proto.StopOwnedTaskRequest) (*proto.StopOwnedTaskResponse, error) {
	if strings.TrimSpace(req.GetParentId()) == "" || strings.TrimSpace(req.GetChildId()) == "" || strings.TrimSpace(req.GetTaskId()) == "" || len(metadata.ValueFromIncomingContext(ctx, "cercano-takeover-terminal")) != 0 {
		return nil, status.Error(codes.InvalidArgument, "exact task binding required")
	}
	owner, terminal, err := ParseTerminalBinding(ctx, req.ParentId)
	if err != nil {
		return nil, err
	}
	l, err := s.lifecycle()
	if err != nil {
		return nil, err
	}
	denied := status.Error(codes.PermissionDenied, "current attached terminal required")
	l.mu.Lock()
	if l.admission.ValidateTerminal(owner, terminal) != nil {
		l.mu.Unlock()
		return nil, denied
	}
	ctx, ticket, err := s.beginRetainedWorkLocked(ctx, owner, broker.ForegroundWork, l)
	l.mu.Unlock()
	if err != nil {
		return nil, denied
	}
	m := s.taskRunManager()
	if m == nil {
		_ = ticket.Complete()
		return nil, status.Error(codes.FailedPrecondition, "task manager unavailable")
	}
	requested, err := m.RequestOwnedStop(ctx, owner, terminal, req.TaskId, req.ChildId)
	if completion := ticket.Complete(); err != nil || completion != nil {
		return nil, status.Error(codes.FailedPrecondition, "stop not confirmed")
	}
	return &proto.StopOwnedTaskResponse{Requested: requested}, nil
}
