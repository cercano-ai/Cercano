package tools

import (
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/dispatch"
	"cercano/source/server/internal/inference"
	"context"
	"encoding/json"
	"fmt"
	"strings"
	"testing"
)

func TestBudgetRequestValidationAndSinglePending(t *testing.T) {
	valid := `{"progress":"useful elimination","reason":"verify result","dimensions":["iterations"]}`
	for _, raw := range []string{
		`{}`, `{"progress":"p","reason":"r","dimensions":["money"]}`,
		`{"progress":"p","reason":"r","dimensions":["iterations","iterations"]}`,
		`{"progress":"p","reason":"r","dimensions":["tokens"]}`,
		strings.Replace(valid, `"verify result"`, `" "`, 1),
		strings.Replace(valid, `"verify result"`, `"`+strings.Repeat("x", 1025)+`"`, 1),
		strings.Replace(valid, `"useful elimination"`, `"`+strings.Repeat("x", 2049)+`"`, 1),
		strings.TrimSuffix(valid, "}") + `,"approve":true}`,
		strings.TrimSuffix(valid, "}") + `,"task_id":"another-child"}`,
		strings.TrimSuffix(valid, "}") + `,"allowance":100}`,
		valid + ` {}`,
	} {
		t.Run(raw[:min(len(raw), 80)], func(t *testing.T) {
			tool := &budgetRequestTool{iterations: true}
			if _, err := tool.Execute(t.Context(), json.RawMessage(raw)); err == nil || tool.requested() {
				t.Fatalf("invalid request admitted: %v", err)
			}
		})
	}
	tool := &budgetRequestTool{iterations: true}
	if _, err := tool.Execute(t.Context(), json.RawMessage(valid)); err != nil {
		t.Fatal(err)
	}
	first := tool.pending
	if _, err := tool.Execute(t.Context(), json.RawMessage(valid)); err != nil || tool.pending != first {
		t.Fatal("duplicate replaced pending")
	}
	if tool.take() != first || tool.requested() {
		t.Fatal("pending not consumed exactly once")
	}
	ctx, cancel := context.WithCancel(t.Context())
	cancel()
	if _, err := tool.Execute(ctx, json.RawMessage(valid)); err == nil || tool.requested() {
		t.Fatal("cancelled request admitted")
	}
}

func TestBudgetRequestUnavailableWithoutHostScope(t *testing.T) {
	for _, nested := range []bool{false, true} {
		t.Run(fmt.Sprint(nested), func(t *testing.T) {
			p := &historyProbeProvider{early: true, answer: "Verified configuration in config.go:42."}
			svc := New(nil, nil, nil, nil)
			installTestFailureLog(t, svc)
			svc.SetRegistry(historyProbeRegistry())
			spec := dispatch.Spec{Mode: dispatch.Agentic, Task: "Trace configuration", Tools: []string{"Read", "Grep"}, MaxIterations: 10}
			ctx := t.Context()
			if nested {
				ctx = agenttools.WithDelegationScope(ctx, agenttools.DelegationScope{Registry: historyProbeRegistry()})
				spec.SubConversationID = "nested"
				spec.BudgetPause = func(context.Context, dispatch.BudgetPause) (dispatch.BudgetContinuation, error) {
					t.Fatal("unsupported task paused")
					return dispatch.BudgetContinuation{}, nil
				}
			}
			if _, err := svc.RunAgenticDispatch(ctx, spec, inference.Selection{Provider: p, IsCloud: true}, "test"); err != nil {
				t.Fatal(err)
			}
			for _, r := range p.requests {
				for _, tool := range r.Tools {
					if tool.Name == "budget_request" {
						t.Fatal("request capability escaped host scope")
					}
				}
			}
		})
	}
}
