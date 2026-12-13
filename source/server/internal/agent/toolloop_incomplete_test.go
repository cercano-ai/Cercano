package agent

import (
	"context"
	"encoding/json"
	"errors"
	"strings"
	"testing"

	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
)

// countingTool is a registry tool that records every actual execution so tests
// can prove whether pending (malformed) calls reached the tool or not.
type countingTool struct {
	name  string
	perm  agenttools.Permission
	calls int
}

func (c *countingTool) Name() string                      { return c.name }
func (c *countingTool) Description() string               { return "counting stub" }
func (c *countingTool) Permission() agenttools.Permission { return c.perm }
func (c *countingTool) Schema() json.RawMessage           { return json.RawMessage(`{"type":"object"}`) }
func (c *countingTool) Execute(_ context.Context, _ json.RawMessage) (*agenttools.Result, error) {
	c.calls++
	return &agenttools.Result{Type: agenttools.ResultText, Text: "ok"}, nil
}

func countRegistry(tools ...*countingTool) *agenttools.Registry {
	r := agenttools.NewRegistry()
	for _, t := range tools {
		r.MustRegister(t)
	}
	return r
}

func bypassPerms(t *testing.T) *PermissionStore {
	t.Helper()
	return NewStaticPermissionStore(ModeBypass)
}

// A no-tool final response whose stop reason is "length" was cut off at the
// output-token cap. The loop must NOT report it as a completed answer: the
// result must carry the typed output-truncation error while still retaining
// the partial text, blocks, history, token usage, and called-tools list.
func TestToolLoop_FinalTextLengthTruncation_ExplicitlyIncomplete(t *testing.T) {
	prov := &lengthTextProvider{text: "The bug is in matchTable, specifically the", stopReason: llm.StopReasonLength}
	reg := countRegistry(&countingTool{name: "Grep", perm: agenttools.PermR})

	result, err := RunToolLoop(t.Context(), ToolLoopInput{
		Provider: prov, Registry: reg, Permissions: bypassPerms(t),
		UserInput: "find the bug",
	})
	if err == nil {
		t.Fatal("a length-truncated final response must be reported as incomplete, not success")
	}
	var le *llm.Error
	if !errors.As(err, &le) {
		t.Fatalf("error should be a typed llm.Error, got %T: %v", err, err)
	}
	if le.Class != llm.ErrOutputTruncated {
		t.Errorf("error class = %q, want ErrOutputTruncated (nonretryable, nonfailoverable)", le.Class)
	}
	if result.FinalText != "The bug is in matchTable, specifically the" {
		t.Errorf("partial final text must be retained, got %q", result.FinalText)
	}
	if len(result.FinalBlocks) == 0 {
		t.Error("final blocks must be retained")
	}
	if len(result.History) == 0 {
		t.Error("history must be retained")
	}
	if len(result.CalledTools) != 0 || result.ToolCallCount != 0 {
		t.Errorf("called tools/tool call count = %v/%d, want 0/0", result.CalledTools, result.ToolCallCount)
	}
}

// The same requirement on the iteration-cap degradation pass: the final
// no-tool answer at maxIters+1 must be flagged incomplete when it hits the
// output-token cap, while the tools called earlier in the run are preserved.
func TestToolLoop_IterationCapFinalTruncation_ExplicitlyIncomplete(t *testing.T) {
	prov := &capThenTruncatedTextProvider{}
	glob := &countingTool{name: "Glob", perm: agenttools.PermR}
	reg := countRegistry(glob)

	result, err := RunToolLoop(t.Context(), ToolLoopInput{
		Provider: prov, Registry: reg, Permissions: bypassPerms(t),
		UserInput: "scan everything", MaxIterations: 1,
	})
	if err == nil {
		t.Fatal("iteration-cap final answer cut at the output limit must be reported as incomplete")
	}
	var le *llm.Error
	if !errors.As(err, &le) || le.Class != llm.ErrOutputTruncated {
		t.Fatalf("error should be typed ErrOutputTruncated, got %v", err)
	}
	if len(result.CalledTools) != 1 || result.CalledTools[0] != "Glob" {
		t.Errorf("called tools must be preserved on truncated cap answers, got %v", result.CalledTools)
	}
	if result.ToolCallCount != 1 {
		t.Errorf("tool call count = %d, want 1", result.ToolCallCount)
	}
	if result.FinalText == "" {
		t.Error("partial final text must be retained")
	}
}

