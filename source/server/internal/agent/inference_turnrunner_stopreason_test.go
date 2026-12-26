package agent

import (
	"testing"

	"cercano/source/server/internal/llm"
)

// The TurnRunner Response must carry the provider's actual stop reason so
// callers (loop compaction summarization) can reject responses that were cut
// off by the output-token cap instead of ending naturally.
func TestLLMModelProviderProcessPropagatesStopReason(t *testing.T) {
	fake := &fakeLLM{name: "openai", stopReason: llm.StopReasonLength}
	r := InferenceTurnRunner(fake, "gpt-5")
	resp, err := r.Process(t.Context(), &Request{Input: "hello"})
	if err != nil {
		t.Fatal(err)
	}
	if resp.StopReason != llm.StopReasonLength {
		t.Fatalf("StopReason=%q, want the provider's actual stop reason %q", resp.StopReason, llm.StopReasonLength)
	}
	// A naturally stopped response keeps its own reason; the propagation must
	// not normalize away the distinction between "length" and "stop".
	fake2 := &fakeLLM{name: "anthropic", stopReason: "end_turn"}
	resp2, err := InferenceTurnRunner(fake2, "claude").Process(t.Context(), &Request{Input: "hello"})
	if err != nil {
		t.Fatal(err)
	}
	if resp2.StopReason != "end_turn" {
		t.Fatalf("StopReason=%q, want end_turn", resp2.StopReason)
	}
}
