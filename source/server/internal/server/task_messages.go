package server

import (
	"context"
	"strings"

	"cercano/source/server/internal/conversation"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

// GetTaskMessages reads only durable, display-safe child history. It neither
// loads the child into the agent nor attaches a terminal or admits work.
func (s *Server) GetTaskMessages(ctx context.Context, req *proto.GetTaskMessagesRequest) (*proto.GetTaskMessagesResponse, error) {
	parent, task, child := req.GetParentId(), req.GetTaskId(), req.GetChildId()
	if err := s.ValidateTerminalPane(ctx, parent); err != nil {
		return nil, err
	}
	if strings.TrimSpace(parent) == "" || strings.TrimSpace(task) == "" || strings.TrimSpace(child) == "" {
		return nil, status.Error(codes.InvalidArgument, "parent_id, task_id, and child_id required")
	}
	if s.persistSvc == nil {
		return nil, status.Error(codes.Unavailable, "task messages unavailable")
	}
	store, ok := s.persistSvc.Store().(conversation.TaskMessageStore)
	if !ok {
		return nil, status.Error(codes.Unavailable, "task messages unavailable")
	}
	messages, truncated, found, err := store.RecentTaskMessages(ctx, parent, task, child)
	if err != nil {
		if ctx.Err() != nil {
			return nil, status.FromContextError(ctx.Err()).Err()
		}
		return nil, status.Error(codes.Internal, "task messages unavailable")
	}
	if err := s.ValidateTerminalPane(ctx, parent); err != nil {
		return nil, err
	}
	if !found {
		return nil, status.Error(codes.NotFound, "task child not found")
	}
	resp := &proto.GetTaskMessagesResponse{Truncated: truncated}
	for _, message := range messages {
		resp.Messages = append(resp.Messages, &proto.TaskMessage{Role: message.Role, Text: message.Text})
	}
	return resp, nil
}
