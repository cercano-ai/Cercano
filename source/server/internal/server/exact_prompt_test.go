package server

import (
	"context"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/hostsvc/permissions"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

func TestDecideToolPromptValidationAndCancellation(t *testing.T) {
	s := &Server{permBroker: permissions.New(nil, agent.NewPendingDecisions(), nil)}
	rpc := permissionRPC(t, s)
	ctx, cancel := context.WithTimeout(t.Context(), 5*time.Second)
	defer cancel()
	allow := true
	for _, req := range []*proto.DecideToolPromptRequest{
		{ConversationId: "c", ToolUseId: "tool", InputRequestId: "live"},
		{ToolUseId: "tool", InputRequestId: "live", Allow: &allow},
		{ConversationId: "c", ToolUseId: " ", InputRequestId: "live", Allow: &allow},
		{ConversationId: "c", ToolUseId: "tool", Allow: &allow},
	} {
		if _, err := rpc.DecideToolPrompt(ctx, req); status.Code(err) != codes.InvalidArgument {
			t.Fatalf("%v: %v", req, err)
		}
	}
	decide := func(id string, proof []byte, want bool) {
		t.Helper()
		r, err := rpc.DecideToolPrompt(ctx, &proto.DecideToolPromptRequest{ConversationId: "c", ToolUseId: "tool", InputRequestId: id, DecisionProof: proof, Allow: &allow})
		if err != nil || r.GetOk() != want {
			t.Fatalf("%s: %v %v", id, r, err)
		}
	}
	waiter, stop := context.WithCancel(ctx)
	defer stop()
	_, err := s.waitPermissionPrompt(waiter, "c", "tool", "old", func(_ bool, proof []byte) error {
		stop()
		decide("old", proof, false) // Still registered: cleanup cannot run until notify returns.
		return nil
	})
	if err != context.Canceled {
		t.Fatal(err)
	}
	var used []byte
	d, err := s.waitPermissionPrompt(ctx, "c", "tool", "live", func(_ bool, proof []byte) error {
		if len(proof) != 32 {
			t.Fatal("expected 32-byte proof")
		}
		used = proof
		decide("old", proof, false)
		allow = false
		decide("live", nil, false)
		wrong := append([]byte(nil), proof...)
		wrong[0] ^= 1
		decide("live", wrong, false)
		decide("live", proof, true)
		decide("live", proof, false)
		return nil
	})
	if err != nil || d != (agent.Decision{}) {
		t.Fatal(d, err)
	}
	// Reusing every public ID must not make a consumed proof valid again.
	allow = true
	d, err = s.waitPermissionPrompt(ctx, "c", "tool", "live", func(_ bool, proof []byte) error {
		decide("live", used, false)
		decide("live", proof, true)
		return nil
	})
	if err != nil || d != (agent.Decision{Allow: true}) {
		t.Fatal(d, err)
	}
}

func TestDecideToolPromptNoLegacyFallback(t *testing.T) {
	s := &Server{permBroker: struct{ permissions.Broker }{permissions.New(nil, agent.NewPendingDecisions(), nil)}}
	ctx, cancel := context.WithTimeout(t.Context(), time.Second)
	defer cancel()
	d, err := s.waitPermissionPrompt(ctx, "c", "tool", "live", func(exact bool, proof []byte) error {
		allow := true
		r, e := s.DecideToolPrompt(ctx, &proto.DecideToolPromptRequest{ConversationId: "c", ToolUseId: "tool", InputRequestId: "live", Allow: &allow})
		if exact || len(proof) != 0 || e != nil || r.GetOk() {
			t.Fatal(exact, r, e)
		}
		_, e = s.DenyToolCall(ctx, &proto.DenyToolCallRequest{ConversationId: "c", ToolUseId: "tool", Message: "redirect"})
		return e
	})
	if err != nil || d.Message != "redirect" {
		t.Fatal(d, err)
	}
}
