package server

import (
	"context"
	"crypto/rand"
	"strings"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/hostsvc/permissions"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

const decisionProofSize = 32

type permissionGateKey struct{ conversation, tool string }
type permissionGate struct {
	owner broker.Owner
	ctx   context.Context
}

// waitPermission binds only a registered per-turn barrier, never authority
// inferred from RPC metadata. The notify runs after the broker registers it.
func (s *Server) waitPermission(ctx context.Context, conv, tool string, notify func() error) (agent.Decision, error) {
	return s.waitPermissionPrompt(ctx, conv, tool, "", func(bool, []byte) error { return notify() })
}

func validPromptID(id string) bool {
	return strings.TrimSpace(id) != "" && !strings.ContainsRune(id, 0)
}

func (s *Server) waitPermissionPrompt(ctx context.Context, conv, tool, requestID string, notify func(bool, []byte) error) (agent.Decision, error) {
	if s.coexistence == nil {
		return s.waitPrompt(ctx, conv, tool, requestID, notify)
	}
	cap, err := s.resolvePreparedTaskOwner(ctx, conv)
	if err != nil {
		return agent.Decision{}, err
	}
	return s.waitOwnedPrompt(ctx, ownerOf(cap), tool, requestID, notify)
}

func (s *Server) waitPrompt(ctx context.Context, conv, tool, requestID string, notify func(bool, []byte) error) (agent.Decision, error) {
	if exact, ok := s.permBroker.(permissions.ExactPrompts); ok && validPromptID(conv) && validPromptID(tool) && validPromptID(requestID) {
		var proof []byte
		if s.coexistence == nil {
			proof = make([]byte, decisionProofSize)
			if _, err := rand.Read(proof); err != nil {
				return agent.Decision{}, err
			}
		}
		return exact.WaitPrompt(ctx, conv, tool, requestID, proof, func() error { return notify(true, proof) })
	}
	return s.permBroker.WaitWithNotify(ctx, conv, tool, func() error { return notify(false, nil) })
}

// waitOwnedPrompt waits for the attached terminal of exactly this owner.
func (s *Server) waitOwnedPrompt(ctx context.Context, owner broker.Owner, tool, requestID string, notify func(bool, []byte) error) (agent.Decision, error) {
	conv := owner.Conversation
	gate := &permissionGate{owner: owner, ctx: ctx}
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
	return s.waitPrompt(ctx, conv, tool, requestID, notify)
}

func (s *Server) resolvePermission(ctx context.Context, conv, tool string, decision agent.Decision) (bool, error) {
	return s.resolvePermissionPrompt(ctx, conv, tool, "", nil, decision)
}

func (s *Server) DecideToolPrompt(ctx context.Context, req *proto.DecideToolPromptRequest) (*proto.DecideToolPromptResponse, error) {
	if req == nil || req.Allow == nil || !validPromptID(req.ConversationId) || !validPromptID(req.ToolUseId) || !validPromptID(req.InputRequestId) {
		return nil, status.Error(codes.InvalidArgument, "conversation_id, tool_use_id, input_request_id and explicit allow are required")
	}
	ok, err := s.resolvePermissionPrompt(ctx, req.ConversationId, req.ToolUseId, req.InputRequestId, req.DecisionProof, agent.Decision{Allow: req.GetAllow()})
	if err != nil {
		return nil, err
	}
	return &proto.DecideToolPromptResponse{Ok: ok}, nil
}

func (s *Server) resolvePermissionPrompt(ctx context.Context, conv, tool, requestID string, proof []byte, decision agent.Decision) (bool, error) {
	resolve := func() bool {
		if requestID != "" {
			if s.coexistence != nil {
				proof = nil // Only the retained terminal binding authorizes pinned decisions.
			} else if len(proof) != decisionProofSize {
				return false
			}
			exact, ok := s.permBroker.(permissions.ExactPrompts)
			return ok && ctx.Err() == nil && exact.ResolvePrompt(conv, tool, requestID, proof, decision.Allow)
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
