package agent

import (
	"context"
	"errors"
	"fmt"
	"strings"
	"testing"

	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
)

// The empty-reply length-stop retry fires only on positive, output-specific
// metadata from the ACTUAL serving route (llm.ServingRoute.MaxOutputTokens,
// set by a provider that knows the served model's supported output cap). The
// 8192 default per-turn budget alone is NOT evidence that a larger cap is
// supported, and the context window is never used as an output cap. Without
// trustworthy metadata the loop fails closed: one call, typed
// ErrOutputTruncated, no retry. With metadata naming a strictly larger cap,
// exactly ONE tools-disabled retry at the metadata cap, bounded by an explicit
// MaxTokensPerTurn override and the context remaining after the truncated
// request's input — including bounds below 1024.

// The core regression: the fallback 8192 is not evidence of a larger supported
// cap. The served model really only supports 4096 output tokens (the fixture
// rejects anything larger), and the serving route carries no output-limit
// metadata — exactly like every provider today. The old behavior retried at
// 8192 and burned a doomed request; the loop must instead fail closed after
// ONE call with the honest typed error.
func TestToolLoop_LengthStopEmptyReply_UnknownOutputLimitFailsClosed(t *testing.T) {
	cases := []struct {
		name string
		prov inference.Provider
	}{
		{
			name: "route without output-limit metadata",
			prov: &alwaysEmptyLengthProvider{},
		},
		{
			name: "served model caps below the fallback",
			prov: &cappedModelProvider{modelMaxOutput: 4096},
		},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			prov := tc.prov
			write := &countingTool{name: "Write", perm: agenttools.PermW}
			reg := countRegistry(write)

			_, err := RunToolLoop(t.Context(), ToolLoopInput{
				Provider: prov, Registry: reg, Permissions: bypassPerms(t),
				UserInput: "find the bug",
				// 16K window clamps the failed request to 4096; the 8192
				// fallback candidate is strictly larger, but larger is NOT
				// known to be supported — no metadata, no retry.
				ContextWindow: 16384,
			})
			if err == nil {
				t.Fatal("an empty length-truncated reply with no supported larger cap must be explicitly incomplete")
			}
			var le *llm.Error
			if !errors.As(err, &le) || le.Class != llm.ErrOutputTruncated {
				t.Fatalf("must fail closed with typed ErrOutputTruncated, got %v", err)
			}
			if len(provCalls(prov)) != 1 {
				t.Errorf("fallback 8192 alone is not evidence of a larger supported cap: no retry is justified, got %d calls", len(provCalls(prov)))
			}
			if write.calls != 0 {
				t.Errorf("no tool may execute, Write ran %d times", write.calls)
			}
		})
	}
}

// Stale metadata fails closed too: output-limit metadata naming a different
// model than the one the retry request addresses (failover served a backup,
// the retry re-addresses the primary) is not evidence for the retry.
func TestToolLoop_LengthStopEmptyReply_StaleRouteModelFailsClosed(t *testing.T) {
	prov := &lengthStopRouteProvider{route: llm.ServingRoute{
		Model: "backup-model", MaxOutputTokens: 16384, MaxOutputTokensKnown: true,
	}}
	reg := countRegistry(&countingTool{name: "Write", perm: agenttools.PermW})

	_, err := RunToolLoop(t.Context(), ToolLoopInput{
		Provider: prov, Registry: reg, Permissions: bypassPerms(t),
		UserInput: "find the bug", Model: "primary-model",
		ContextWindow: 16384,
	})
	if err == nil {
		t.Fatal("stale output-limit metadata must not justify a retry")
	}
	var le *llm.Error
	if !errors.As(err, &le) || le.Class != llm.ErrOutputTruncated {
		t.Fatalf("want typed ErrOutputTruncated, got %v", err)
	}
	if len(prov.reqs) != 1 {
		t.Errorf("stale metadata must fail closed: 1 call, got %d", len(prov.reqs))
	}
}

