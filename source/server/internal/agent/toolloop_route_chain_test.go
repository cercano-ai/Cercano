package agent

import (
	"context"
	"testing"

	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/inference/profilechain"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/modelmetadata"
)

// evidenceLengthStopProvider emits an empty, explicitly length-truncated reply
// on the first call and a completed answer on the second. It attaches NO route
// itself: the route the loop sees must come from the real production wrapper
// (profilechain.WithRoute reading ModelEvidence and attaching the route on
// EventMessageStart), not from a test double setting the fields directly.
type evidenceLengthStopProvider struct {
	reqs     []llm.ChatRequest
	evidence modelmetadata.Evidence
}

func (p *evidenceLengthStopProvider) Name() string { return "elsp" }
func (p *evidenceLengthStopProvider) Capabilities() inference.Capabilities {
	return inference.Capabilities{SupportsTools: true}
}
func (p *evidenceLengthStopProvider) ModelEvidence(string) modelmetadata.Evidence {
	return p.evidence
}
func (p *evidenceLengthStopProvider) Chat(ctx context.Context, req llm.ChatRequest) (llm.ChatResponse, error) {
	return llm.ChatResponse{}, nil
}
func (p *evidenceLengthStopProvider) StreamChat(ctx context.Context, req llm.ChatRequest) (llm.StreamReader, error) {
	p.reqs = append(p.reqs, req)
	if len(p.reqs) == 1 {
		return &scriptedStream{events: []llm.StreamEvent{
			{Type: llm.EventMessageStart, InputTokens: 100},
			{Type: llm.EventMessageStop, StopReason: llm.StopReasonLength, OutputTokens: 25000},
		}}, nil
	}
	return &scriptedStream{events: []llm.StreamEvent{
		{Type: llm.EventMessageStart, InputTokens: 120},
		{Type: llm.EventTextDelta, TextDelta: "The bug is an off-by-one in matchTable."},
		{Type: llm.EventMessageStop, StopReason: "end_turn", OutputTokens: 90},
	}}, nil
}

// End to end through the REAL wrapper chain: the provider's model evidence
// names a 32,000 supported output cap and a 100K window; profilechain.WithRoute
// resolves both onto the route, the loop budgets the first request at the
// window clamp (100000/4 = 25000, below the supported cap), and when that
// request is cut at the output limit with no text, the route the chain attached
// to the response justifies exactly one tools-disabled retry at the full
// 32,000 cap, which completes the answer.
func TestToolLoop_AnthropicOutputCapThroughRealChain(t *testing.T) {
	inner := &evidenceLengthStopProvider{evidence: modelmetadata.Evidence{
		ContextWindow:   100000,
		MaxOutputTokens: 32000,
	}}
	prov := profilechain.WithRoute(inner, "anthropic-profile", "cloud")
	write := &countingTool{name: "Write", perm: agenttools.PermW}
	reg := countRegistry(write)

	result, err := RunToolLoop(t.Context(), ToolLoopInput{
		Provider: prov, Registry: reg, Permissions: bypassPerms(t),
		UserInput: "find the bug", Model: "claude-fable-5-2",
	})
	if err != nil {
		t.Fatalf("the larger-cap retry should complete the empty truncated reply, got %v", err)
	}
	if result.FinalText != "The bug is an off-by-one in matchTable." {
		t.Errorf("final text = %q, want the retry's completed answer", result.FinalText)
	}
	if len(inner.reqs) != 2 {
		t.Fatalf("expected exactly 2 provider calls (truncated empty + one retry), got %d", len(inner.reqs))
	}
	if got := inner.reqs[0].MaxTokens; got != 25000 {
		t.Errorf("first request max_tokens = %d, want the 100000/4 window clamp 25000", got)
	}
	if got := inner.reqs[1].MaxTokens; got != 32000 {
		t.Errorf("retry max_tokens = %d, want the route's supported output cap 32000", got)
	}
	if len(inner.reqs[1].Tools) != 0 {
		t.Errorf("retry must be tools-disabled, got %d tools", len(inner.reqs[1].Tools))
	}
	if write.calls != 0 {
		t.Errorf("no tool may execute across the empty-reply retry, Write ran %d times", write.calls)
	}
}
