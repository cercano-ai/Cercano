package server

import (
	"context"
	"database/sql"
	"errors"

	"cercano/source/server/internal/conversation"
	persistsvc "cercano/source/server/internal/hostsvc/persistence"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/status"
)

// historyAccess is one caller's right to read one saved chat.
//
// A host without terminal ownership cannot verify who controls a chat, so every
// client there reads messages only.
//
// On a coexistence host:
//   - the attached terminal of the current owner reads its own chat and that chat's
//     sub-agents in full;
//   - the same terminal reads other main chats as messages only;
//   - a client that holds the current binding but is not attached (a viewer, or a
//     client waiting to take over) reads the bound chat and its sub-agents as
//     messages only.
//
// Everyone else is refused. Reading never enrolls a terminal or changes ownership.
type historyAccess struct {
	messagesOnly bool
	check        func() error // the caller can lose access during a read
}

func (a historyAccess) recheck() error {
	if a.check == nil {
		return nil
	}
	return a.check()
}

func (s *Server) authorizeSavedHistory(ctx context.Context, target string) (historyAccess, error) {
	if s.coexistence == nil {
		return historyAccess{messagesOnly: true}, nil
	}
	if len(metadata.ValueFromIncomingContext(ctx, "cercano-takeover-terminal")) != 0 {
		return historyAccess{}, status.Error(codes.InvalidArgument, "takeover not allowed")
	}
	attached := func() error { return s.authorizeSavedRead(ctx) }
	access := historyAccess{check: attached}
	if err := attached(); err != nil {
		if status.Code(err) != codes.PermissionDenied {
			return historyAccess{}, err
		}
		access = historyAccess{messagesOnly: true, check: func() error { return s.authorizeBoundRead(ctx) }}
		if err := access.recheck(); err != nil {
			return historyAccess{}, err
		}
	}
	// Both checks accepted exactly one bound conversation.
	bound := metadata.ValueFromIncomingContext(ctx, "cercano-conversation-id")[0]
	owned, subagent, err := s.inOwnedTree(ctx, bound, target)
	if err != nil {
		return historyAccess{}, err
	}
	if !owned {
		if access.messagesOnly || subagent {
			return historyAccess{}, status.Error(codes.PermissionDenied, "saved chat is not available to this client")
		}
		access.messagesOnly = true
	}
	return access, nil
}

// authorizeBoundRead accepts a caller that names the current owner exactly and whose
// terminal was not replaced. It does not require an attached terminal.
func (s *Server) authorizeBoundRead(ctx context.Context) error {
	bound := metadata.ValueFromIncomingContext(ctx, "cercano-conversation-id")
	if len(bound) != 1 {
		return status.Error(codes.InvalidArgument, "missing or duplicate terminal binding")
	}
	owner, terminal, err := ParseTerminalBinding(ctx, bound[0])
	if err != nil {
		return err
	}
	l := s.coexistence
	l.mu.Lock()
	defer l.mu.Unlock()
	if !l.currentAndAdmissibleLocked(owner) || !l.owners[owner.Conversation].UsableFor(l.store) ||
		l.admission.CheckTerminal(owner, terminal) != nil {
		return status.Error(codes.PermissionDenied, "current owner binding required")
	}
	return nil
}

// inOwnedTree reports whether target is the owned chat or one of its sub-agents at
// any depth, and otherwise whether target is a sub-agent of another chat.
func (s *Server) inOwnedTree(ctx context.Context, owner, target string) (owned, subagent bool, err error) {
	if target == owner {
		return true, false, nil
	}
	if s.resumePersistenceUnavailable() {
		return false, false, resumePersistenceUnavailableError()
	}
	seen := map[string]bool{}
	for id := target; id != "" && !seen[id]; {
		if id == owner {
			return true, true, nil
		}
		seen[id] = true
		info, err := s.persistSvc.Store().Get(ctx, id)
		if errors.Is(err, sql.ErrNoRows) {
			if id == target {
				return false, false, status.Error(codes.NotFound, "chat not found")
			}
			return false, true, nil
		}
		if err != nil {
			if ctx.Err() != nil {
				return false, false, status.FromContextError(ctx.Err()).Err()
			}
			return false, false, status.Error(codes.Internal, "chat ownership unavailable")
		}
		// Only sub-agents inherit access from a parent.
		if info.Kind != "subagent" {
			return false, subagent || info.ParentID != "", nil
		}
		subagent = true
		id = info.ParentID
	}
	return false, true, nil
}

