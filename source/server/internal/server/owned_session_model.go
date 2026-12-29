package server

import (
	"context"
	"encoding/json"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/chatroute"
	persistsvc "cercano/source/server/internal/hostsvc/persistence"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/status"
)

// ChangeOwnedSessionModel never enrolls a terminal or takes over a conversation.
func (s *Server) ChangeOwnedSessionModel(ctx context.Context, req *proto.SessionModelRequest) (*proto.SessionModelResponse, error) {
	switch req.GetAction() {
	case "set", "tier", "follow", "clear":
	default:
		return nil, status.Error(codes.InvalidArgument, "expected a session model change")
	}
	if s.coexistence == nil {
		return nil, status.Error(codes.FailedPrecondition, "attached session required")
	}
	owner, id, err := ParseTerminalBinding(ctx, req.GetConversationId())
	if err != nil {
		return nil, err
	}
	if len(metadata.ValueFromIncomingContext(ctx, "cercano-takeover-terminal")) != 0 {
		return nil, status.Error(codes.InvalidArgument, "takeover not allowed")
	}
	l, err := s.lifecycle()
	if err != nil {
		return nil, err
	}
	denied := status.Error(codes.PermissionDenied, "current attached terminal required")
	l.mu.Lock()
	if l.admission.ValidateTerminal(owner, id) != nil {
		l.mu.Unlock()
		return nil, denied
	}
	ctx, ticket, err := s.beginRetainedWorkLocked(ctx, owner, broker.ForegroundWork, l)
	l.mu.Unlock()
	if err != nil {
		return nil, denied
	}
	// Resolve the route outside the lifecycle lock. Serialize the final check and
	// both storage operations with BeginTerminalStream's terminal takeover.
	write := func(ctx context.Context, store chatroute.Store, conv string, route *chatroute.Route) error {
		l.mu.Lock()
		defer l.mu.Unlock()
		if !l.ready[owner] || l.admission.ValidateTerminal(owner, id) != nil {
			return denied
		}
		if err := ctx.Err(); err != nil {
			return err
		}
		if route != nil {
			if err := s.persistSvc.Store().EnsureConversation(ctx, conv, req.WorkDir, ""); err != nil {
				persistsvc.ReportWriteFailure(ctx, err)
				return err
			}
		}
		return writeSessionChatRoute(ctx, store, conv, route)
	}
	result, err := s.sessionModelWithWriter(ctx, owner.Conversation, chatroute.Request{Action: req.Action, Profile: req.Profile, Model: req.Model}, write)
	completion := ticket.Complete()
	if err != nil {
		return nil, err
	}
	if completion != nil {
		return nil, status.Error(codes.FailedPrecondition, "session change not confirmed")
	}
	data, err := json.Marshal(result)
	if err != nil {
		return nil, err
	}
	return &proto.SessionModelResponse{ResultJson: data, SupportsOwnedChange: true}, nil
}
