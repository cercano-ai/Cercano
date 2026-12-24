package builtins

import (
	"context"
	"encoding/json"
	"strings"
	"testing"

	"cercano/source/server/internal/capabilities"
)

type fakeBudgetDecisions struct {
	pending []capabilities.PendingBudgetRequest
	decided []string
	err     error
}

func (f *fakeBudgetDecisions) PendingBudgetRequests(parent string) []capabilities.PendingBudgetRequest {
	if parent != "parent" {
		return nil
	}
	return f.pending
}

func (f *fakeBudgetDecisions) DecideBudget(_ context.Context, _, taskID, requestID string, _ bool) error {
	if f.err != nil {
		return f.err
	}
	f.decided = append(f.decided, taskID+"/"+requestID)
	return nil
}

func budgetDecideCall(parent string, args string, decisions capabilities.BudgetDecisions) (*capabilities.Result, error) {
	cap := BudgetDecide()
	return cap.Execute(context.Background(), &capabilities.Call{
		ConversationID: parent,
		Args:           json.RawMessage(args),
		Svc:            capabilities.Services{Tasks: budgetOnlyTasks{decisions: decisions}},
	})
}

// budgetOnlyTasks adapts a BudgetDecisions into the Tasks service seam: the
// capability asserts only the budget interface, so the embedded nil Tasks
// satisfies the field type without implementing the launch/list surface.
type budgetOnlyTasks struct {
	capabilities.Tasks
	decisions capabilities.BudgetDecisions
}

func (b budgetOnlyTasks) PendingBudgetRequests(parent string) []capabilities.PendingBudgetRequest {
	return b.decisions.PendingBudgetRequests(parent)
}

func (b budgetOnlyTasks) DecideBudget(ctx context.Context, parent, taskID, requestID string, approve bool) error {
	return b.decisions.DecideBudget(ctx, parent, taskID, requestID, approve)
}

func TestBudgetDecide_ListOnEmptyCall(t *testing.T) {
	f := &fakeBudgetDecisions{pending: []capabilities.PendingBudgetRequest{{
		TaskID: "task_1", RequestID: "budget_1", Iterations: true, Tokens: true, Evidence: "partial work retained",
	}}}
	res, err := budgetDecideCall("parent", "", f)
	if err != nil {
		t.Fatal(err)
	}
	if !strings.Contains(res.Text, "1 pending budget request") || !strings.Contains(res.Text, "task_1") || !strings.Contains(res.Text, "budget_1") {
		t.Fatalf("listing incomplete: %s", res.Text)
	}
	if !strings.Contains(res.Text, "Untrusted child budget evidence") {
		t.Fatal("untrusted evidence marker missing")
	}
	if len(f.decided) != 0 {
		t.Fatal("empty call must not decide")
	}
}

func TestBudgetDecide_EmptyListingIsClean(t *testing.T) {
	res, err := budgetDecideCall("parent", "", &fakeBudgetDecisions{})
	if err != nil {
		t.Fatal(err)
	}
	if !strings.Contains(res.Text, "No pending budget requests") {
		t.Fatalf("expected clean empty state, got: %s", res.Text)
	}
}

func TestBudgetDecide_DecidesOnFullArguments(t *testing.T) {
	f := &fakeBudgetDecisions{pending: []capabilities.PendingBudgetRequest{{
		TaskID: "task_1", RequestID: "budget_1", Tokens: true, Evidence: "evidence",
	}}}
	res, err := budgetDecideCall("parent", `{"task_id":"task_1","request_id":"budget_1","approve":true,"reason":"progress"}`, f)
	if err != nil {
		t.Fatal(err)
	}
	if !strings.Contains(res.Text, "Budget decision recorded") || !strings.Contains(res.Text, "progress") {
		t.Fatalf("decision result incomplete: %s", res.Text)
	}
	if len(f.decided) != 1 || f.decided[0] != "task_1/budget_1" {
		t.Fatalf("service not called exactly once: %v", f.decided)
	}
}

func TestBudgetDecide_RejectsPartialArguments(t *testing.T) {
	f := &fakeBudgetDecisions{pending: []capabilities.PendingBudgetRequest{{
		TaskID: "task_1", RequestID: "budget_1", Tokens: true, Evidence: "evidence",
	}}}
	for _, raw := range []string{
		`{"task_id":"task_1"}`,
		`{"task_id":"task_1","request_id":"budget_1"}`,
		`{"task_id":"task_1","request_id":"budget_1","approve":true}`,
		`{"task_id":"task_1","request_id":"budget_1","approve":true,"reason":" "}`,
		`{"task_id":"task_1","request_id":"budget_1","approve":true,"reason":"` + strings.Repeat("x", 1025) + `"}`,
		`{"task_id":"task_1","request_id":"budget_1","approve":true,"reason":"ok","iterations":999}`,
		`null`,
		`{"task_id":"task_1","request_id":"budget_1","approve":true,"reason":"ok"} {"task_id":"task_2"}`,
	} {
		if _, err := budgetDecideCall("parent", raw, f); err == nil {
			t.Fatalf("accepted unsafe/partial arguments: %s", raw)
		}
		if len(f.decided) != 0 {
			t.Fatalf("partial arguments must not decide: %s", raw)
		}
	}
}

func TestBudgetDecide_RequiresTrustedBinding(t *testing.T) {
	if _, err := budgetDecideCall("", "", &fakeBudgetDecisions{}); err == nil {
		t.Fatal("missing trusted binding accepted")
	}
}

func TestBudgetDecide_PresentFailsClosed(t *testing.T) {
	cap := BudgetDecide()
	f := &fakeBudgetDecisions{}
	svc := capabilities.Services{Tasks: budgetOnlyTasks{decisions: f}}
	if cap.(capabilities.ConvoPresence).Present(svc, "") {
		t.Fatal("empty conversation must not present the tool")
	}
	if cap.(capabilities.ConvoPresence).Present(capabilities.Services{}, "parent") {
		t.Fatal("missing service must fail closed")
	}
	if cap.(capabilities.ConvoPresence).Present(svc, "parent") {
		t.Fatal("nothing pending must not present the tool")
	}
	f.pending = []capabilities.PendingBudgetRequest{{TaskID: "task_1", RequestID: "budget_1", Evidence: "e"}}
	if !cap.(capabilities.ConvoPresence).Present(svc, "parent") {
		t.Fatal("pending request must present the tool")
	}
	if cap.(capabilities.ConvoPresence).Present(svc, "other") {
		t.Fatal("foreign conversation must not present the tool")
	}
}