// checkedRead runs one unary read and drops its result if access ended meanwhile.
func checkedRead[T any](a historyAccess, read func() (*T, error)) (*T, error) {
	out, err := read()
	if err != nil {
		return nil, err
	}
	if err := a.recheck(); err != nil {
		return nil, err
	}
	return out, nil
}

// checkedSend confirms access before every message of a history stream.
func checkedSend[T any](a historyAccess, send func(*T) error) func(*T) error {
	return func(m *T) error {
		if err := a.recheck(); err != nil {
			return err
		}
		return send(m)
	}
}

func (s *Server) historyStore() conversation.Store { return s.persistSvc.Store() }

// loadUnownedChat keeps resume working on a host without terminal ownership: the
// agent still loads the chat, but the client receives none of what was loaded.
func (s *Server) loadUnownedChat(ctx context.Context, id string) error {
	if s.coexistence != nil {
		return nil // readers never load a chat into the agent
	}
	_, err := s.persistSvc.ResumeConversation(ctx, &proto.ResumeConversationRequest{ConversationId: id})
	return err
}

func (s *Server) readSavedHistory(ctx context.Context, req *proto.ResumeConversationRequest) (*proto.ResumeConversationResponse, error) {
	access, err := s.authorizeSavedHistory(ctx, req.GetConversationId())
	if err != nil {
		return nil, err
	}
	return checkedRead(access, func() (*proto.ResumeConversationResponse, error) {
		if access.messagesOnly {
			if err := s.loadUnownedChat(ctx, req.GetConversationId()); err != nil {
				return nil, err
			}
			return persistsvc.ReadMessages(ctx, s.historyStore(), req.GetConversationId())
		}
		return s.persistSvc.ResumeConversation(ctx, req)
	})
}

type checkedHistoryStream struct {
	proto.Agent_StreamResumeConversationServer
	send func(*proto.ResumeConversationChunk) error
}

func (c checkedHistoryStream) Send(m *proto.ResumeConversationChunk) error { return c.send(m) }

func (s *Server) streamSavedHistory(req *proto.ResumeConversationRequest, stream proto.Agent_StreamResumeConversationServer) error {
	access, err := s.authorizeSavedHistory(stream.Context(), req.GetConversationId())
	if err != nil {
		return err
	}
	send := checkedSend(access, stream.Send)
	if access.messagesOnly {
		if err := s.loadUnownedChat(stream.Context(), req.GetConversationId()); err != nil {
			return err
		}
		return persistsvc.StreamMessages(stream.Context(), s.historyStore(), req.GetConversationId(), send)
	}
	return s.persistSvc.StreamResumeConversation(req, checkedHistoryStream{stream, send})
}

type checkedViewportStream struct {
	proto.Agent_StreamResumeConversationViewportFirstServer
	send func(*proto.ResumeConversationViewportFirstEvent) error
}

func (c checkedViewportStream) Send(m *proto.ResumeConversationViewportFirstEvent) error {
	return c.send(m)
}

func (s *Server) streamSavedHistoryPages(req *proto.ResumeConversationViewportFirstRequest, stream proto.Agent_StreamResumeConversationViewportFirstServer) error {
	access, err := s.authorizeSavedHistory(stream.Context(), req.GetConversationId())
	if err != nil {
		return err
	}
	send := checkedSend(access, stream.Send)
	if access.messagesOnly {
		// A client that later takes control knows to load the full history again.
		if err := stream.SetHeader(metadata.Pairs("cercano-history-access", "messages")); err != nil {
			return err
		}
		return persistsvc.StreamMessagesViewportFirst(stream.Context(), s.historyStore(), req, func(m *proto.ResumeConversationViewportFirstEvent) error {
			if m.Kind == proto.ResumeConversationViewportFirstEvent_HYDRATION_COMPLETE {
				if err := s.loadUnownedChat(stream.Context(), req.GetConversationId()); err != nil {
					return err
				}
			}
			return send(m)
		})
	}
	return s.persistSvc.StreamResumeConversationViewportFirst(req, checkedViewportStream{stream, send})
}

