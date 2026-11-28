package agent

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"strings"
	"sync/atomic"
	"testing"

	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
)

type continuationProvider struct{ mockProvider }

func (p *continuationProvider) StreamChat(ctx context.Context, req llm.ChatRequest) (llm.StreamReader, error) {
	p.reqs = append(p.reqs, req)
	if p.calls >= len(p.scripts) {
		return nil, fmt.Errorf("unexpected provider request")
	}
	events := blocksToEvents(p.scripts[p.calls])
	p.calls++
	events[len(events)-1].InputTokens = 7
	events[len(events)-1].OutputTokens = 3
	return &scriptedStream{events: events}, nil
}
func continuationCall(id, name string) llm.Block {
	return llm.Block{Type: llm.BlockToolUse, ToolUseID: id, ToolName: name, ToolInput: json.RawMessage(`{}`)}
}
func continuationProv(scripts ...[]llm.Block) *continuationProvider {
	return &continuationProvider{mockProvider{scripts: scripts, caps: inference.Capabilities{SupportsTools: true}}}
}

type continuationTool struct {
	name  string
	tier  agenttools.Permission
	calls atomic.Int32
	run   func()
}

func (t *continuationTool) Name() string                      { return t.name }
func (*continuationTool) Description() string                 { return "test" }
func (t *continuationTool) Permission() agenttools.Permission { return t.tier }
func (*continuationTool) Schema() json.RawMessage             { return json.RawMessage(`{"type":"object"}`) }
func (*continuationTool) Origin() agenttools.Origin           { return agenttools.OriginBuiltin }
func (t *continuationTool) Execute(context.Context, json.RawMessage) (*agenttools.Result, error) {
	t.calls.Add(1)
	if t.run != nil {
		t.run()
	}
	return agenttools.NewTextResult("ok"), nil
}

func TestContinuationIterationMultiple(t *testing.T) {
	tool := &continuationTool{name: "read", tier: agenttools.PermR}
	reg := agenttools.NewRegistry()
	reg.Register(tool)
	p := continuationProv([]llm.Block{continuationCall("1", "read")}, []llm.Block{continuationCall("2", "read")}, []llm.Block{{Type: llm.BlockText, Text: "done"}})
	in := ToolLoopInput{Provider: p, Registry: reg, Permissions: NewStaticPermissionStore(ModeBypass), UserInput: "once", Resumable: true, MaxIterations: 1, TokenBudget: 100}
	for limit := 1; limit <= 3; limit++ {
		in.MaxIterations = limit
		result, err := RunToolLoop(t.Context(), in)
		if err != nil {
			t.Fatal(err)
		}
		if result.Iterations != limit || result.CumulativeTokens.Spent != limit*10 || result.CumulativeInputTokens != limit*7 || result.CumulativeOutputTokens != limit*3 {
			t.Fatalf("accounting: %+v", result)
		}
		if limit < 3 {
			if result.Pause == nil || result.Pause.Reason != "iterations" || result.Termination != "budget_pause" || p.calls != limit {
				t.Fatalf("pause: %+v", result)
			}
			in.Resume = persistedCheckpoint(t, result.Pause)
			// Returned history is not the checkpoint storage.
			result.History[0].Blocks[0].Text = "mutated"
		} else if result.Pause != nil || result.FinalText != "done" || tool.calls.Load() != 2 {
			t.Fatalf("final: %+v", result)
		}
	}
	last := p.reqs[len(p.reqs)-1].Messages
	users := 0
	for _, m := range last {
		for _, b := range m.Blocks {
			if b.Text == "once" {
				users++
			}
			if b.Text == "mutated" {
				t.Fatal("checkpoint aliased returned history")
			}
		}
	}
	if users != 1 {
		t.Fatalf("prompt copies: %d", users)
	}
}

