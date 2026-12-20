package server

import (
	"context"
	"strings"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/hostsvc/permissions"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

type permissionGateKey struct{ conversation, tool string }
type permissionGate struct {
	owner broker.Owner
	ctx   context.Context
}

// waitPermission binds only a registered per-turn barrier, never authority
// inferred from RPC metadata. The notify runs after the broker registers it.
func (s *Server) waitPermission(ctx context.Context, conv, tool string, notify func() error) (agent.Decision, error) {
	return s.waitPermissionPrompt(ctx, conv, tool, "", func(bool) error { return notify() })
}

func validPromptID(id string) bool {
	return strings.TrimSpace(id) != "" && !strings.ContainsRune(id, 0)
}

func (s *Server) waitPermissionPrompt(ctx context.Context, conv, tool, requestID string, notify func(bool) error) (agent.Decision, error) {
	wait := func() (agent.Decision, error) {
		if exact, ok := s.permBroker.(permissions.ExactPrompts); ok && validPromptID(conv) && validPromptID(tool) && validPromptID(requestID) {
			return exact.WaitPrompt(ctx, conv, tool, requestID, func() error { return notify(true) })
		}
		return s.permBroker.WaitWithNotify(ctx, conv, tool, func() error { return notify(false) })
	}
	if s.coexistence == nil {
		return wait()
	}
	cap, err := s.resolvePreparedTaskOwner(ctx, conv)
	if err != nil {
		return agent.Decision{}, err
	}
	gate := &permissionGate{owner: ownerOf(cap), ctx: ctx}
	key := permissionGateKey{conv, tool}
	// Reserve the key before broker registration, so overlapping turns cannot
	// replace another epoch's pending decision under an existing gate.
	s.permissionMu.Lock()
	if s.permissionGates == nil {
		s.permissionGates = make(map[permissionGateKey]*permissionGate)
	}
	if s.permissionGates[key] != nil {
		s.permissionMu.Unlock()
		return agent.Decision{}, status.Error(codes.FailedPrecondition, "permission gate already pending")
	}
	s.permissionGates[key] = gate
	s.permissionMu.Unlock()
	defer func() {
		s.permissionMu.Lock()
		defer s.permissionMu.Unlock()
		if s.permissionGates[key] == gate {
			delete(s.permissionGates, key)
		}
	}()
	return wait()
}

func (s *Server) resolvePermission(ctx context.Context, conv, tool string, decision agent.Decision) (bool, error) {
	return s.resolvePermissionPrompt(ctx, conv, tool, "", decision)
}

func (s *Server) DecideToolPrompt(ctx context.Context, req *proto.DecideToolPromptRequest) (*proto.DecideToolPromptResponse, error) {
	if req == nil || req.Allow == nil || !validPromptID(req.ConversationId) || !validPromptID(req.ToolUseId) || !validPromptID(req.InputRequestId) {
		return nil, status.Error(codes.InvalidArgument, "conversation_id, tool_use_id, input_request_id and explicit allow are required")
	}
	ok, err := s.resolvePermissionPrompt(ctx, req.ConversationId, req.ToolUseId, req.InputRequestId, agent.Decision{Allow: req.GetAllow()})
	if err != nil {
		return nil, err
	}
	return &proto.DecideToolPromptResponse{Ok: ok}, nil
}

func (s *Server) resolvePermissionPrompt(ctx context.Context, conv, tool, requestID string, decision agent.Decision) (bool, error) {
	resolve := func() bool {
		if requestID != "" {
			exact, ok := s.permBroker.(permissions.ExactPrompts)
			return ok && ctx.Err() == nil && exact.ResolvePrompt(conv, tool, requestID, decision.Allow)
		}
		return s.permBroker != nil && s.permBroker.Resolve(conv, tool, decision)
	}
	if s.coexistence == nil {
		return resolve(), nil
	}
	// Prepared configuration remains frozen: no persisted or shared grants.
	if decision.Persist {
		return false, status.Error(codes.FailedPrecondition, "prepared permissions permit one-shot decisions only")
	}
	owner, id, err := ParseTerminalBinding(ctx, conv)
	if err != nil {
		return false, err
	}
	l, err := s.lifecycle()
	if err != nil {
		return false, err
	}
	l.mu.Lock()
	defer l.mu.Unlock()
	if err = l.admission.ValidateTerminal(owner, id); err != nil {
		return false, err
	}
	// This is retained work, NOT beginForeground: approval must not supersede
	// the very turn that is blocked waiting for the user's answer.
	_, ticket, err := s.beginRetainedWorkLocked(ctx, owner, broker.CallbackWork, l)
	if err != nil {
		return false, err
	}
	defer ticket.Complete()
	s.permissionMu.Lock()
	defer s.permissionMu.Unlock()
	gate := s.permissionGates[permissionGateKey{conv, tool}]
	if gate == nil || gate.owner != owner || gate.ctx.Err() != nil {
		return false, status.Error(codes.FailedPrecondition, "no live permission gate for retained owner")
	}
	if !resolve() {
		return false, status.Error(codes.FailedPrecondition, "permission decision is no longer pending")
	}
	return true, nil
}