func (s *Server) readSavedTurns(ctx context.Context, req *proto.GetConversationTurnsRequest) (*proto.GetConversationTurnsResponse, error) {
	access, err := s.authorizeSavedHistory(ctx, req.GetConversationId())
	if err != nil {
		return nil, err
	}
	return checkedRead(access, func() (*proto.GetConversationTurnsResponse, error) {
		if access.messagesOnly && s.historyStore() != nil && req.GetConversationId() != "" {
			return persistsvc.ReadMessageTurns(ctx, s.historyStore(), req.GetConversationId())
		}
		return s.persistSvc.GetConversationTurns(ctx, req)
	})
}

// readSavedCompaction leaves out the summary for readers: it is written from tool output.
func (s *Server) readSavedCompaction(ctx context.Context, req *proto.GetCompactionStateRequest) (*proto.GetCompactionStateResponse, error) {
	access, err := s.authorizeSavedHistory(ctx, req.GetConversationId())
	if err != nil {
		return nil, err
	}
	return checkedRead(access, func() (*proto.GetCompactionStateResponse, error) {
		out, err := s.persistSvc.GetCompactionState(ctx, req)
		if err == nil && access.messagesOnly {
			out.ConsolidatedSummary = ""
		}
		return out, err
	})
}

// exportSavedContext is for the owner only: the export is the raw model history.
func (s *Server) exportSavedContext(ctx context.Context, req *proto.ExportContextRequest) (*proto.ExportContextResponse, error) {
	if err := s.authorizeSavedExport(ctx, req.GetConversationId()); err != nil {
		return nil, err
	}
	return checkedRead(historyAccess{check: func() error { return s.authorizeSavedExport(ctx, req.GetConversationId()) }},
		func() (*proto.ExportContextResponse, error) { return s.persistSvc.ExportContext(ctx, req) })
}

func (s *Server) authorizeSavedExport(ctx context.Context, id string) error {
	access, err := s.authorizeSavedHistory(ctx, id)
	if err == nil && access.messagesOnly {
		err = status.Error(codes.PermissionDenied, "this needs verified control of the chat")
	}
	return err
}

// hideRecap removes the recap unless the caller controls the chat: it is written from
// the raw history. Other metadata stays readable. Call it after the read, so a caller
// that lost control meanwhile gets no recap.
func (s *Server) hideRecap(ctx context.Context, c *proto.Conversation) {
	if c.GetRecap() == "" {
		return
	}
	if access, err := s.authorizeSavedHistory(ctx, c.GetId()); err != nil || access.messagesOnly {
		c.Recap = ""
	}
}

// hideListedRecaps is hideRecap for the main-chat list. A caller controls at most the
// one chat its terminal is attached to.
func (s *Server) hideListedRecaps(ctx context.Context, listed []*proto.Conversation) {
	controlled := ""
	if s.coexistence != nil && s.authorizeSavedRead(ctx) == nil {
		controlled = metadata.ValueFromIncomingContext(ctx, "cercano-conversation-id")[0]
	}
	for _, c := range listed {
		if controlled == "" || c.GetId() != controlled {
			c.Recap = ""
		}
	}
}

// suggestSavedPrompt gives the model only what the caller may read itself.
func (s *Server) suggestSavedPrompt(ctx context.Context, req *proto.SuggestNextPromptRequest) (*proto.SuggestNextPromptResponse, error) {
	access, err := s.authorizeSavedHistory(ctx, req.GetConversationId())
	if err != nil {
		return nil, err
	}
	return checkedRead(access, func() (*proto.SuggestNextPromptResponse, error) {
		if access.messagesOnly {
			return s.persistSvc.SuggestNextPromptFromMessages(ctx, req)
		}
		return s.persistSvc.SuggestNextPrompt(ctx, req)
	})
}
