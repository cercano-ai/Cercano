package server

import (
	"context"
	"log"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/hostsvc/permissions"
	"cercano/source/server/pkg/proto"
)

// On a chat-bound (coexistence) host every chat has an exact owner. A chat
// started from an offer is owned by the host from creation, like any acquired
// chat, but starts with no terminal. Clients find it through the ordinary
// LifecycleAcquire or LookupConversationOwner and attach their own terminal.

// claimNewChatPrompt consumes the exact prompt. A nil deliver means it is no
// longer pending. Only the approving chat's attached
// terminal may do so, and setup keeps that chat's ownership until settle runs;
// the claim itself never supersedes the turn that is waiting.
func (s *Server) claimNewChatPrompt(ctx, runCtx context.Context, req *proto.ExecuteInNewChatRequest) (setup context.Context, deliver func(agent.Decision), settle func(), err error) {
	claims, ok := s.permBroker.(permissions.PromptClaims)
	if !ok {
		return nil, nil, nil, nil
	}
	owner, terminal, err := ParseTerminalBinding(ctx, req.ConversationId)
	if err != nil {
		return nil, nil, nil, err
	}
	l, err := s.lifecycle()
	if err != nil {
		return nil, nil, nil, err
	}
	l.mu.Lock()
	defer l.mu.Unlock()
	if err := l.admission.ValidateTerminal(owner, terminal); err != nil {
		return nil, nil, nil, err
	}
	setup, ticket, err := s.beginRetainedWorkLocked(runCtx, owner, broker.CallbackWork, l)
	if err != nil {
		return nil, nil, nil, err
	}
	s.permissionMu.Lock()
	gate := s.permissionGates[permissionGateKey{req.ConversationId, req.ToolUseId}]
	if gate != nil && gate.owner == owner && gate.ctx.Err() == nil {
		deliver, _ = claims.ClaimPrompt(req.ConversationId, req.ToolUseId, req.InputRequestId, nil)
	}
	s.permissionMu.Unlock()
	if deliver == nil {
		_ = ticket.Complete()
		return nil, nil, nil, nil
	}
	return setup, deliver, func() { _ = ticket.Complete() }, nil
}

// createOwnedNewChat acquires the new chat and stores it in one step, so it is
// never visible without an owner. ctx carries the approving chat's ownership.
func (s *Server) createOwnedNewChat(ctx context.Context, source, child string, create func(context.Context) error) error {
	from, err := s.resolvePreparedTaskOwner(ctx, source)
	if err != nil {
		return err
	}
	l := s.coexistence
	l.mu.Lock()
	defer l.mu.Unlock()
	_, err = l.acquireInitialized(ctx, child, nil, func(ctx context.Context, to *conversation.Ownership) error {
		return create(conversation.WithOwnership(ctx, from, to))
	})
	return err
}

// beginNewChatWork scopes ctx to the new chat's own ownership and holds it as
// live work until finish.
func (s *Server) beginNewChatWork(ctx context.Context, child string) (context.Context, func(error), error) {
	l := s.coexistence
	l.mu.Lock()
	capability := l.owners[child]
	l.mu.Unlock()
	if capability == nil {
		return nil, nil, broker.ErrAdmissionStale
	}
	owner := ownerOf(capability)
	ctx = WithPreparedTaskOwnership(conversation.WithOwnership(ctx, capability), owner, capability)
	w, err := s.admitOwnedWork(ctx, owner)
	if err != nil {
		return nil, nil, err
	}
	cutover, err := l.admission.CutoverSignal(owner)
	if err != nil {
		_ = w.callback.Joined(nil)
		_ = w.scope.Finalize(err)
		return nil, nil, err
	}
	s.newChats.setRunning(owner, true)
	// admitOwnedWork detaches from ctx; shutdown must still stop the run.
	work, cancel := context.WithCancel(w.ctx)
	stop := context.AfterFunc(ctx, cancel)
	go func() {
		select {
		case <-cutover:
			cancel()
		case <-work.Done():
		}
	}()
	return work, func(runErr error) {
		stop()
		cancel()
		_ = w.callback.Joined(nil)
		_ = w.scope.Finalize(runErr)
		l.mu.Lock()
		defer l.mu.Unlock()
		s.newChats.setRunning(owner, false)
		// No client may ever have attached. Once idle, the chat must not keep a
		// replaced host alive.
		if l.owners[child] == capability {
			if l.terminalLifetimes == nil {
				l.terminalLifetimes = make(map[broker.Owner]bool)
			}
			l.terminalLifetimes[owner] = true
		}
	}, nil
}

// discardOwnedNewChat deletes and releases a chat that never ran. After an
// unresolved acquisition there is no ready owner: the host keeps the unresolved
// record, as for any other failed acquisition, and nothing is deleted.
func (s *Server) discardOwnedNewChat(ctx context.Context, child string) {
	l := s.coexistence
	l.mu.Lock()
	capability := l.owners[child]
	ready := capability != nil && l.ready[ownerOf(capability)]
	l.mu.Unlock()
	if !ready {
		return
	}
	if err := s.persistSvc.Store().Delete(conversation.WithOwnership(ctx, capability), child); err != nil {
		log.Printf("[new-chat] discard %s: %v", child, err)
		return
	}
	if err := s.ReleaseRetained(ctx, ownerOf(capability), nil); err != nil {
		log.Printf("[new-chat] release %s: %v", child, err)
	}
}
