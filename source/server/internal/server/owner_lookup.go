package server

import (
	"context"
	"database/sql"
	"errors"

	"cercano/source/server/internal/conversation"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

// LookupConversationOwner discloses the exact durable owner so a client can
// reconnect to it. It reads only the store and private host records. In particular
// it does not depend on whether this platform or install can inspect or stop hosts.
func (s *Server) LookupConversationOwner(ctx context.Context, r *pb.LookupConversationOwnerRequest) (*pb.LookupConversationOwnerResponse, error) {
	l, err := s.control(ctx, &pb.LifecycleControlRequest{Target: r.GetTarget()})
	if err != nil {
		return nil, err
	}
	if r.GetConversationId() == "" {
		return nil, status.Error(codes.InvalidArgument, "conversation ID required")
	}
	self := l.controlIdentity()
	reply := &pb.LookupConversationOwnerResponse{Identity: self, State: pb.ConversationOwnerState_CONVERSATION_OWNER_STATE_UNOWNED}
	v, err := conversation.ReadOwnership(ctx, l.store, r.ConversationId)
	if errors.Is(err, sql.ErrNoRows) {
		return reply, nil
	}
	if err != nil {
		return nil, err
	}
	switch v.State {
	case "released":
		return reply, nil
	case "owned":
		reply.State = pb.ConversationOwnerState_CONVERSATION_OWNER_STATE_OWNED
	case "reserved":
		reply.State = pb.ConversationOwnerState_CONVERSATION_OWNER_STATE_RESERVED
	default:
		return nil, status.Error(codes.FailedPrecondition, "unknown conversation ownership state")
	}
	if v.Owner == "" || v.Epoch == "" {
		return nil, status.Error(codes.FailedPrecondition, "incomplete conversation ownership")
	}
	reply.Owner = &pb.LifecycleOwner{Conversation: r.ConversationId, Host: v.Owner, Epoch: v.Epoch}
	if v.State == "reserved" {
		return reply, nil // no longer attachable at the source
	}
	if v.Owner == self.Host {
		reply.OwnerIdentity = self
		return reply, nil
	}
	source, endpoint, err := l.recoverySourceBounded(ctx, v.Owner)
	if err != nil {
		return nil, err
	}
	if source.GetHost() != v.Owner || source.GetStore() != self.Store || source.GetContract() != self.Contract || source.GetSchema() != self.Schema || source.GetBuild() == "" || !controlLoopback(endpoint) {
		return nil, status.Error(codes.FailedPrecondition, "exact compatible owner record required")
	}
	reply.OwnerIdentity = source
	return reply, nil
}