// Terminal exhaustion: a model that repeatedly emits oversized, length-cut
// tool calls never executes anything. The abort after three consecutive error
// iterations must classify this distinctly as output truncation (so callers can
// distinguish it from generic tool failures), and the result must truthfully
// identify the calls: recorded as emitted, but zero executed.
func TestToolLoop_RepeatedTruncatedToolCalls_AbortsAsOutputTruncation(t *testing.T) {
	prov := &alwaysTruncatedProvider{}
	write := &countingTool{name: "Write", perm: agenttools.PermW}
	reg := countRegistry(write)

	result, err := RunToolLoop(t.Context(), ToolLoopInput{
		Provider: prov, Registry: reg, Permissions: bypassPerms(t),
		UserInput: "write the dashboard", MaxIterations: 10,
	})
	if err == nil {
		t.Fatal("repeated truncated tool calls must abort the loop")
	}
	var le *llm.Error
	if !errors.As(err, &le) {
		t.Fatalf("abort should carry a typed llm.Error, got %T: %v", err, err)
	}
	if le.Class != llm.ErrOutputTruncated {
		t.Errorf("terminal exhaustion from repeated output truncation must be classed ErrOutputTruncated, got %q", le.Class)
	}
	if !strings.Contains(err.Error(), "output") {
		t.Errorf("abort message should name output truncation, got %q", err.Error())
	}
	if write.calls != 0 {
		t.Errorf("truncated calls must never reach the tool; tool executed %d times", write.calls)
	}
	if len(result.CalledTools) != 1 || result.CalledTools[0] != "Write" {
		t.Errorf("called tools must record the emitted (unexecuted) calls, got %v", result.CalledTools)
	}
	if result.ToolCallCount != 3 {
		t.Errorf("tool call count = %d, want 3 emitted calls", result.ToolCallCount)
	}
	if len(result.History) == 0 {
		t.Error("history must be preserved at the abort")
	}
}

// Terminal exhaustion with completed work earlier in the run: the successful
// tool call, its result in history, and the called-tools record must all be
// preserved when the later truncated-call iterations trigger the abort.
func TestToolLoop_TruncationAbort_PreservesEarlierSuccessfulTool(t *testing.T) {
	prov := &successThenTruncatedProvider{}
	glob := &countingTool{name: "Glob", perm: agenttools.PermR}
	reg := countRegistry(glob)

	result, err := RunToolLoop(t.Context(), ToolLoopInput{
		Provider: prov, Registry: reg, Permissions: bypassPerms(t),
		UserInput: "scan then write", MaxIterations: 10,
	})
	if err == nil {
		t.Fatal("expected abort after the truncated iterations")
	}
	var le *llm.Error
	if !errors.As(err, &le) || le.Class != llm.ErrOutputTruncated {
		t.Fatalf("abort should be classed ErrOutputTruncated, got %v", err)
	}
	if glob.calls != 1 {
		t.Errorf("the earlier successful Glob call must have executed exactly once, got %d", glob.calls)
	}
	res := errResultFor(result.History, "ok1")
	if res == nil {
		t.Fatal("history: successful tool_result for ok1 not preserved")
	}
	if res.IsError {
		t.Error("the preserved successful tool_result must not be flagged as an error")
	}
	if len(result.CalledTools) != 2 || result.CalledTools[0] != "Glob" || result.CalledTools[1] != "Write" {
		t.Errorf("called tools = %v, want [Glob Write]", result.CalledTools)
	}
	if result.ToolCallCount != 4 {
		t.Errorf("tool call count = %d, want 4 emitted calls", result.ToolCallCount)
	}
}

