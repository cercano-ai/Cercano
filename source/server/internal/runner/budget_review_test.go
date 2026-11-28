package runner

import (
	"context"
	"encoding/json"
	"testing"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/llm"
)

type reviewGateTool struct {
	name  string
	calls int
}

func (t *reviewGateTool) Name() string                    { return t.name }
func (*reviewGateTool) Description() string               { return "test tool" }
func (*reviewGateTool) Permission() agenttools.Permission { return agenttools.PermW }
func (*reviewGateTool) Schema() json.RawMessage           { return json.RawMessage(`{"type":"object"}`) }
func (t *reviewGateTool) Execute(context.Context, json.RawMessage) (*agenttools.Result, error) {
	t.calls++
	return &agenttools.Result{Text: "ok"}, nil
}

type reviewGateProvider struct {
	cancelProvider
	calls int
}

func (p *reviewGateProvider) StreamChat(context.Context, llm.ChatRequest) (llm.StreamReader, error) {
	p.calls++
	if p.calls != 1 {
		return &endTurnReader{}, nil
	}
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

func TestBudgetReviewPreauthorizationDoesNotBypassOrdinaryTools(t *testing.T) {
	p := &reviewGateProvider{}
	deps := buildDeps(p)
	deps.Perms = &fakePerms{store: agent.NewStaticPermissionStore(agent.ModeStrict)}
	ordinary := &reviewGateTool{name: "ordinary_write"}
	deps.Tools.Registry().Register(ordinary)
	review := &reviewGateTool{name: "budget_decide"}
	gates := 0
	_, err := New(deps).RunTurn(t.Context(), Request{ConversationID: "parent", Input: "review", WorkDir: t.TempDir(), BudgetReview: &BudgetReview{Tool: review, Instructions: "Review only."}}, noopSink{}, func(_ context.Context, _, name string, _ json.RawMessage, _ llm.Permission, _ bool) (bool, error) {
		gates++
		if name != "ordinary_write" {
			t.Errorf("budget decision prompted: %s", name)
		}
		return false, nil
	}, nil)
	if err != nil {
		t.Fatal(err)
	}
	if review.calls != 1 || ordinary.calls != 0 || gates != 1 {
		t.Fatalf("review=%d ordinary=%d gates=%d", review.calls, ordinary.calls, gates)
	}
	if _, ok := deps.Tools.Registry().Get("budget_decide"); ok {
		t.Fatal("review capability leaked into shared registry")
	}
	if deps.Perms.Store().Mode() != agent.ModeStrict {
		t.Fatal("permission mode changed")
	}
}
