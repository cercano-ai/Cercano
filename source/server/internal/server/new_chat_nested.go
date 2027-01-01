package server

import (
	"context"
	"database/sql"
	"encoding/json"
	"errors"
	"strings"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	toolssvc "cercano/source/server/internal/hostsvc/tools"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/runner"
	"cercano/source/server/pkg/approvaldisclosure"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

// executionKickoff opens the first turn of every chat started from an offer.
const executionKickoff = conversation.ExecutionMarker

// isExecutionChat reads the durable marker. The host alone writes system turns,
// so neither a person nor a model can create one.
func (s *Server) isExecutionChat(ctx context.Context, id string) bool {
	if id == "" || s.persistSvc == nil || s.persistSvc.Store() == nil {
		return false
	}
	turns, err := s.persistSvc.Store().GetTurnPage(ctx, id, 0, 1)
	return err == nil && len(turns) == 1 && turns[0].Role == string(llm.RoleSystem) &&
		strings.HasPrefix(turns[0].Content, executionKickoff)
}

// refuseUnboundRun keeps an unfinished plan run readable but not continuable on
// a host that cannot prove who owns it. An unreadable ledger also refuses.
func (s *Server) refuseUnboundRun(ctx context.Context, id string) error {
	if s.coexistence != nil || !s.isExecutionChat(ctx, id) {
		return nil
	}
	if _, err := s.persistSvc.Store().GetActiveAutonomyRun(ctx, id); errors.Is(err, sql.ErrNoRows) {
		return nil
	}
	return status.Error(codes.FailedPrecondition, "this plan run is view-only here: this agent cannot verify its owner")
}

// installDispatchAuthority gives delegated helpers their exact ownership and,
// inside execution chats only, a way to ask that chat's owner.
func (s *Server) installDispatchAuthority(tools *toolssvc.Service) {
	tools.SetDispatchScope(s.beginPreparedDispatch)
	tools.SetNestedPermission(s.nestedPermission)
}

// nestedPermission lets a helper at any depth below an execution chat ask that
// chat's owner. The tool loop calls it only for what a grant cannot cover:
// required confirmations and safety escalations. Nil keeps the outright denial.
func (s *Server) nestedPermission(ctx context.Context, helper, workDir string) runner.PermissionRequester {
	if s.coexistence == nil || s.permBroker == nil {
		return nil
	}
	if _, err := s.resolvePreparedTaskOwner(ctx, helper); err != nil {
		return nil
	}
	chat, source := s.inputOwner(ctx, helper)
	if chat == "" || chat == helper || !s.isExecutionChat(ctx, chat) {
		return nil
	}
	l := s.coexistence
	l.mu.Lock()
	capability := l.owners[chat]
	l.mu.Unlock()
	if capability == nil {
		return nil
	}
	// Captured once: a later owner of the same chat cannot answer for this one.
	owner := ownerOf(capability)
	return func(ctx context.Context, _, name string, args json.RawMessage, tier llm.Permission, destructive bool) (bool, error) {
		done, open := s.holdForAnswer(owner)
		if !open {
			return false, &agent.FollowUpDenial{Message: "This action needs the user's confirmation, but its chat is closed. It was not executed."}
		}
		defer done()
		// Helpers' own call IDs repeat across conversations. This one cannot.
		id := "permission-helper-" + conversation.NewID()
		prompt := &proto.PermissionRequired{InputRequestId: id, ToolUseId: id, ToolName: name, ArgsJson: string(args),
			Tier: string(tier), Destructive: destructive, Disclosure: approvaldisclosure.ForTool(name, args, workDir)}
		defer s.inputRequests.close(chat, id, "permission")
		d, err := s.waitOwnedPrompt(ctx, owner, id, id, func(bool, []byte) error {
			s.inputRequests.openRequest(chat, &proto.InputRequest{Id: id, Source: source, Question: "Allow " + name + "?",
				Kind: "permission", DecisionConversationId: chat, OriginConversationId: helper, Permission: prompt})
			return nil
		})
		if err != nil {
			return false, err
		}
		if !d.Allow && d.Message != "" {
			return false, &agent.FollowUpDenial{Message: d.Message, Handled: d.Handled}
		}
		return d.Allow, nil
	}
}

// holdForAnswer keeps a chat open to clients while a helper waits in it. It
// shares the release lock, so a request can never open behind a closed chat.
func (s *Server) holdForAnswer(owner broker.Owner) (done func(), open bool) {
	l := s.coexistence
	l.mu.Lock()
	defer l.mu.Unlock()
	if !l.currentAndAdmissibleLocked(owner) {
		return nil, false
	}
	s.newChats.wait(owner, 1)
	return func() { s.newChats.wait(owner, -1) }, true
}