func TestContinuationTokenPendingPermission(t *testing.T) {
	for _, deny := range []bool{false, true} {
		t.Run(fmt.Sprint(deny), func(t *testing.T) {
			tool := &continuationTool{name: "write", tier: agenttools.PermW}
			reg := agenttools.NewRegistry()
			reg.Register(tool)
			p := continuationProv([]llm.Block{continuationCall("1", "write")}, []llm.Block{{Type: llm.BlockText, Text: "done"}})
			in := ToolLoopInput{Provider: p, Registry: reg, Permissions: NewStaticPermissionStore(ModeBypass), UserInput: "once", Resumable: true, MaxIterations: 4, TokenBudget: 10}
			if deny {
				in.Profile = Profile{Name: "read-only", AllowedTiers: map[llm.Permission]bool{llm.PermR: true}}
			}
			r, err := RunToolLoop(t.Context(), in)
			if err != nil || r.Pause == nil || r.Pause.pending == nil || r.CumulativeTokens.Spent != 10 || tool.calls.Load() != 0 {
				t.Fatalf("crossing: %+v %v", r, err)
			}
			// Without an approved absolute ceiling increase no work is admitted.
			in.Resume = persistedCheckpoint(t, r.Pause)
			unchanged, err := RunToolLoop(t.Context(), in)
			if err != nil || unchanged.Pause == nil || p.calls != 1 {
				t.Fatalf("unchanged: %+v %v", unchanged, err)
			}
			in.Resume = persistedCheckpoint(t, unchanged.Pause)
			in.TokenBudget = 30
			r, err = RunToolLoop(t.Context(), in)
			want := int32(1)
			if deny {
				want = 0
			}
			if err != nil || r.FinalText != "done" || r.Iterations != 2 || r.CumulativeTokens.Spent != 20 || tool.calls.Load() != want || p.calls != 2 {
				t.Fatalf("resumed: %+v %v executions=%d", r, err, tool.calls.Load())
			}
		})
	}
}

func TestContinuationEarlyParallelDrain(t *testing.T) {
	var requested atomic.Bool
	started := make(chan struct{}, 2)
	release := make(chan struct{})
	read := &continuationTool{name: "read", tier: agenttools.PermR, run: func() { started <- struct{}{}; <-release }}
	write := &continuationTool{name: "write", tier: agenttools.PermW}
	reg := agenttools.NewRegistry()
	reg.Register(read)
	reg.Register(write)
	p := continuationProv([]llm.Block{continuationCall("1", "read"), continuationCall("2", "read"), continuationCall("3", "write")}, []llm.Block{{Type: llm.BlockText, Text: "done"}})
	in := ToolLoopInput{Provider: p, Registry: reg, Permissions: NewStaticPermissionStore(ModeBypass), UserInput: "once", Resumable: true, MaxIterations: 4, PauseRequested: requested.Load}
	// Both reads must be admitted concurrently. Request while they are in flight.
	go func() { <-started; <-started; requested.Store(true); close(release) }()
	r, err := RunToolLoop(t.Context(), in)
	if err != nil || r.Pause == nil || r.Pause.Reason != "requested" || read.calls.Load() != 2 || write.calls.Load() != 0 || p.calls != 1 || len(r.Pause.pending.results) != 2 {
		t.Fatalf("drain: %+v %v", r, err)
	}
	in.Resume = persistedCheckpoint(t, r.Pause)
	requested.Store(false)
	r, err = RunToolLoop(t.Context(), in)
	if err != nil || r.FinalText != "done" || read.calls.Load() != 2 || write.calls.Load() != 1 || r.ToolCallCount != 3 || p.calls != 2 {
		t.Fatalf("resume: %+v %v reads=%d writes=%d", r, err, read.calls.Load(), write.calls.Load())
	}
	results := map[string]int{}
	for _, message := range r.History {
		for _, block := range message.Blocks {
			if block.Type == llm.BlockToolResult {
				results[block.ToolUseRef]++
			}
		}
	}
	for _, id := range []string{"1", "2", "3"} {
		if results[id] != 1 {
			t.Fatalf("completed result %s appended %d times", id, results[id])
		}
	}
}