// Mixed failures must not be mislabeled: plain malformed JSON (not truncated)
// repeated across iterations still aborts with the generic tool-error
// classification, not the output-truncation one.
func TestToolLoop_GenericMalformedAbort_NotMislabelledAsTruncation(t *testing.T) {
	prov := &alwaysMalformedProvider{}
	write := &countingTool{name: "Write", perm: agenttools.PermW}
	reg := countRegistry(write)

	_, err := RunToolLoop(t.Context(), ToolLoopInput{
		Provider: prov, Registry: reg, Permissions: bypassPerms(t),
		UserInput: "write the dashboard", MaxIterations: 10,
	})
	if err == nil {
		t.Fatal("repeated malformed tool calls must abort the loop")
	}
	if !strings.Contains(err.Error(), "3 consecutive iterations of tool errors") {
		t.Errorf("generic malformed abort message must be unchanged, got %q", err.Error())
	}
	var le *llm.Error
	if errors.As(err, &le) && le.Class == llm.ErrOutputTruncated {
		t.Errorf("non-truncated malformed calls must not be classed as output truncation")
	}
}

// The chunk advice works: after being told its oversized call was cut at the
// output limit, a model that resends a smaller valid call succeeds — the loop
// recovers with no retries or JSON auto-repair.
func TestToolLoop_TruncatedThenSmallerCall_Recovers(t *testing.T) {
	prov := &truncatedThenRecoversProvider{}
	write := &countingTool{name: "Write", perm: agenttools.PermW}
	reg := countRegistry(write)

	result, err := RunToolLoop(t.Context(), ToolLoopInput{
		Provider: prov, Registry: reg, Permissions: bypassPerms(t),
		UserInput: "write the dashboard", MaxIterations: 10,
	})
	if err != nil {
		t.Fatalf("recovery via a smaller call must succeed, got %v", err)
	}
	if write.calls != 1 {
		t.Errorf("the smaller resent call must execute exactly once, got %d", write.calls)
	}
	if result.FinalText != "done" {
		t.Errorf("final text = %q, want %q", result.FinalText, "done")
	}
	if result.ToolCallCount != 2 {
		t.Errorf("tool call count = %d, want 2 (one truncated, one resent)", result.ToolCallCount)
	}
}

// A confirmed length stop with partial final prose earns exactly ONE
// tools-disabled continuation. The continuation request must carry no tool
// catalog; its answer completes the severed prose; the original prefix is
// preserved exactly once; and usage from BOTH responses is aggregated.
func TestToolLoop_LengthStopPartialProse_SingleToolsDisabledContinuation(t *testing.T) {
	prov := &truncatedThenCompletesProvider{}
	reg := countRegistry(&countingTool{name: "Write", perm: agenttools.PermW})

	result, err := RunToolLoop(t.Context(), ToolLoopInput{
		Provider: prov, Registry: reg, Permissions: bypassPerms(t),
		UserInput: "find the bug",
	})
	if err != nil {
		t.Fatalf("one tools-disabled continuation should complete the severed answer, got %v", err)
	}
	want := "The bug is in matchTable, specifically the match overflows an empty rows slice."
	if result.FinalText != want {
		t.Errorf("final text = %q, want prefix preserved once plus continuation %q", result.FinalText, want)
	}
	if len(prov.reqs) != 2 {
		t.Fatalf("expected exactly 2 provider calls (original + one continuation), got %d", len(prov.reqs))
	}
	if len(prov.reqs[0].Tools) == 0 {
		t.Error("sanity: the original request should have carried the tool catalog")
	}
	if len(prov.reqs[1].Tools) != 0 {
		t.Errorf("continuation must be tools-disabled, got %d tools", len(prov.reqs[1].Tools))
	}
	if prov.reqs[1].MaxTokens <= 0 {
		t.Errorf("continuation must keep the per-turn output cap, got max_tokens=%d", prov.reqs[1].MaxTokens)
	}
	if result.CumulativeInputTokens != 220 || result.CumulativeOutputTokens != 90 {
		t.Errorf("usage must aggregate both responses: in=%d out=%d, want 220/90",
			result.CumulativeInputTokens, result.CumulativeOutputTokens)
	}
}

