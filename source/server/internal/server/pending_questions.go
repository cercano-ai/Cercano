package server

import (
	"context"
	"database/sql"
	"errors"

	"cercano/source/server/internal/conversation"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/status"
)

// GetPendingQuestions reads a saved main chat's open prose questions. Like the
// saved history reader it may name a chat the caller does not control, but on a
// coexistence host the caller must hold an attached terminal on its own chat.
// It never enrolls a terminal, observes a launch, or changes ownership or requests.
func (s *Server) GetPendingQuestions(ctx context.Context, req *proto.GetPendingQuestionsRequest) (*proto.InputRequestState, error) {
	if err := s.authorizeSavedRead(ctx); err != nil {
		return nil, err
	}
	id := req.GetConversationId()
	if id == "" {
		return nil, status.Error(codes.InvalidArgument, "conversation_id is required")
	}
	if s.resumePersistenceUnavailable() {
		return nil, resumePersistenceUnavailableError()
	}
	info, err := s.persistSvc.Store().Get(ctx, id)
	if err != nil {
		if ctx.Err() != nil {
			return nil, status.FromContextError(ctx.Err()).Err()
		}
		if errors.Is(err, sql.ErrNoRows) {
			return nil, status.Error(codes.NotFound, "chat not found")
		}
		return nil, status.Error(codes.Internal, "pending questions unavailable")
	}
	if info.ParentID != "" || info.Kind == "subagent" {
		return nil, status.Error(codes.NotFound, "chat not found")
	}
	before, err := s.questionHostState(ctx, id)
	if err != nil {
		return nil, err
	}
	state := &proto.InputRequestState{ConversationId: id, Snapshot: true}
	for _, q := range s.inputRequests.openProse(id) {
		state.Opened = append(state.Opened, &proto.InputRequest{Id: q.Id, Source: q.Source, Question: q.Question, Kind: q.Kind})
	}
	// Ownership or the caller's authority may have changed during the read.
	after, err := s.questionHostState(ctx, id)
	if err != nil {
		return nil, err
	}
	if before != after {
		return nil, status.Error(codes.FailedPrecondition, "chat ownership changed")
	}
	if err := s.authorizeSavedRead(ctx); err != nil {
		return nil, err
	}
	return state, nil
}

// authorizeSavedRead only checks existing state. ValidateTerminalPane is not
// used here because it can record a launch as delivered.
func (s *Server) authorizeSavedRead(ctx context.Context) error {
	l := s.coexistence
	if l == nil {
		return nil // same scope as saved history on this host
	}
	md, _ := metadata.FromIncomingContext(ctx)
	bound := md.Get("cercano-conversation-id")
	if len(bound) != 1 {
		return status.Error(codes.InvalidArgument, "missing or duplicate terminal binding")
	}
	owner, terminal, err := ParseTerminalBinding(ctx, bound[0])
	if err != nil {
		return err
	}
	l.mu.Lock()
	defer l.mu.Unlock()
	if !l.currentAndAdmissibleLocked(owner) || !l.owners[owner.Conversation].UsableFor(l.store) ||
		l.admission.ValidateTerminal(owner, terminal) != nil {
		return status.Error(codes.PermissionDenied, "attached terminal on current owner required")
	}
	return nil
}

// questionHostState confirms this process was the chat's latest host. Questions
// live in process memory, so any other host's copy may already be answered.
func (s *Server) questionHostState(ctx context.Context, id string) (conversation.OwnershipState, error) {
	l := s.coexistence
	if l == nil {
		return conversation.OwnershipState{}, nil
	}
	state, err := conversation.ReadOwnership(ctx, l.store, id)
	if err != nil && !errors.Is(err, sql.ErrNoRows) {
		if ctx.Err() != nil {
			return state, status.FromContextError(ctx.Err()).Err()
		}
		return state, status.Error(codes.Internal, "chat ownership unavailable")
	}
	if err != nil || state.Owner != l.options.Host || state.State != "owned" && state.State != "released" {
		return state, status.Error(codes.FailedPrecondition, "pending questions are not held by this host")
	}
	return state, nil
}