func TestContinuationReattachesPermissionGate(t *testing.T) {
	for _, allow := range []bool{false, true} {
		t.Run(fmt.Sprint(allow), func(t *testing.T) {
			tool := &continuationTool{name: "write", tier: agenttools.PermW}
			reg := agenttools.NewRegistry()
			reg.Register(tool)
			p := continuationProv([]llm.Block{continuationCall("1", "write")}, []llm.Block{{Type: llm.BlockText, Text: "done"}})
			in := ToolLoopInput{Provider: p, Registry: reg, Permissions: NewStaticPermissionStore(ModeBypass), UserInput: "once", Resumable: true, MaxIterations: 1, TokenBudget: 10}
			r, err := RunToolLoop(t.Context(), in)
			if err != nil || r.Pause == nil {
				t.Fatalf("pause: %+v %v", r, err)
			}
			in.Resume = persistedCheckpoint(t, r.Pause)
			in.TokenBudget = 30
			in.Permissions = NewStaticPermissionStore(ModeStrict)
			gates := 0
			in.PermissionRequester = func(context.Context, string, string, json.RawMessage, llm.Permission, bool) (bool, error) {
				gates++
				return allow, nil
			}
			r, err = RunToolLoop(t.Context(), in)
			want := int32(0)
			if allow {
				want = 1
			}
			if !allow {
				if err != nil || gates != 1 || tool.calls.Load() != 0 || p.calls != 1 || r.Pause != nil {
					t.Fatalf("denial boundary: %+v %v", r, err)
				}
				return
			}
			// Completing pending work requires no new iteration. Pause BEFORE degradation.
			if err != nil || gates != 1 || tool.calls.Load() != want || p.calls != 1 || r.Pause == nil || r.Pause.Reason != "iterations" {
				t.Fatalf("gates=%d calls=%d result=%+v err=%v", gates, tool.calls.Load(), r, err)
			}
			in.Resume = persistedCheckpoint(t, r.Pause)
			in.MaxIterations = 2
			r, err = RunToolLoop(t.Context(), in)
			if err != nil || r.FinalText != "done" || gates != 1 || tool.calls.Load() != want {
				t.Fatalf("replay: %+v %v", r, err)
			}
		})
	}
}

func TestContinuationExactTranscript(t *testing.T) {
	call := continuationCall("1", "read")
	call.ToolInput = json.RawMessage(`{ "x": 1 }`)
	call.ProviderExtras = map[string]any{"opaque": map[string]any{"data": []any{"preserve"}}}
	original := &LoopCheckpoint{history: []llm.Message{{Role: llm.RoleAssistant, Blocks: []llm.Block{call}}}, pending: &loopPending{response: llm.ChatResponse{Blocks: []llm.Block{call}}, calls: []llm.Block{call}}}
	cloned := original.clone()
	call.ProviderExtras["opaque"].(map[string]any)["data"].([]any)[0] = "changed"
	call.ToolInput[0] = '['
	for _, got := range []llm.Block{cloned.history[0].Blocks[0], cloned.pending.response.Blocks[0], cloned.pending.calls[0]} {
		if string(got.ToolInput) != `{ "x": 1 }` || got.ProviderExtras["opaque"].(map[string]any)["data"].([]any)[0] != "preserve" {
			t.Fatalf("transcript changed: %+v", got)
		}
	}
}

// errorUsageStream models a failed read carrying the last normalized snapshot.
type errorUsageStream struct{}

func (*errorUsageStream) Next() (llm.StreamEvent, bool, error) {
	return llm.StreamEvent{Usage: llm.TokenUsage{Input: llm.ReportedTokens(7), Output: llm.ReportedTokens(3)}}, false, errContinuationStream
}
func (*errorUsageStream) Close() error { return nil }

var errContinuationStream = errors.New("interrupted stream")

type errorUsageProvider struct{ *continuationProvider }

func (p *errorUsageProvider) StreamChat(ctx context.Context, req llm.ChatRequest) (llm.StreamReader, error) {
	if p.calls == 1 {
		p.calls++
		return &errorUsageStream{}, nil
	}
	return p.continuationProvider.StreamChat(ctx, req)
}
func TestContinuationInterruptedUsage(t *testing.T) {
	reg := agenttools.NewRegistry()
	reg.Register(&continuationTool{name: "read", tier: agenttools.PermR})
	p := &errorUsageProvider{continuationProv([]llm.Block{continuationCall("1", "read")})}
	r, err := RunToolLoop(t.Context(), ToolLoopInput{Provider: p, Registry: reg, UserInput: "once", Resumable: true, MaxIterations: 4, TokenBudget: 20})
	if !errors.Is(err, errContinuationStream) || r.Termination != "execution_failure" || r.Pause != nil || r.CumulativeTokens.Spent != 20 || r.CumulativeInputTokens != 14 || r.CumulativeOutputTokens != 6 {
		t.Fatalf("spent=%d input=%d output=%d termination=%s pause=%t err=%v", r.CumulativeTokens.Spent, r.CumulativeInputTokens, r.CumulativeOutputTokens, r.Termination, r.Pause != nil, err)
	}
}

type servingWindowProvider struct{ *continuationProvider }

func (p *servingWindowProvider) StreamChat(ctx context.Context, req llm.ChatRequest) (llm.StreamReader, error) {
	rdr, err := p.continuationProvider.StreamChat(ctx, req)
	if err == nil {
		rdr.(*scriptedStream).events[0].Route = &llm.ServingRoute{ContextWindow: 32000, ContextWindowKnown: true}
	}
	return rdr, err
}

