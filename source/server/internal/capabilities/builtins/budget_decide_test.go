package builtins

import (
	"context"
	"encoding/json"
	"strings"
	"testing"

	"cercano/source/server/internal/capabilities"
)

func TestBudgetList_Registered(t *testing.T) {
	reg := capabilities.NewRegistry(capabilities.Services{})
	Register(reg)
	list, ok := reg.Get("budget_list")
	if !ok {
		t.Fatal("budget_list missing from native registry")
	}
	if list.Surfaces() != capabilities.SurfaceAgent || list.Tier() != capabilities.TierR {
		t.Fatal("budget_list must be agent-only and read-only")
	}
}

func TestBudgetToolSchemas(t *testing.T) {
	for _, tc := range []struct {
		cap   capabilities.Capability
		types map[string]string
	}{
		{BudgetList(), map[string]string{}},
		{BudgetDecide(), map[string]string{"task_id": "string", "request_id": "string", "approve": "boolean", "reason": "string"}},
	} {
		t.Run(tc.cap.Name(), func(t *testing.T) {
			var schema struct {
				Type       string
				Properties map[string]struct{ Type string }
				Required   []string
				Additional *bool `json:"additionalProperties"`
			}
			if err := json.Unmarshal(tc.cap.Schema(), &schema); err != nil {
				t.Fatal(err)
			}
			if schema.Type != "object" || schema.Properties == nil || schema.Required == nil || schema.Additional == nil || *schema.Additional {
				t.Fatalf("not a closed object schema: %s", tc.cap.Schema())
			}
			if len(schema.Properties) != len(tc.types) || len(schema.Required) != len(tc.types) {
				t.Fatalf("unexpected properties or required fields: %s", tc.cap.Schema())
			}
			for _, name := range schema.Required {
				if want := tc.types[name]; want == "" || schema.Properties[name].Type != want {
					t.Fatalf("unexpected required property %q: %s", name, tc.cap.Schema())
				}
				delete(tc.types, name)
			}
		})
	}
}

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

func TestBudgetList_ReadOnlyAndScoped(t *testing.T) {
	f := &fakeBudgetDecisions{pending: []capabilities.PendingBudgetRequest{{
		TaskID: "task_1", RequestID: "budget_1", Tokens: true, Evidence: "partial work retained",
	}}}
	svc := capabilities.Services{Tasks: budgetOnlyTasks{decisions: f}}
	list := BudgetList()
	call := func(parent, args string) (*capabilities.Result, error) {
		return list.Execute(t.Context(), &capabilities.Call{ConversationID: parent, Args: json.RawMessage(args), Svc: svc})
	}
	for _, args := range []string{`{}`, "{ \n }"} {
		res, err := call("parent", args)
		if err != nil {
			t.Fatal(err)
		}
		for _, marker := range []string{`"task_id":"task_1"`, `"request_id":"budget_1"`, "Untrusted child budget evidence", "partial work retained"} {
			if !strings.Contains(res.Text, marker) {
				t.Fatalf("listing missing %q: %s", marker, res.Text)
			}
		}
	}
	res, err := call("other", `{}`)
	if err != nil || !strings.Contains(res.Text, "No pending budget requests") {
		t.Fatalf("foreign call did not return a clean empty result: %v, %v", res, err)
	}
	if _, err := call("", `{}`); err == nil {
		t.Fatal("missing trusted binding accepted")
	}
	for _, args := range []string{`{"conversation_id":"parent"}`, `{"approve":true}`, `null`, `[]`, `{} {}`} {
		if _, err := call("parent", args); err == nil {
			t.Fatalf("accepted non-empty-object input: %s", args)
		}
	}
	if len(f.decided) != 0 {
		t.Fatal("listing must not decide")
	}
}

func TestBudgetDecide_ListOnEmptyCall(t *testing.T) {
	f := &fakeBudgetDecisions{pending: []capabilities.PendingBudgetRequest{{
		TaskID: "task_1", RequestID: "budget_1", Iterations: true, Tokens: true, Evidence: "partial work retained",
	}}}
	res, err := budgetDecideCall("parent", `{}`, f)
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
