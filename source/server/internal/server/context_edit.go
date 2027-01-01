package server

import (
	"context"

	"cercano/source/server/pkg/proto"
)

// ProposeContextEdit implements proto.AgentServer — delegates to persistSvc.
func (s *Server) ProposeContextEdit(ctx context.Context, req *proto.ProposeContextEditRequest) (*proto.ProposeContextEditResponse, error) {
	// The proposal is written from the raw history, tool output included.
	if err := s.authorizeSavedExport(ctx, req.GetConversationId()); err != nil {
		return nil, err
	}
	return s.persistSvc.ProposeContextEdit(ctx, req)
}

// DeleteConversationTurns implements proto.AgentServer — delegates to persistSvc.
func (s *Server) DeleteConversationTurns(ctx context.Context, req *proto.DeleteConversationTurnsRequest) (*proto.DeleteConversationTurnsResponse, error) {
	ctx, work, err := s.beginOrdinaryServiceWork(ctx, req.GetConversationId())
	if err != nil {
		return nil, err
	}
	defer work.finish()
	return s.persistSvc.DeleteConversationTurns(ctx, req)
}