// Second cutoff: the tools-disabled continuation is itself cut at the
// output-token limit, so the explicit incomplete error must be retained. The
// fixture re-emits the same severed prose, so the original prefix must appear
// exactly once — a restarting model cannot duplicate it.
func TestToolLoop_LengthStop_SecondCutoffRetainsIncompleteError(t *testing.T) {
	prov := &lengthTextProvider{text: "The bug is in matchTable, specifically the", stopReason: llm.StopReasonLength}
	rec := &recordingStreamProvider{Provider: prov}
	write := &countingTool{name: "Write", perm: agenttools.PermW}
	reg := countRegistry(write)

	result, err := RunToolLoop(t.Context(), ToolLoopInput{
		Provider: rec, Registry: reg, Permissions: bypassPerms(t),
		UserInput: "find the bug",
	})
	if err == nil {
		t.Fatal("a second cutoff must still be reported as explicitly incomplete")
	}
	var le *llm.Error
	if !errors.As(err, &le) || le.Class != llm.ErrOutputTruncated {
		t.Fatalf("second cutoff must retain the typed ErrOutputTruncated error, got %v", err)
	}
	if write.calls != 0 {
		t.Errorf("no tool may execute across a length-stop continuation, Write ran %d times", write.calls)
	}
	if len(rec.reqs) != 2 {
		t.Fatalf("a partial-prose length stop must earn exactly one continuation (2 calls), got %d", len(rec.reqs))
	}
	if len(rec.reqs[1].Tools) != 0 {
		t.Errorf("continuation must be tools-disabled, got %d tools", len(rec.reqs[1].Tools))
	}
	if result.FinalText != "The bug is in matchTable, specifically the" {
		t.Errorf("the re-emitted prefix must be preserved exactly once, got %q", result.FinalText)
	}
}

// Unsafe continuation: the tools-disabled continuation reaches for a tool
// anyway. The call is never executed, the call accounting stays truthful
// (emitted but not run), and the explicit incomplete error is retained with
// the original partial prose.
func TestToolLoop_LengthStop_UnsafeContinuation_NeverExecutesToolCalls(t *testing.T) {
	prov := &truncatedThenToolCallProvider{}
	write := &countingTool{name: "Write", perm: agenttools.PermW}
	reg := countRegistry(write)

	result, err := RunToolLoop(t.Context(), ToolLoopInput{
		Provider: prov, Registry: reg, Permissions: bypassPerms(t),
		UserInput: "write the dashboard",
	})
	if err == nil {
		t.Fatal("a continuation that attempts tool calls is unsafe and must stay incomplete")
	}
	var le *llm.Error
	if !errors.As(err, &le) || le.Class != llm.ErrOutputTruncated {
		t.Fatalf("unsafe continuation must retain the typed ErrOutputTruncated error, got %v", err)
	}
	if write.calls != 0 {
		t.Errorf("the continuation tool call must never execute, Write ran %d times", write.calls)
	}
	if result.FinalText != "The bug is in matchTable, specifically the" {
		t.Errorf("the original partial prose must be retained, got %q", result.FinalText)
	}
	if len(result.CalledTools) != 1 || result.CalledTools[0] != "Write" {
		t.Errorf("called tools must truthfully record the emitted (unexecuted) continuation call, got %v", result.CalledTools)
	}
	if result.ToolCallCount != 1 {
		t.Errorf("tool call count = %d, want 1 emitted continuation call", result.ToolCallCount)
	}
}

// truncatedThenCompletesProvider emits a length-cut partial answer on the
// first call (like lengthTextProvider) and a completing continuation on the
// second, recording every request so tests can assert the continuation was
// tools-disabled. Usage is populated per response so aggregation is checkable.
type truncatedThenCompletesProvider struct{ reqs []llm.ChatRequest }

func (p *truncatedThenCompletesProvider) Name() string { return "ttc" }
func (p *truncatedThenCompletesProvider) Capabilities() inference.Capabilities {
	return inference.Capabilities{SupportsTools: true}
}
func (p *truncatedThenCompletesProvider) Chat(ctx context.Context, req llm.ChatRequest) (llm.ChatResponse, error) {
	return llm.ChatResponse{}, nil
}
func (p *truncatedThenCompletesProvider) StreamChat(ctx context.Context, req llm.ChatRequest) (llm.StreamReader, error) {
	p.reqs = append(p.reqs, req)
	if len(p.reqs) == 1 {
		return &scriptedStream{events: []llm.StreamEvent{
			{Type: llm.EventMessageStart, InputTokens: 100},
			{Type: llm.EventTextDelta, TextDelta: "The bug is in matchTable, specifically the"},
			{Type: llm.EventMessageStop, StopReason: llm.StopReasonLength, OutputTokens: 50},
		}}, nil
	}
	return &scriptedStream{events: []llm.StreamEvent{
		{Type: llm.EventMessageStart, InputTokens: 120},
		{Type: llm.EventTextDelta, TextDelta: " match overflows an empty rows slice."},
		{Type: llm.EventMessageStop, StopReason: "end_turn", OutputTokens: 40},
	}}, nil
}

