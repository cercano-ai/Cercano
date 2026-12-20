package server

import (
	"context"
	"encoding/json"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/llm"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
)

type immediatePermissionStream struct {
	grpc.ServerStream
	ctx   context.Context
	reply func(*proto.PermissionRequired)
}

func (s *immediatePermissionStream) Context() context.Context { return s.ctx }
func (s *immediatePermissionStream) Send(response *proto.StreamProcessResponse) error {
	if prompt := response.GetPermissionRequired(); prompt != nil {
		s.reply(prompt)
	}
	return nil
}

func TestPermissionReplyDuringPromptDelivery(t *testing.T) {
	srv, _ := newServerWithStore(t)
	gated := &gatedExecTool{}
	registry := agenttools.NewRegistry()
	registry.MustRegister(gated)
	srv.SetToolRegistry(registry)
	srv.SetPermissions(agent.NewStaticPermissionStore(agent.ModePermissive), agent.NewPendingDecisions())
	srv.SetCloudLLMProvider(&scriptedProvider{caps: inferenceCapabilities(), scripts: [][]llm.Block{
		{{Type: llm.BlockToolUse, ToolUseID: "immediate", ToolName: "gated_work", ToolInput: json.RawMessage(`{}`)}},
		{{Type: llm.BlockText, Text: "done"}},
	}})
	ctx, cancel := context.WithTimeout(t.Context(), 3*time.Second)
	defer cancel()
	replies := make(chan bool, 1)
	stream := &immediatePermissionStream{ctx: ctx, reply: func(prompt *proto.PermissionRequired) {
		checkLiveNotice(t, srv, "immediate-owner", "permission", true)
		if !prompt.SupportsExactDecision || prompt.InputRequestId == "" || len(prompt.DecisionProof) != 32 {
			t.Error("owner missing exact prompt capability")
		}
		if prompts := srv.pendingPrompts.snapshot("immediate-owner"); len(prompts) != 1 || prompts[0].SupportsExactDecision || len(prompts[0].DecisionProof) != 0 {
			t.Error("observer should receive prompt without owner capability")
		}
		notices, detach := srv.inputRequests.subscribe("immediate-owner")
		defer detach()
		for _, notice := range (<-notices).Opened {
			if len(notice.GetPermission().GetDecisionProof()) != 0 {
				t.Error("proof leaked to input observer")
			}
		}
		allow := true
		r, err := srv.DecideToolPrompt(ctx, &proto.DecideToolPromptRequest{ConversationId: "immediate-owner", ToolUseId: prompt.ToolUseId, InputRequestId: prompt.InputRequestId, DecisionProof: prompt.DecisionProof, Allow: &allow})
		accepted := err == nil && r.GetOk()
		replies <- accepted
		if !accepted {
			cancel()
		}
	}}
	err := srv.streamProcessRequestWithToolLoop(&proto.ProcessRequestRequest{ConversationId: "immediate-owner", Input: "work"}, stream)
	select {
	case accepted := <-replies:
		if !accepted {
			t.Fatal("prompt became visible before its approval waiter was registered")
		}
	default:
		t.Fatal("permission prompt not delivered")
	}
	if err != nil {
		t.Fatal(err)
	}
	checkLiveNotice(t, srv, "immediate-owner", "permission", false)
	if gated.execCount() != 1 {
		t.Fatalf("executions=%d", gated.execCount())
	}
}
