package agent

import (
	"context"
	"errors"
	"strings"
	"testing"

	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
	"cercano/source/server/pkg/config"
)

// An explicitly length-truncated reply with NO visible text (the whole output
// budget was consumed before any prose was produced) earns exactly ONE retry
// with a strictly larger output cap, then the answer completes. No serving
// route or capability metadata exposes a model's supported output limit, so
// the retry cap is the configured default per-turn budget (never the context
// window), bounded by an explicit MaxTokensPerTurn override and by the context
// that remains after the truncated request.
func TestToolLoop_LengthStopEmptyReply_SingleLargerCapRetryRecovers(t *testing.T) {
	prov := &emptyThenAnswerProvider{}
	write := &countingTool{name: "Write", perm: agenttools.PermW}
	reg := countRegistry(write)

	result, err := RunToolLoop(t.Context(), ToolLoopInput{
		Provider: prov, Registry: reg, Permissions: bypassPerms(t),
		UserInput: "find the bug",
		// 16K window clamps the per-turn cap to 4096, leaving the 8192
		// fallback candidate strictly larger — the retry is justified.
		ContextWindow: 16384,
	})
	if err != nil {
		t.Fatalf("one larger-cap retry should complete the empty truncated reply, got %v", err)
	}
	if result.FinalText != "The bug is an off-by-one in matchTable." {
		t.Errorf("final text = %q, want the retry's completed answer", result.FinalText)
	}
	if len(prov.reqs) != 2 {
		t.Fatalf("expected exactly 2 provider calls (truncated empty + one retry), got %d", len(prov.reqs))
	}
	if prov.reqs[0].MaxTokens != 4096 {
		t.Errorf("first request max_tokens = %d, want the 16384/4 clamp 4096", prov.reqs[0].MaxTokens)
	}
	if got := prov.reqs[1].MaxTokens; got != config.DefaultToolLoopMaxTokensPerTurn {
		t.Errorf("retry max_tokens = %d, want the unknown-output-limit fallback %d", got, config.DefaultToolLoopMaxTokensPerTurn)
	}
	if len(prov.reqs[1].Tools) != 0 {
		t.Errorf("retry must be tools-disabled, got %d tools", len(prov.reqs[1].Tools))
	}
	if write.calls != 0 {
		t.Errorf("no tool may execute across the empty-reply retry, Write ran %d times", write.calls)
	}
	if result.CumulativeInputTokens != 220 || result.CumulativeOutputTokens != 4096+90 {
		t.Errorf("usage must aggregate the truncated attempt and the retry: in=%d out=%d, want 220/%d",
			result.CumulativeInputTokens, result.CumulativeOutputTokens, 4096+90)
	}
}

// At most one recovery total: a retry that is itself cut at the output limit
// stays explicitly incomplete — no third call, no continuation, no second
// retry.
func TestToolLoop_LengthStopEmptyReply_SecondCutoffStaysIncomplete(t *testing.T) {
	prov := &alwaysEmptyLengthProvider{}
	write := &countingTool{name: "Write", perm: agenttools.PermW}
	reg := countRegistry(write)

	result, err := RunToolLoop(t.Context(), ToolLoopInput{
		Provider: prov, Registry: reg, Permissions: bypassPerms(t),
		UserInput:     "find the bug",
		ContextWindow: 16384,
	})
	if err == nil {
		t.Fatal("a second cutoff on the empty-reply retry must stay explicitly incomplete")
	}
	var le *llm.Error
	if !errors.As(err, &le) || le.Class != llm.ErrOutputTruncated {
		t.Fatalf("second cutoff must retain the typed ErrOutputTruncated error, got %v", err)
	}
	if len(prov.reqs) != 2 {
		t.Fatalf("at most one retry (2 calls total), got %d", len(prov.reqs))
	}
	if write.calls != 0 {
		t.Errorf("no tool may execute, Write ran %d times", write.calls)
	}
	// No model text was ever produced; the loop's existing handoff defer
	// fills FinalText with a "task NOT completed" note on errored returns,
	// which must not be mistaken for model prose.
	if result.FinalText != "" && !strings.Contains(result.FinalText, "NOT completed") {
		t.Errorf("no model text was produced; final text = %q", result.FinalText)
	}
	if len(result.CalledTools) != 0 || result.ToolCallCount != 0 {
		t.Errorf("no tool calls were emitted, got %v/%d", result.CalledTools, result.ToolCallCount)
	}
}