// truncatedThenToolCallProvider emits a length-cut partial answer on the first
// call, then an unsafe continuation that attempts a Write tool call instead of
// finishing the prose — its invocation must never run.
type truncatedThenToolCallProvider struct{}

func (p *truncatedThenToolCallProvider) Name() string { return "tttc" }
func (p *truncatedThenToolCallProvider) Capabilities() inference.Capabilities {
	return inference.Capabilities{SupportsTools: true}
}
func (p *truncatedThenToolCallProvider) Chat(ctx context.Context, req llm.ChatRequest) (llm.ChatResponse, error) {
	return llm.ChatResponse{}, nil
}
func (p *truncatedThenToolCallProvider) StreamChat(ctx context.Context, req llm.ChatRequest) (llm.StreamReader, error) {
	if len(req.Tools) > 0 {
		return &scriptedStream{events: []llm.StreamEvent{
			{Type: llm.EventMessageStart},
			{Type: llm.EventTextDelta, TextDelta: "The bug is in matchTable, specifically the"},
			{Type: llm.EventMessageStop, StopReason: llm.StopReasonLength},
		}}, nil
	}
	return &scriptedStream{events: blocksToEvents([]llm.Block{
		{Type: llm.BlockToolUse, ToolUseID: "u1", ToolName: "Write", ToolInput: json.RawMessage(`{"path":"a.txt","content":"x"}`)},
	})}, nil
}

// recordingStreamProvider wraps a Provider fixture, recording every streamed
// request so tests can assert what the loop actually sent.
type recordingStreamProvider struct {
	inference.Provider
	reqs []llm.ChatRequest
}

func (p *recordingStreamProvider) StreamChat(ctx context.Context, req llm.ChatRequest) (llm.StreamReader, error) {
	p.reqs = append(p.reqs, req)
	return p.Provider.StreamChat(ctx, req)
}

// ToolCallCount must count real invocations, not distinct names: two Glob
// invocations in different turns give one CalledTools entry but count 2.
func TestToolLoop_ToolCallCount_CountsInvocationsNotNames(t *testing.T) {
	prov := &twoInvocationProvider{}
	glob := &countingTool{name: "Glob", perm: agenttools.PermR}
	reg := countRegistry(glob)

	result, err := RunToolLoop(t.Context(), ToolLoopInput{
		Provider: prov, Registry: reg, Permissions: bypassPerms(t),
		UserInput: "scan twice", MaxIterations: 10,
	})
	if err != nil {
		t.Fatal(err)
	}
	if len(result.CalledTools) != 1 || result.CalledTools[0] != "Glob" {
		t.Errorf("called tools = %v, want single distinct name [Glob]", result.CalledTools)
	}
	if result.ToolCallCount != 2 {
		t.Errorf("tool call count = %d, want 2 actual invocations", result.ToolCallCount)
	}
	if glob.calls != 2 {
		t.Errorf("Glob executed %d times, want 2", glob.calls)
	}
}

// --- providers ---

type lengthTextProvider struct {
	text       string
	stopReason string
}

func (p *lengthTextProvider) Name() string { return "length-text" }
func (p *lengthTextProvider) Capabilities() inference.Capabilities {
	return inference.Capabilities{SupportsTools: true}
}
func (p *lengthTextProvider) Chat(context.Context, llm.ChatRequest) (llm.ChatResponse, error) {
	return llm.ChatResponse{}, nil
}
func (p *lengthTextProvider) StreamChat(context.Context, llm.ChatRequest) (llm.StreamReader, error) {
	return &scriptedStream{events: []llm.StreamEvent{
		{Type: llm.EventMessageStart},
		{Type: llm.EventTextDelta, TextDelta: p.text},
		{Type: llm.EventMessageStop, StopReason: p.stopReason},
	}}, nil
}

// capThenTruncatedTextProvider calls a tool once, then (on the iteration-cap
// final pass) answers with text cut at the output limit.
type capThenTruncatedTextProvider struct{ calls int }

