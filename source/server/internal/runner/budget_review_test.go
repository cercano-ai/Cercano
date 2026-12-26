package runner

import (
	"context"
	"encoding/json"
	"strings"
	"testing"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/llm"
)

type reviewGateTool struct {
	name string
	tier agenttools.Permission
}

func (t *reviewGateTool) Name() string                    { return t.name }
func (*reviewGateTool) Description() string               { return "test tool" }
func (t *reviewGateTool) Permission() agenttools.Permission {
	if t.tier == agenttools.PermR {
		return agenttools.PermR
	}
	return agenttools.PermW
}
func (*reviewGateTool) Schema() json.RawMessage { return json.RawMessage(`{"type":"object"}`) }
func (*reviewGateTool) Execute(context.Context, json.RawMessage) (*agenttools.Result, error) {
	return &agenttools.Result{Text: "ok"}, nil
}

type reviewGateProvider struct {
	cancelProvider
	calls  int
	system string
}

func (p *reviewGateProvider) StreamChat(_ context.Context, req llm.ChatRequest) (llm.StreamReader, error) {
	p.calls++
	if p.calls != 1 {
		return &endTurnReader{}, nil
	}
	p.system = req.System
	return &reviewGateStream{events: []llm.StreamEvent{
		{Type: llm.EventMessageStart},
		{Type: llm.EventToolUseStart, ToolUseID: "decision", ToolName: "budget_decide"},
		{Type: llm.EventToolUseInputDelta, TextDelta: "{}"}, {Type: llm.EventToolUseStop},
		{Type: llm.EventToolUseStart, ToolUseID: "write", ToolName: "ordinary_write"},
		{Type: llm.EventToolUseInputDelta, TextDelta: "{}"}, {Type: llm.EventToolUseStop},
		{Type: llm.EventMessageStop, StopReason: "tool_use"},
	}}, nil
}

type reviewGateStream struct{ events []llm.StreamEvent }

func (s *reviewGateStream) Next() (llm.StreamEvent, bool, error) {
	if len(s.events) == 0 {
		return llm.StreamEvent{}, false, nil
	}
	e := s.events[0]
	s.events = s.events[1:]
	return e, true, nil
}
func (*reviewGateStream) Close() error { return nil }

// Under the unified standing budget_decide capability, a review turn is an
// ordinary turn plus system-prompt instructions. The review request must not
// alter permission gating: the standing read-tier decision tool executes
// unprompted, an ordinary write tool still gates in strict mode, and the
// shared registry is untouched (no per-turn tool minting or preauthorization).
func TestBudgetReviewTurnKeepsOrdinaryGates(t *testing.T) {
	p := &reviewGateProvider{}
	deps := buildDeps(p)
	deps.Perms = &fakePerms{store: agent.NewStaticPermissionStore(agent.ModeStrict)}
	ordinary := &reviewGateTool{name: "ordinary_write"}
	deps.Tools.Registry().Register(ordinary)
	standing := &reviewGateTool{name: "budget_decide", tier: agenttools.PermR}
	if err := deps.Tools.Registry().Register(standing); err != nil {
		t.Fatal(err)
	}
	gates := 0
	_, err := New(deps).RunTurn(t.Context(), Request{ConversationID: "parent", Input: "review", WorkDir: t.TempDir(), BudgetReview: &BudgetReview{Instructions: "Review only."}}, noopSink{}, func(_ context.Context, _, name string, _ json.RawMessage, _ llm.Permission, _ bool) (bool, error) {
		gates++
		if name != "ordinary_write" {
			t.Errorf("read-tier decision tool prompted: %s", name)
		}
		return false, nil
	}, nil)
	if err != nil {
		t.Fatal(err)
	}
	if gates != 1 {
		t.Fatalf("gates=%d", gates)
	}
	if !strings.Contains(p.system, "Review only.") {
		t.Fatal("review instructions missing from the system prompt")
	}
	if _, ok := deps.Tools.Registry().Get("budget_decide"); !ok {
		t.Fatal("standing tool dropped from the shared registry")
	}
	if deps.Perms.Store().Mode() != agent.ModeStrict {
		t.Fatal("permission mode changed")
	}
}