// No retry without a strictly larger supported cap: the default per-turn
// budget already equals the fallback candidate, so an empty length-truncated
// reply under default settings returns explicitly incomplete after ONE call.
func TestToolLoop_LengthStopEmptyReply_NoLargerCapSkipsRetry(t *testing.T) {
	cases := []struct {
		name string
		in   ToolLoopInput
	}{
		{
			name: "default window and default cap",
			in:   ToolLoopInput{},
		},
		{
			name: "explicit cap equals the clamped cap",
			in:   ToolLoopInput{MaxTokensPerTurn: 4096, ContextWindow: 16384},
		},
		{
			name: "explicit cap below the fallback candidate",
			in:   ToolLoopInput{MaxTokensPerTurn: 4096},
		},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			prov := &alwaysEmptyLengthProvider{}
			tc.in.Provider = prov
			tc.in.Registry = countRegistry(&countingTool{name: "Write", perm: agenttools.PermW})
			tc.in.Permissions = bypassPerms(t)
			tc.in.UserInput = "find the bug"

			_, err := RunToolLoop(t.Context(), tc.in)
			if err == nil {
				t.Fatal("an empty length-truncated reply with no larger cap must be explicitly incomplete")
			}
			var le *llm.Error
			if !errors.As(err, &le) || le.Class != llm.ErrOutputTruncated {
				t.Fatalf("want typed ErrOutputTruncated, got %v", err)
			}
			if len(prov.reqs) != 1 {
				t.Errorf("no retry is justified without a larger cap, got %d calls", len(prov.reqs))
			}
		})
	}
}

// An explicit MaxTokensPerTurn override bounds the retry cap even when the
// clamped per-request cap was smaller.
func TestToolLoop_LengthStopEmptyReply_RespectsExplicitCap(t *testing.T) {
	prov := &emptyThenAnswerProvider{}
	reg := countRegistry(&countingTool{name: "Write", perm: agenttools.PermW})

	_, err := RunToolLoop(t.Context(), ToolLoopInput{
		Provider: prov, Registry: reg, Permissions: bypassPerms(t),
		UserInput: "find the bug",
		// 16384/4 clamps the failed request to 4096, but the explicit cap
		// caps the retry at 6144 — not the 8192 fallback.
		MaxTokensPerTurn: 6144,
		ContextWindow:    16384,
	})
	if err != nil {
		t.Fatalf("retry within the explicit cap should complete, got %v", err)
	}
	if len(prov.reqs) != 2 {
		t.Fatalf("expected 2 provider calls, got %d", len(prov.reqs))
	}
	if got := prov.reqs[1].MaxTokens; got != 6144 {
		t.Errorf("retry max_tokens = %d, want the explicit cap 6144", got)
	}
}