type largeContinuationTool struct{ continuationTool }

func (t *largeContinuationTool) Execute(context.Context, json.RawMessage) (*agenttools.Result, error) {
	t.calls.Add(1)
	return agenttools.NewTextResult(strings.Repeat("x", 100000)), nil
}
func TestContinuationServingWindow(t *testing.T) {
	run := func(paused bool) string {
		tool := &largeContinuationTool{continuationTool: continuationTool{name: "read", tier: agenttools.PermR}}
		reg := agenttools.NewRegistry()
		reg.Register(tool)
		p := &servingWindowProvider{continuationProv([]llm.Block{continuationCall("1", "read")}, []llm.Block{{Type: llm.BlockText, Text: "done"}})}
		in := ToolLoopInput{Provider: p, Registry: reg, UserInput: "once", Resumable: true, MaxIterations: 4, TokenBudget: 30, ContextWindow: 200000, ContextWindowKnown: true}
		if paused {
			in.TokenBudget = 10
		}
		r, err := RunToolLoop(t.Context(), in)
		if paused {
			if err != nil || r.Pause == nil {
				t.Fatalf("pause: %v %+v", err, r)
			}
			in.Resume = persistedCheckpoint(t, r.Pause)
			in.TokenBudget = 30
			r, err = RunToolLoop(t.Context(), in)
		}
		if err != nil || r.FinalText != "done" || tool.calls.Load() != 1 || p.calls != 2 {
			t.Fatalf("completion: %v %+v", err, r)
		}
		for _, m := range r.History {
			for _, b := range m.Blocks {
				if b.Type == llm.BlockToolResult {
					return b.Content
				}
			}
		}
		t.Fatal("missing tool result")
		return ""
	}
	uninterrupted, resumed := run(false), run(true)
	if uninterrupted != resumed {
		t.Fatalf("serving-window cap differs: uninterrupted=%d resumed=%d bytes", len(uninterrupted), len(resumed))
	}
}

func TestContinuationCancellationWinsPause(t *testing.T) {
	t.Run("before_entry", func(t *testing.T) {
		ctx, cancel := context.WithCancel(t.Context())
		cancel()
		p := continuationProv()
		r, err := RunToolLoop(ctx, ToolLoopInput{Provider: p, Registry: agenttools.NewRegistry(), Resumable: true, PauseRequested: func() bool { return true }})
		if !errors.Is(err, context.Canceled) || r.Pause != nil || r.Termination != "cancellation" || p.calls != 0 {
			t.Fatalf("termination=%s pause=%t requests=%d err=%v", r.Termination, r.Pause != nil, p.calls, err)
		}
	})
	t.Run("parallel_drain", func(t *testing.T) {
		ctx, cancel := context.WithCancel(t.Context())
		defer cancel()
		var requested atomic.Bool
		started := make(chan struct{}, 2)
		release := make(chan struct{})
		read := &continuationTool{name: "read", tier: agenttools.PermR, run: func() { started <- struct{}{}; <-release }}
		write := &continuationTool{name: "write", tier: agenttools.PermW}
		reg := agenttools.NewRegistry()
		reg.Register(read)
		reg.Register(write)
		p := continuationProv([]llm.Block{continuationCall("1", "read"), continuationCall("2", "read"), continuationCall("3", "write")})
		go func() { <-started; <-started; requested.Store(true); cancel(); close(release) }()
		var persisted int
		r, err := RunToolLoop(ctx, ToolLoopInput{Provider: p, Registry: reg, Resumable: true, MaxIterations: 4, PauseRequested: requested.Load, OnTurnComplete: func(m llm.Message) {
			for _, b := range m.Blocks {
				if b.Type == llm.BlockToolResult {
					persisted++
				}
			}
		}})
		results := 0
		for _, m := range r.History {
			for _, b := range m.Blocks {
				if b.Type == llm.BlockToolResult {
					results++
				}
			}
		}
		if !errors.Is(err, context.Canceled) || r.Pause != nil || r.Termination != "cancellation" || read.calls.Load() != 2 || write.calls.Load() != 0 || p.calls != 1 || r.CumulativeTokens.Spent != 10 || results != 2 || persisted != 2 {
			t.Fatalf("termination=%s pause=%t reads=%d writes=%d requests=%d spent=%d results=%d persisted=%d err=%v", r.Termination, r.Pause != nil, read.calls.Load(), write.calls.Load(), p.calls, r.CumulativeTokens.Spent, results, persisted, err)
		}
	})
}
