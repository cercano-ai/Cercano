package server

import (
	pb "cercano/source/server/pkg/proto"
	"context"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

// CancelClosingTasks cannot initiate a close or grant ownership. The existing
// terminal drain still waits for task results, child cleanup and safe writes.
func (s *Server) CancelClosingTasks(ctx context.Context, r *pb.LifecycleControlRequest) (*pb.LifecycleControlResponse, error) {
	l, err := s.control(ctx, r)
	if err != nil {
		return nil, err
	}
	o := controlOwner(r)
	if o.Conversation == "" || o.Epoch == "" || r.GetDestination().GetHost() == "" || r.GetDestination().GetBuild() == "" {
		return nil, status.Error(codes.InvalidArgument, "exact source owner and destination required")
	}
	if err := validateCutoverDestination(ctx, l, r); err != nil {
		return nil, err
	}
	reply := &pb.LifecycleControlResponse{Identity: l.controlIdentity()}
	// A normal close may win during destination verification. Never redirect a
	// late cancellation to a newer owner of the same conversation.
	state := l.terminalCloses.observe(o)
	if state == terminalComplete {
		return reply, nil
	}
	if state != terminalPending {
		return nil, status.Error(codes.FailedPrecondition, "no pending terminal close for this owner")
	}
	s.taskRunMu.Lock()
	manager := s.taskManager
	s.taskRunMu.Unlock()
	if manager != nil {
		manager.CancelConversation(o.Conversation, o.Epoch)
	}
	return reply, nil
}