// The retry cap never consumes context the request has not got left: when the
// input already occupies most of the window, the retry cap is bounded by the
// remaining context (below the 8192 fallback), never by the window itself.
func TestToolLoop_LengthStopEmptyReply_RetryCapBoundedByRemainingContext(t *testing.T) {
	prov := &emptyThenAnswerProvider{}
	reg := countRegistry(&countingTool{name: "Write", perm: agenttools.PermW})

	// Build an input whose estimate lands in the range that keeps remaining
	// context strictly between the clamped cap (4096) and the 8192 fallback.
	bigInput := "summarize this research passage carefully and completely. "
	for estimateTokens(bigInput) < 9000 {
		bigInput += "summarize this research passage carefully and completely. "
	}

	_, err := RunToolLoop(t.Context(), ToolLoopInput{
		Provider: prov, Registry: reg, Permissions: bypassPerms(t),
		UserInput: bigInput,
		// 16384/4 clamps the failed request to 4096.
		ContextWindow: 16384,
	})
	if err != nil {
		t.Fatalf("bounded retry should complete, got %v", err)
	}
	if len(prov.reqs) != 2 {
		t.Fatalf("expected 2 provider calls, got %d", len(prov.reqs))
	}
	// Reproduce the loop's own estimate for the input side of the first request.
	first := prov.reqs[0]
	inputUsed := estimateTokens(first.System) + estimateToolTokens(first.Tools)
	for _, m := range first.Messages {
		inputUsed += estimateMessageTokens(m)
	}
	wantCap := 16384 - inputUsed
	if wantCap >= config.DefaultToolLoopMaxTokensPerTurn || wantCap <= 4096 {
		t.Fatalf("test premise: want remaining-context cap in (4096, 8192), computed %d", wantCap)
	}
	if got := prov.reqs[1].MaxTokens; got != wantCap {
		t.Errorf("retry max_tokens = %d, want remaining-context bound %d", got, wantCap)
	}
}

// emptyThenAnswerProvider emits an empty, explicitly length-truncated reply on
// the first call, then a completed answer on the retry.
type emptyThenAnswerProvider struct{ reqs []llm.ChatRequest }

func (p *emptyThenAnswerProvider) Name() string { return "etea" }
func (p *emptyThenAnswerProvider) Capabilities() inference.Capabilities {
	return inference.Capabilities{SupportsTools: true}
}
func (p *emptyThenAnswerProvider) Chat(ctx context.Context, req llm.ChatRequest) (llm.ChatResponse, error) {
	return llm.ChatResponse{}, nil
}
func (p *emptyThenAnswerProvider) StreamChat(ctx context.Context, req llm.ChatRequest) (llm.StreamReader, error) {
	p.reqs = append(p.reqs, req)
	if len(p.reqs) == 1 {
		return &scriptedStream{events: []llm.StreamEvent{
			{Type: llm.EventMessageStart, InputTokens: 100},
			{Type: llm.EventMessageStop, StopReason: llm.StopReasonLength, OutputTokens: 4096},
		}}, nil
	}
	return &scriptedStream{events: []llm.StreamEvent{
		{Type: llm.EventMessageStart, InputTokens: 120},
		{Type: llm.EventTextDelta, TextDelta: "The bug is an off-by-one in matchTable."},
		{Type: llm.EventMessageStop, StopReason: "end_turn", OutputTokens: 90},
	}}, nil
}

// alwaysEmptyLengthProvider emits an empty, explicitly length-truncated reply
// on every call.
type alwaysEmptyLengthProvider struct{ reqs []llm.ChatRequest }

func (p *alwaysEmptyLengthProvider) Name() string { return "aael" }
func (p *alwaysEmptyLengthProvider) Capabilities() inference.Capabilities {
	return inference.Capabilities{SupportsTools: true}
}
func (p *alwaysEmptyLengthProvider) Chat(ctx context.Context, req llm.ChatRequest) (llm.ChatResponse, error) {
	return llm.ChatResponse{}, nil
}
func (p *alwaysEmptyLengthProvider) StreamChat(ctx context.Context, req llm.ChatRequest) (llm.StreamReader, error) {
	p.reqs = append(p.reqs, req)
	return &scriptedStream{events: []llm.StreamEvent{
		{Type: llm.EventMessageStart, InputTokens: 100},
		{Type: llm.EventMessageStop, StopReason: llm.StopReasonLength, OutputTokens: 4096},
	}}, nil
}
