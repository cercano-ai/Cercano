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
	decide := func(id string, want bool) {
		t.Helper()
		r, err := rpc.DecideToolPrompt(ctx, &proto.DecideToolPromptRequest{ConversationId: "c", ToolUseId: "tool", InputRequestId: id, Allow: &allow})
		if err != nil || r.GetOk() != want {
			t.Fatalf("%s: %v %v", id, r, err)
		}
	}
	waiter, stop := context.WithCancel(ctx)
	defer stop()
	_, err := s.waitPermissionPrompt(waiter, "c", "tool", "old", func(bool) error {
		stop()
		decide("old", false) // Still registered: cleanup cannot run until notify returns.
		return nil
	})
	if err != context.Canceled {
		t.Fatal(err)
	}
	d, err := s.waitPermissionPrompt(ctx, "c", "tool", "live", func(bool) error {
		decide("old", false)
		allow = false
		decide("live", true)
		decide("live", false)
		return nil
	})
	if err != nil || d != (agent.Decision{}) {
		t.Fatal(d, err)
	}
}

func TestDecideToolPromptNoLegacyFallback(t *testing.T) {
	s := &Server{permBroker: struct{ permissions.Broker }{permissions.New(nil, agent.NewPendingDecisions(), nil)}}
	ctx, cancel := context.WithTimeout(t.Context(), time.Second)
	defer cancel()
	d, err := s.waitPermissionPrompt(ctx, "c", "tool", "live", func(exact bool) error {
		allow := true
		r, e := s.DecideToolPrompt(ctx, &proto.DecideToolPromptRequest{ConversationId: "c", ToolUseId: "tool", InputRequestId: "live", Allow: &allow})
		if exact || e != nil || r.GetOk() {
			t.Fatal(exact, r, e)
		}
		_, e = s.DenyToolCall(ctx, &proto.DenyToolCallRequest{ConversationId: "c", ToolUseId: "tool", Message: "redirect"})
		return e
	})
	if err != nil || d.Message != "redirect" {
		t.Fatal(d, err)
	}
}