func (p *capThenTruncatedTextProvider) Name() string { return "cap-then-truncated" }
func (p *capThenTruncatedTextProvider) Capabilities() inference.Capabilities {
	return inference.Capabilities{SupportsTools: true}
}
func (p *capThenTruncatedTextProvider) Chat(context.Context, llm.ChatRequest) (llm.ChatResponse, error) {
	return llm.ChatResponse{}, nil
}
func (p *capThenTruncatedTextProvider) StreamChat(context.Context, llm.ChatRequest) (llm.StreamReader, error) {
	defer func() { p.calls++ }()
	if p.calls == 0 {
		return &scriptedStream{events: []llm.StreamEvent{
			{Type: llm.EventMessageStart},
			{Type: llm.EventToolUseStart, ToolUseID: "g1", ToolName: "Glob"},
			{Type: llm.EventToolUseInputDelta, TextDelta: `{"pattern":"*.go"}`},
			{Type: llm.EventToolUseStop},
			{Type: llm.EventMessageStop, StopReason: "end_turn"},
		}}, nil
	}
	return &scriptedStream{events: []llm.StreamEvent{
		{Type: llm.EventMessageStart},
		{Type: llm.EventTextDelta, TextDelta: "Best partial answer: the bug is in"},
		{Type: llm.EventMessageStop, StopReason: llm.StopReasonLength},
	}}, nil
}

// alwaysTruncatedProvider emits the oversized length-cut Write call forever.
type alwaysTruncatedProvider struct{ calls int }

func (p *alwaysTruncatedProvider) Name() string { return "always-truncated" }
func (p *alwaysTruncatedProvider) Capabilities() inference.Capabilities {
	return inference.Capabilities{SupportsTools: true}
}
func (p *alwaysTruncatedProvider) Chat(context.Context, llm.ChatRequest) (llm.ChatResponse, error) {
	return llm.ChatResponse{}, nil
}
func (p *alwaysTruncatedProvider) StreamChat(context.Context, llm.ChatRequest) (llm.StreamReader, error) {
	return &scriptedStream{events: []llm.StreamEvent{
		{Type: llm.EventMessageStart},
		{Type: llm.EventToolUseStart, ToolUseID: "w1", ToolName: "Write"},
		{Type: llm.EventToolUseInputDelta, TextDelta: truncatedInput},
		{Type: llm.EventToolUseStop},
		{Type: llm.EventMessageStop, StopReason: llm.StopReasonLength},
	}}, nil
}

// successThenTruncatedProvider executes one valid Glob call, then emits the
// oversized length-cut Write call forever.
type successThenTruncatedProvider struct{ calls int }

func (p *successThenTruncatedProvider) Name() string { return "success-then-truncated" }
func (p *successThenTruncatedProvider) Capabilities() inference.Capabilities {
	return inference.Capabilities{SupportsTools: true}
}
func (p *successThenTruncatedProvider) Chat(context.Context, llm.ChatRequest) (llm.ChatResponse, error) {
	return llm.ChatResponse{}, nil
}
func (p *successThenTruncatedProvider) StreamChat(context.Context, llm.ChatRequest) (llm.StreamReader, error) {
	defer func() { p.calls++ }()
	if p.calls == 0 {
		return &scriptedStream{events: []llm.StreamEvent{
			{Type: llm.EventMessageStart},
			{Type: llm.EventToolUseStart, ToolUseID: "ok1", ToolName: "Glob"},
			{Type: llm.EventToolUseInputDelta, TextDelta: `{"pattern":"*.go"}`},
			{Type: llm.EventToolUseStop},
			{Type: llm.EventMessageStop, StopReason: "end_turn"},
		}}, nil
	}
	return &scriptedStream{events: []llm.StreamEvent{
		{Type: llm.EventMessageStart},
		{Type: llm.EventToolUseStart, ToolUseID: "w1", ToolName: "Write"},
		{Type: llm.EventToolUseInputDelta, TextDelta: truncatedInput},
		{Type: llm.EventToolUseStop},
		{Type: llm.EventMessageStop, StopReason: llm.StopReasonLength},
	}}, nil
}

// alwaysMalformedProvider emits the same malformed input but with a normal
// stop reason: a genuine authoring mistake, not a size limit.
type alwaysMalformedProvider struct{}

