package server

import (
	"context"
	"encoding/json"
	"errors"
	"io"
	"path/filepath"
	"strings"
	"testing"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
	"cercano/source/server/pkg/config"
	pb "cercano/source/server/pkg/proto"

	"google.golang.org/grpc/metadata"
)

// Capture requests as JSON at provider entry, independently of later changes to
// the loop's history slice. The synthetic provider does no I/O.
type phase4ToolInputProvider struct {
	scriptedProvider
	requests chan []byte
}

func (p *phase4ToolInputProvider) StreamChat(ctx context.Context, req llm.ChatRequest) (llm.StreamReader, error) {
	body, err := json.Marshal(req.Messages)
	if err != nil {
		return nil, err
	}
	select {
	case p.requests <- body:
	default:
		return nil, errors.New("unexpected extra fixture provider request")
	}
	return p.scriptedProvider.StreamChat(ctx, req)
}

func TestPhase4ForegroundProviderMalformedToolInput(t *testing.T) {
	h := newPhase1CloseHarness(t)
	store := h.a.coexistence.store
	dir := t.TempDir()
	s := NewServerWithLogs(agent.NewAgent(nil, nil, agent.WithPersistentStore(store)), nil, nil, nil, nil, filepath.Join(dir, "routing"), filepath.Join(dir, "failures"))
	s.coexistence = h.a.coexistence
	s.installLifecycleDiagnostics()
	t.Cleanup(func() { _ = s.Shutdown() })
	if err := s.SetConfigPersistence("", config.Config{CloudModel: "fixture"}); err != nil {
		t.Fatal(err)
	}
	s.SetPermissions(agent.NewStaticPermissionStore(agent.ModeBypass), nil)
	reg := agenttools.NewRegistry()
	reg.MustRegister(stubDispatchTool{name: "r_read", perm: agenttools.PermR})
	s.SetToolRegistry(reg)

	// Exact invalid bytes injected downstream in TestForegroundTerminalDrain.
	const raw = `{"private-input-marker":`
	const id = "malformed-call"
	const final = "Recovered with a text response."
	const rejection = "tool input was not valid JSON"
	p := &phase4ToolInputProvider{
		scriptedProvider: scriptedProvider{
			caps: inference.Capabilities{SupportsTools: true},
			scripts: [][]llm.Block{
				{{Type: llm.BlockToolUse, ToolUseID: id, ToolName: "r_read", ToolInput: json.RawMessage(raw)}},
				{{Type: llm.BlockText, Text: final}},
				{{Type: llm.BlockText, Text: "Follow-up answer."}},
			},
		},
		requests: make(chan []byte, 4),
	}
	s.SetCloudLLMProvider(p)
	client, _ := serveCutoverFixture(t, s)
	md, _ := metadata.FromIncomingContext(foregroundBinding(h.ctx, h.old))
	ctx := metadata.NewOutgoingContext(h.ctx, md)
	type observations struct{ start, stop, final, text string }
	run := func(input string) observations {
		t.Helper()
		stream, err := client.StreamProcessRequest(ctx, &pb.ProcessRequestRequest{ConversationId: h.old.Conversation, Input: input})
		if err != nil {
			t.Fatal(err)
		}
		var seen observations
		for {
			event, err := stream.Recv()
			if err == io.EOF {
				return seen
			}
			if err != nil {
				t.Fatalf("terminal stream error: %v", err)
			}
			if event.GetToolExecStart() != nil || event.GetToolExecComplete() != nil {
				t.Fatalf("unexpected execution event: %v", event)
			}
			if start := event.GetToolUseStart(); start != nil && start.GetToolUseId() == id {
				seen.start = start.GetToolName()
			}
			if stop := event.GetToolUseStop(); stop != nil && stop.GetToolUseId() == id {
				seen.stop = stop.GetArgsSummary()
			}
			if token := event.GetTokenDelta(); token != nil {
				seen.text += token.GetContent()
			}
			if response := event.GetFinalResponse(); response != nil {
				seen.final = response.GetOutput()
			}
		}
	}
	assertEnvelope := func(args string) {
		t.Helper()
		if got, ok := llm.MalformedToolInput(json.RawMessage(args)); !ok || got != raw || !json.Valid([]byte(args)) {
			t.Fatalf("want valid envelope containing exact malformed input, got %q", args)
		}
	}
	seen := run("First prompt")
	if seen.start != "r_read" || seen.final != final || seen.text != final {
		t.Fatalf("unexpected stream: %+v", seen)
	}
	assertEnvelope(seen.stop)

	turns, err := store.GetTurns(ctx, h.old.Conversation)
	if err != nil || len(turns) != 4 {
		t.Fatalf("expected prompt/use/result/final: %v, %v", turns, err)
	}
	wantRoles := []string{"user", "assistant", "user", "assistant"}
	for i, turn := range turns {
		if turn.Role != wantRoles[i] {
			t.Fatalf("turn %d has role %q, want %q", i, turn.Role, wantRoles[i])
		}
	}
	// Clients keep a standing attachment; detail reads require it.
	attachment, err := s.coexistence.admission.AttachTerminal(h.old, "terminal")
	if err != nil {
		t.Fatal(err)
	}
	call, err := client.GetToolCall(ctx, &pb.GetToolCallRequest{ConversationId: h.old.Conversation, ToolUseId: id})
	if err != nil || !call.GetFound() || !call.GetIsError() || !strings.Contains(call.GetResult(), rejection) || !strings.Contains(call.GetResult(), raw) {
		t.Fatalf("persisted call detail: %v, %v", call, err)
	}
	attachment.Detach()
	assertEnvelope(call.GetArgsJson())

	assertReplay := func() {
		t.Helper()
		select {
		case body := <-p.requests:
			var messages []llm.Message
			if err := json.Unmarshal(body, &messages); err != nil {
				t.Fatal(err)
			}
			var foundUse, foundError bool
			for _, msg := range messages {
				for _, block := range msg.Blocks {
					if block.Type == llm.BlockToolUse && block.ToolUseID == id {
						assertEnvelope(string(block.ToolInput))
						foundUse = true
					}
					if block.Type == llm.BlockToolResult && block.ToolUseRef == id && block.IsError && strings.Contains(block.Content, rejection) {
						foundError = true
					}
				}
			}
			if !foundUse || !foundError {
				t.Fatalf("missing tool use/error in replay: %s", body)
			}
		default:
			t.Fatal("missing provider request")
		}
	}
	<-p.requests   // initial request, before the malformed response
	assertReplay() // next tool-loop iteration
	if got := run("Follow-up prompt"); got.final != "Follow-up answer." || got.start != "" || got.stop != "" {
		t.Fatalf("unexpected follow-up stream: %+v", got)
	}
	assertReplay() // persisted history loaded by a new foreground request
	if len(p.requests) != 0 {
		t.Fatal("unexpected extra provider requests")
	}
}