// Positive output-specific metadata from the actual serving route justifies
// exactly ONE tools-disabled retry at a strictly larger cap, and the answer
// completes.
func TestToolLoop_LengthStopEmptyReply_SingleLargerCapRetryRecovers(t *testing.T) {
	prov := &lengthStopRouteProvider{route: llm.ServingRoute{
		Model: "known-cap-model", MaxOutputTokens: 8192, MaxOutputTokensKnown: true,
	}}
	write := &countingTool{name: "Write", perm: agenttools.PermW}
	reg := countRegistry(write)

	result, err := RunToolLoop(t.Context(), ToolLoopInput{
		Provider: prov, Registry: reg, Permissions: bypassPerms(t),
		UserInput: "find the bug",
		// 16K window clamps the failed request to 4096; the route's 8192
		// supported output cap is strictly larger — the retry is justified.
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
	if got := prov.reqs[1].MaxTokens; got != 8192 {
		t.Errorf("retry max_tokens = %d, want the serving route's supported output cap 8192", got)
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
	prov := &alwaysEmptyLengthProvider{route: &llm.ServingRoute{
		Model: "known-cap-model", MaxOutputTokens: 8192, MaxOutputTokensKnown: true,
	}}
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

// No retry without a strictly larger supported cap: even with positive route
// metadata, a candidate that does not exceed the failed cap reports "no
// retry" — one call, typed incomplete.
func TestToolLoop_LengthStopEmptyReply_NoLargerCapSkipsRetry(t *testing.T) {
	knownRoute := llm.ServingRoute{Model: "known-cap-model", MaxOutputTokens: 8192, MaxOutputTokensKnown: true}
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
			name: "explicit cap below the metadata cap",
			in:   ToolLoopInput{MaxTokensPerTurn: 4096},
		},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			prov := &alwaysEmptyLengthProvider{route: &knownRoute}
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
	prov := &lengthStopRouteProvider{route: llm.ServingRoute{
		Model: "known-cap-model", MaxOutputTokens: 8192, MaxOutputTokensKnown: true,
	}}
	reg := countRegistry(&countingTool{name: "Write", perm: agenttools.PermW})

	_, err := RunToolLoop(t.Context(), ToolLoopInput{
		Provider: prov, Registry: reg, Permissions: bypassPerms(t),
		UserInput: "find the bug",
		// 16384/4 clamps the failed request to 4096, but the explicit cap
		// caps the retry at 6144 — below the route's 8192 metadata.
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
// remaining context (below the supported cap), never by the window itself.
func TestToolLoop_LengthStopEmptyReply_RetryCapBoundedByRemainingContext(t *testing.T) {
	prov := &lengthStopRouteProvider{route: llm.ServingRoute{
		Model: "known-cap-model", MaxOutputTokens: 8192, MaxOutputTokensKnown: true,
	}}
	reg := countRegistry(&countingTool{name: "Write", perm: agenttools.PermW})

	// Build an input whose estimate lands in the range that keeps remaining
	// context strictly between the clamped cap (4096) and the supported cap.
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
	// Reproduce the loop's own budget for the first request: the applicable
	// headroom is the ORIGINAL request's prompt budget (the same safety
	// fraction preflight enforces), not the route-replaced window the failed
	// response leaves behind — which is zero whenever the route does not
	// positively report a window — and the retry cap must also leave room for
	// the continuation prompt's own cost on top of the truncated request's
	// input.
	first := prov.reqs[0]
	firstBudget := EstimateRequestBudget(RequestBudgetInput{
		System:        first.System,
		Messages:      first.Messages,
		Tools:         first.Tools,
		MaxTokens:     first.MaxTokens,
		ContextWindow: 16384,
	})
	wantCap := firstBudget.PromptBudget - (firstBudget.EstimatedUsed - firstBudget.OutputReserve) - lengthStopRetryNoteTokens()
	if wantCap >= 8192 || wantCap <= 4096 {
		t.Fatalf("test premise: want remaining-context cap in (4096, 8192), computed %d", wantCap)
	}
	if got := prov.reqs[1].MaxTokens; got != wantCap {
		t.Errorf("retry max_tokens = %d, want remaining-context bound %d", got, wantCap)
	}
}

// Bounds hold even below 1024: an explicit caller cap below the 1024 floor
// must never be inflated into a larger "retry" cap. The empty length-stop
// fails closed — one call, typed incomplete — instead of retrying above the
// caller's explicit limit.
func TestToolLoop_LengthStopEmptyReply_ExplicitCapBelow1024NeverInflated(t *testing.T) {
	prov := &lengthStopRouteProvider{route: llm.ServingRoute{
		Model: "known-cap-model", MaxOutputTokens: 8192, MaxOutputTokensKnown: true,
	}}
	reg := countRegistry(&countingTool{name: "Write", perm: agenttools.PermW})

	_, err := RunToolLoop(t.Context(), ToolLoopInput{
		Provider: prov, Registry: reg, Permissions: bypassPerms(t),
		UserInput: "find the bug",
		// The explicit 512 cap is both the failed cap and the retry bound:
		// no strictly larger cap fits, so no retry — not a floored 1024.
		MaxTokensPerTurn: 512,
	})
	if err == nil {
		t.Fatal("an explicit cap that already bounds the candidate must fail closed, not retry above the caller's cap")
	}
	var le *llm.Error
	if !errors.As(err, &le) || le.Class != llm.ErrOutputTruncated {
		t.Fatalf("want typed ErrOutputTruncated, got %v", err)
	}
	if len(prov.reqs) != 1 {
		t.Fatalf("explicit cap below 1024 must bound the retry: 1 call, got %d", len(prov.reqs))
	}
	if got := prov.reqs[0].MaxTokens; got != 512 {
		t.Errorf("failed request max_tokens = %d, want the explicit 512", got)
	}
}

// Bounds hold even below 1024 on the context side: when the remaining context
// after the truncated request's input is below the failed cap (and below
// 1024), the candidate cannot exceed the failed cap, so the retry is skipped
// rather than floored back up to the failed cap's size.
func TestToolLoop_LengthStopEmptyReply_RemainingContextBelowFailedCapSkipsRetry(t *testing.T) {
	route := llm.ServingRoute{
		Model: "known-cap-model", MaxOutputTokens: 8192, MaxOutputTokensKnown: true,
	}
	reg := countRegistry(&countingTool{name: "Write", perm: agenttools.PermW})

	// The intended branch is a narrow band on the input size: the failed
	// request must still fit preflight (input + failedCap <= the prompt
	// budget), while the headroom left after the continuation prompt's own
	// cost must stay below the failed cap (so the candidate cannot exceed
	// it). Calibrate the loop's own tool-schema cost with a cheap completed
	// run, then aim the fixture's input at the band's center so estimator
	// overshoot stays inside the branch instead of hitting preflight.
	cal := &lengthStopRouteProvider{route: route}
	if _, err := RunToolLoop(t.Context(), ToolLoopInput{
		Provider: cal, Registry: reg, Permissions: bypassPerms(t),
		UserInput: "find the bug", ContextWindow: 4096,
	}); err != nil {
		t.Fatalf("calibration run must complete, got %v", err)
	}
	toolTokens := estimateToolTokens(cal.reqs[0].Tools)

	window := 4096
	promptBudget := int(float64(window) * preflightSafetyFraction)
	failedCap := window / 4 // 4096/4 clamps the failed request to 1024
	noteCost := lengthStopRetryNoteTokens()
	// Fit wants inputUsed <= promptBudget - failedCap; skip wants
	// promptBudget - inputUsed - noteCost < failedCap. On the user-message
	// size that is the noteCost-wide band
	// (promptBudget - failedCap - toolTokens - noteCost, ... - toolTokens].
	bandCeil := promptBudget - failedCap - toolTokens
	bandFloor := bandCeil - noteCost + 1
	target := bandFloor + (bandCeil-bandFloor)/2
	unit := "summarize this research passage carefully and completely. "
	bigInput := unit
	for estimateTokens(bigInput) < target {
		bigInput += unit
	}

	prov := &lengthStopRouteProvider{route: route}
	_, err := RunToolLoop(t.Context(), ToolLoopInput{
		Provider: prov, Registry: reg, Permissions: bypassPerms(t),
		UserInput: bigInput,
		// 4096/4 clamps the failed request to 1024.
		ContextWindow: window,
	})
	if err == nil {
		t.Fatal("remaining context below the failed cap must fail closed, not retry")
	}
	var le *llm.Error
	if !errors.As(err, &le) || le.Class != llm.ErrOutputTruncated {
		t.Fatalf("want typed ErrOutputTruncated, got %v", err)
	}
	if len(prov.reqs) != 1 {
		t.Fatalf("remaining-context bound below the failed cap: 1 call, got %d", len(prov.reqs))
	}
	// The fixture must reach the intended branch, not fall into it by
	// accident: the failed request was served (so it fit preflight) and the
	// remaining-context candidate is strictly below the failed cap.
	first := prov.reqs[0]
	firstBudget := EstimateRequestBudget(RequestBudgetInput{
		System:        first.System,
		Messages:      first.Messages,
		Tools:         first.Tools,
		MaxTokens:     first.MaxTokens,
		ContextWindow: window,
	})
	if !firstBudget.Fits {
		t.Fatalf("test premise: failed request must fit preflight (used %d, budget %d)", firstBudget.EstimatedUsed, firstBudget.PromptBudget)
	}
	if remaining := firstBudget.PromptBudget - (firstBudget.EstimatedUsed - firstBudget.OutputReserve) - noteCost; remaining >= failedCap {
		t.Fatalf("test premise: remaining-context candidate %d must be below the failed cap %d", remaining, failedCap)
	}
}

// lengthStopRouteProvider emits an empty, explicitly length-truncated reply on
// the first call whose serving route carries the configured output-limit
// metadata, then a completed answer on the retry.
type lengthStopRouteProvider struct {
	reqs  []llm.ChatRequest
	route llm.ServingRoute
}

func (p *lengthStopRouteProvider) Name() string { return "lsrp" }
func (p *lengthStopRouteProvider) Capabilities() inference.Capabilities {
	return inference.Capabilities{SupportsTools: true}
}
func (p *lengthStopRouteProvider) Chat(ctx context.Context, req llm.ChatRequest) (llm.ChatResponse, error) {
	return llm.ChatResponse{}, nil
}
func (p *lengthStopRouteProvider) StreamChat(ctx context.Context, req llm.ChatRequest) (llm.StreamReader, error) {
	p.reqs = append(p.reqs, req)
	if len(p.reqs) == 1 {
		return &scriptedStream{events: []llm.StreamEvent{
			{Type: llm.EventMessageStart, InputTokens: 100, Route: &p.route},
			{Type: llm.EventMessageStop, StopReason: llm.StopReasonLength, OutputTokens: 4096},
		}}, nil
	}
	return &scriptedStream{events: []llm.StreamEvent{
		{Type: llm.EventMessageStart, InputTokens: 120, Route: &p.route},
		{Type: llm.EventTextDelta, TextDelta: "The bug is an off-by-one in matchTable."},
		{Type: llm.EventMessageStop, StopReason: "end_turn", OutputTokens: 90},
	}}, nil
}

// alwaysEmptyLengthProvider emits an empty, explicitly length-truncated reply
// on every call, optionally attributing the configured serving route.
type alwaysEmptyLengthProvider struct {
	reqs  []llm.ChatRequest
	route *llm.ServingRoute
}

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
		{Type: llm.EventMessageStart, InputTokens: 100, Route: p.route},
		{Type: llm.EventMessageStop, StopReason: llm.StopReasonLength, OutputTokens: 4096},
	}}, nil
}

// cappedModelProvider simulates a served model with a hard provider-enforced
// output cap: it rejects any request whose max_tokens exceeds the cap, and
// its serving route carries no output-limit metadata (the route cannot claim
// a cap the loop was never told).
type cappedModelProvider struct {
	reqs           []llm.ChatRequest
	modelMaxOutput int
}

func (p *cappedModelProvider) Name() string { return "cmp" }
func (p *cappedModelProvider) Capabilities() inference.Capabilities {
	return inference.Capabilities{SupportsTools: true}
}
func (p *cappedModelProvider) Chat(ctx context.Context, req llm.ChatRequest) (llm.ChatResponse, error) {
	return llm.ChatResponse{}, nil
}
func (p *cappedModelProvider) StreamChat(ctx context.Context, req llm.ChatRequest) (llm.StreamReader, error) {
	p.reqs = append(p.reqs, req)
	if req.MaxTokens > p.modelMaxOutput {
		return &scriptedStream{events: []llm.StreamEvent{
			{Type: llm.EventMessageStart, InputTokens: 100, Route: &llm.ServingRoute{Model: "capped-model"}},
			{Type: llm.EventError, Err: fmt.Errorf("max_tokens %d exceeds the model's maximum output of %d", req.MaxTokens, p.modelMaxOutput)},
		}}, nil
	}
	return &scriptedStream{events: []llm.StreamEvent{
		{Type: llm.EventMessageStart, InputTokens: 100, Route: &llm.ServingRoute{Model: "capped-model"}},
		{Type: llm.EventMessageStop, StopReason: llm.StopReasonLength, OutputTokens: 4096},
	}}, nil
}

// provRecords exposes the recorded requests of the length-stop fixture
// providers so table tests can assert call counts across provider types.
func provCalls(p inference.Provider) []llm.ChatRequest {
	switch v := p.(type) {
	case *alwaysEmptyLengthProvider:
		return v.reqs
	case *cappedModelProvider:
		return v.reqs
	case *lengthStopRouteProvider:
		return v.reqs
	}
	return nil
}