func (p *alwaysMalformedProvider) Name() string { return "always-malformed" }
func (p *alwaysMalformedProvider) Capabilities() inference.Capabilities {
	return inference.Capabilities{SupportsTools: true}
}
func (p *alwaysMalformedProvider) Chat(context.Context, llm.ChatRequest) (llm.ChatResponse, error) {
	return llm.ChatResponse{}, nil
}
func (p *alwaysMalformedProvider) StreamChat(context.Context, llm.ChatRequest) (llm.StreamReader, error) {
	return &scriptedStream{events: []llm.StreamEvent{
		{Type: llm.EventMessageStart},
		{Type: llm.EventToolUseStart, ToolUseID: "w1", ToolName: "Write"},
		{Type: llm.EventToolUseInputDelta, TextDelta: truncatedInput},
		{Type: llm.EventToolUseStop},
		{Type: llm.EventMessageStop, StopReason: "stop"},
	}}, nil
}

// truncatedThenRecoversProvider emits one oversized length-cut call, then a
// valid smaller call, then a plain text answer.
type truncatedThenRecoversProvider struct{ calls int }

func (p *truncatedThenRecoversProvider) Name() string { return "truncated-then-recovers" }
func (p *truncatedThenRecoversProvider) Capabilities() inference.Capabilities {
	return inference.Capabilities{SupportsTools: true}
}
func (p *truncatedThenRecoversProvider) Chat(context.Context, llm.ChatRequest) (llm.ChatResponse, error) {
	return llm.ChatResponse{}, nil
}
func (p *truncatedThenRecoversProvider) StreamChat(context.Context, llm.ChatRequest) (llm.StreamReader, error) {
	defer func() { p.calls++ }()
	switch p.calls {
	case 0:
		return &scriptedStream{events: []llm.StreamEvent{
			{Type: llm.EventMessageStart},
			{Type: llm.EventToolUseStart, ToolUseID: "w1", ToolName: "Write"},
			{Type: llm.EventToolUseInputDelta, TextDelta: truncatedInput},
			{Type: llm.EventToolUseStop},
			{Type: llm.EventMessageStop, StopReason: llm.StopReasonLength},
		}}, nil
	case 1:
		return &scriptedStream{events: []llm.StreamEvent{
			{Type: llm.EventMessageStart},
			{Type: llm.EventToolUseStart, ToolUseID: "w2", ToolName: "Write"},
			{Type: llm.EventToolUseInputDelta, TextDelta: `{"path":"/tmp/x.go","content":"small"}`},
			{Type: llm.EventToolUseStop},
			{Type: llm.EventMessageStop, StopReason: "end_turn"},
		}}, nil
	}
	return &scriptedStream{events: []llm.StreamEvent{
		{Type: llm.EventMessageStart},
		{Type: llm.EventTextDelta, TextDelta: "done"},
		{Type: llm.EventMessageStop, StopReason: "end_turn"},
	}}, nil
}

// twoInvocationProvider calls Glob twice, then answers in text.
type twoInvocationProvider struct{ calls int }

func (p *twoInvocationProvider) Name() string { return "two-invocations" }
func (p *twoInvocationProvider) Capabilities() inference.Capabilities {
	return inference.Capabilities{SupportsTools: true}
}
func (p *twoInvocationProvider) Chat(context.Context, llm.ChatRequest) (llm.ChatResponse, error) {
	return llm.ChatResponse{}, nil
}
func (p *twoInvocationProvider) StreamChat(context.Context, llm.ChatRequest) (llm.StreamReader, error) {
	defer func() { p.calls++ }()
	if p.calls < 2 {
		return &scriptedStream{events: []llm.StreamEvent{
			{Type: llm.EventMessageStart},
			{Type: llm.EventToolUseStart, ToolUseID: "g1", ToolName: "Glob"},
			{Type: llm.EventToolUseInputDelta, TextDelta: `{"pattern":"*.go"}`},
			{Type: llm.EventToolUseStop},
			{Type: llm.EventMessageStop, StopReason: "end_turn"},
		}}, nil
	}
	return &scriptedStream{events: []llm.StreamEvent{
		{Type: llm.EventMessageStart},
		{Type: llm.EventTextDelta, TextDelta: "done"},
		{Type: llm.EventMessageStop, StopReason: "end_turn"},
	}}, nil
}
