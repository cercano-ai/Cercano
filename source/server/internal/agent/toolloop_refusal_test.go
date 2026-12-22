package agent

import (
	"context"
	"errors"
	"strings"
	"testing"

	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
)

// A provider-side safety refusal (Anthropic: HTTP 200, stop_reason "refusal",
// no content, input still billed) must surface as a typed error — never as a
// silent empty assistant turn. The trigger rides the conversation history, so
// the loop must not retry: the same request would be declined again.

// refusalProvider streams a terminal refusal: optional partial text, then a
// message stop with stop reason "refusal" and zero output tokens.
type refusalProvider struct {
	reqs        []llm.ChatRequest
	partialText string
}

func (p *refusalProvider) Name() string { return "anthropic" }
func (p *refusalProvider) Capabilities() inference.Capabilities {
	return inference.Capabilities{SupportsTools: true}
}
func (p *refusalProvider) Chat(ctx context.Context, req llm.ChatRequest) (llm.ChatResponse, error) {
	return llm.ChatResponse{}, nil
}
func (p *refusalProvider) StreamChat(ctx context.Context, req llm.ChatRequest) (llm.StreamReader, error) {
	p.reqs = append(p.reqs, req)
	events := []llm.StreamEvent{{Type: llm.EventMessageStart, InputTokens: 97000}}
	if p.partialText != "" {
		events = append(events, llm.StreamEvent{Type: llm.EventTextDelta, TextDelta: p.partialText})
	}
	events = append(events, llm.StreamEvent{Type: llm.EventMessageStop, StopReason: llm.StopReasonRefusal, OutputTokens: 0})
	return &scriptedStream{events: events}, nil
}

func TestToolLoop_RefusalStopSurfacesTypedError(t *testing.T) {
	prov := &refusalProvider{}
	write := &countingTool{name: "Write", perm: agenttools.PermW}
	reg := countRegistry(write)

	_, err := RunToolLoop(t.Context(), ToolLoopInput{
		Provider: prov, Registry: reg, Permissions: bypassPerms(t),
		UserInput: "where are we at?", ContextWindow: 200000,
	})
	if err == nil {
		t.Fatal("a refused request must surface an error, not a silent empty turn")
	}
	var le *llm.Error
	if !errors.As(err, &le) || le.Class != llm.ErrRefusal {
		t.Fatalf("want typed llm.ErrRefusal, got %v", err)
	}
	if !strings.Contains(err.Error(), "declined") {
		t.Errorf("error must say the request was declined, got %q", err.Error())
	}
	if len(prov.reqs) != 1 {
		t.Errorf("a refusal is deterministic on the same history: no retry, got %d calls", len(prov.reqs))
	}
	if write.calls != 0 {
		t.Errorf("no tool may execute on a refused turn, Write ran %d times", write.calls)
	}
}

func TestToolLoop_RefusalWithPartialTextKeepsText(t *testing.T) {
	prov := &refusalProvider{partialText: "I began answering, then"}
	reg := countRegistry(&countingTool{name: "Write", perm: agenttools.PermW})

	result, err := RunToolLoop(t.Context(), ToolLoopInput{
		Provider: prov, Registry: reg, Permissions: bypassPerms(t),
		UserInput: "continue", ContextWindow: 200000,
	})
	var le *llm.Error
	if !errors.As(err, &le) || le.Class != llm.ErrRefusal {
		t.Fatalf("a mid-stream refusal must still surface typed, got %v", err)
	}
	if result.FinalText != "I began answering, then" {
		t.Errorf("partial text before the refusal must be retained, got %q", result.FinalText)
	}
}
