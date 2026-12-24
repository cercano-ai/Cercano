package server

import (
	"context"
	"encoding/json"
	"reflect"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/runner"
	"cercano/source/server/internal/taskrun"
	"cercano/source/server/pkg/config"
)

type recoveryRead struct{ calls *atomic.Int32 }

func (r recoveryRead) Name() string                      { return "Read" }
func (r recoveryRead) Description() string               { return "deterministic read" }
func (r recoveryRead) Permission() agenttools.Permission { return agenttools.PermR }
func (r recoveryRead) Schema() json.RawMessage {
	return json.RawMessage(`{"type":"object","properties":{}}`)
}
func (r recoveryRead) Execute(context.Context, json.RawMessage) (*agenttools.Result, error) {
	r.calls.Add(1)
	return agenttools.NewTextResult("retained evidence"), nil
}

// Startup discovery must be exercised through Server.EnableBudgetReviews, not
// by calling Manager.RecoverBudgetPauses from the test. All stores/providers are
// temporary/local; this is not a live process restart test.
func TestBudgetReviewServerRecoveryDiscovery(t *testing.T) {
	ctx, cancel := context.WithTimeout(t.Context(), 10*time.Second)
	defer cancel()
	path := t.TempDir() + "/recovery.db"
	var reads atomic.Int32
	provider := &scriptedProvider{caps: inference.Capabilities{SupportsTools: true}, scripts: [][]llm.Block{
		{{Type: llm.BlockToolUse, ToolUseID: "read-once", ToolName: "Read", ToolInput: json.RawMessage(`{}`)}},
		{{Type: llm.BlockText, Text: "finished after recovery"}},
	}}
	setup := func() (*Server, conversation.Store) {
		s, store := newServerWithStore(t, path)
		reg := agenttools.NewRegistry()
		reg.MustRegister(recoveryRead{&reads})
		s.SetToolRegistry(reg)
		eng := dispatch.NewEngine(func() inference.Tiers { return inference.Tiers{Cloud: provider, Open: provider} }, nil)
		eng.SetModelFor(func(bool, config.Tier) string { return "test-model" })
		eng.SetTaskAssignment(func(config.Task) config.TaskAssignment {
			return config.TaskAssignment{Quality: config.CostEconomy, Destination: config.DestinationPrimary}
		})
		eng.SetDelegationConfig(func() config.DelegationConfig {
			return config.DelegationConfig{Global: config.DelegationBudget{MaxIterations: 1, TokenBudget: 1000}}
		})
		s.SetDispatchEngine(eng)
		s.taskWakeCtx, s.taskWakeCancel = context.WithCancel(ctx)
		t.Cleanup(s.closeTaskManager)
		return s, store
	}
	first, store := setup()
	if err := store.EnsureConversation(ctx, "owner", "", "fixture"); err != nil {
		t.Fatal(err)
	}
	// Keep the launching parent busy so no asynchronous review can race shutdown.
	_, _, releaseFirst := first.beginTurn(ctx, "owner")
	if err := first.EnableBudgetReviews(); err != nil {
		t.Fatal(err)
	}
	accepted, err := first.taskManager.Launch(ctx, dispatch.Spec{Mode: dispatch.Agentic, ConversationID: "owner", Task: "read evidence", Tools: []string{"Read"}})
	if err != nil {
		t.Fatal(err)
	}
	for !first.taskManager.PendingBudgetReviews("owner") {
		select {
		case <-ctx.Done():
			task, _ := store.(conversation.TaskStore).GetTask(context.Background(), "owner", accepted.ID)
			t.Fatalf("%v: task=%+v result=%s", ctx.Err(), task, task.ResultJSON)
		case <-time.After(time.Millisecond):
		}
	}
	if reads.Load() != 1 {
		t.Fatalf("reads before recovery=%d", reads.Load())
	}
	// Join the server's wake workers as well as the manager before closing the
	// database. Cancelling alone leaves completion lookups racing the reopen.
	if err := first.closeTaskManagerContext(ctx); err != nil {
		t.Fatal(err)
	}
	releaseFirst()
	if err := store.Close(); err != nil {
		t.Fatal(err)
	}

	second, reopened := setup()
	_, _, releaseSecond := second.beginTurn(ctx, "owner")
	defer releaseSecond()
	var reviews atomic.Int32
	second.inProcessRunner = completionProbeRunner{run: func(ctx context.Context, req runner.Request, _ runner.PermissionRequester) (runner.Result, error) {
		if req.BudgetReview != nil {
			reviews.Add(1)
			// The fixture stands in for the model deciding through the
			// standing capability: the host re-binds the reviewer for the
			// trusted parent and records the decision.
			reviewer, bindErr := second.taskManager.BindBudgetReviewer("owner")
			if bindErr != nil {
				return runner.Result{}, bindErr
			}
			if err := reviewer.Decide(ctx, accepted.ID, "budget_1", true); err != nil {
				return runner.Result{}, err
			}
		}
		return runner.Result{Model: "fixture"}, nil
	}}
	if err := second.EnableBudgetReviews(); err != nil {
		t.Fatal(err)
	}
	if !second.taskManager.PendingBudgetReviews("owner") {
		t.Fatal("server startup did not discover durable pause")
	}
	before, err := reopened.(conversation.TaskStore).GetTask(ctx, "owner", accepted.ID)
	if err != nil {
		t.Fatal(err)
	}
	if before.Status != "safe_paused" || before.ChildID != accepted.ChildID {
		t.Fatalf("recovered identity/status: %+v", before)
	}
	if reads.Load() != 1 || provider.calls != 1 {
		t.Fatal("startup replayed child before approval")
	}
	releaseSecond()
	second.tryTaskCompletionWake(ctx, "owner")
	if _, err := second.taskManager.Wait(ctx, "owner", accepted.ID); err != nil {
		t.Fatal(err)
	}
	after, err := reopened.(conversation.TaskStore).GetTask(ctx, "owner", accepted.ID)
	if err != nil {
		t.Fatal(err)
	}
	if reviews.Load() != 1 || reads.Load() != 1 || after.ChildID != before.ChildID || after.Status != "completed" || !strings.Contains(string(after.ResultJSON), "finished after recovery") {
		t.Fatalf("reviews=%d reads=%d task=%+v", reviews.Load(), reads.Load(), after)
	}
}

// A restart must restore the ledger, not rebuild it from the new host policy.
// R=1 iteration/1000 tokens, frozen ceiling=3R; new startup policy is 5R.
func TestBudgetReviewRecoveryPreservesFrozenPolicy(t *testing.T) {
	ctx, cancel := context.WithTimeout(t.Context(), 10*time.Second)
	defer cancel()
	path := t.TempDir() + "/frozen-policy.db"
	var reads atomic.Int32
	provider := &scriptedProvider{caps: inference.Capabilities{SupportsTools: true}, usage: [2]int{10, 20}, scripts: [][]llm.Block{
		{{Type: llm.BlockToolUse, ToolUseID: "first-read", ToolName: "Read", ToolInput: json.RawMessage(`{}`)}},
		{{Type: llm.BlockToolUse, ToolUseID: "next-read", ToolName: "Read", ToolInput: json.RawMessage(`{}`)}},
		{{Type: llm.BlockText, Text: "finished within frozen ceiling"}},
	}}
	setup := func(multiplier int64) (*Server, conversation.Store, func()) {
		s, store := newServerWithStore(t, path)
		reg := agenttools.NewRegistry()
		reg.MustRegister(recoveryRead{&reads})
		s.SetToolRegistry(reg)
		eng := dispatch.NewEngine(func() inference.Tiers { return inference.Tiers{Cloud: provider, Open: provider} }, nil)
		eng.SetModelFor(func(bool, config.Tier) string { return "test-model" })
		eng.SetTaskAssignment(func(config.Task) config.TaskAssignment {
			return config.TaskAssignment{Quality: config.CostEconomy, Destination: config.DestinationPrimary}
		})
		eng.SetDelegationConfig(func() config.DelegationConfig {
			return config.DelegationConfig{Global: config.DelegationBudget{MaxIterations: 1, TokenBudget: 1000}}
		})
		s.SetDispatchEngine(eng)
		s.SetConfigPersistence("", config.Config{ExecutionMode: "in_process", Delegation: config.DelegationConfig{Extensions: config.DelegationExtensions{Enabled: true, LifetimeMultiplier: multiplier}}})
		s.taskWakeCtx, s.taskWakeCancel = context.WithCancel(ctx)
		t.Cleanup(s.closeTaskManager)
		// Hold the parent lease throughout: decisions below are deterministic and no
		// asynchronous review runner can consume the next pause before inspection.
		_, _, release := s.beginTurn(ctx, "owner")
		return s, store, release
	}
	waitPause := func(s *Server, store conversation.Store, id, request string) taskrun.SafePause {
		t.Helper()
		for {
			raw, err := store.(conversation.SafePauseStore).LoadSafePause(ctx, "owner", id)
			if err == nil {
				pause, err := taskrun.DecodeSafePause(raw)
				if err != nil {
					t.Fatal(err)
				}
				if pause.Ledger.Pending != nil && pause.Ledger.Pending.ID == request && s.taskManager.PendingBudgetReviews("owner") {
					return pause
				}
			}
			select {
			case <-ctx.Done():
				t.Fatalf("waiting for %s: %v", request, ctx.Err())
			case <-time.After(time.Millisecond):
			}
		}
	}
	assertLedger := func(p taskrun.SafePause, allowed, iterations, tokens int64) {
		t.Helper()
		b := p.Ledger
		if b.Original != (taskrun.BudgetAllowance{Iterations: 1, Tokens: 1000}) || b.Ceiling != (taskrun.BudgetAllowance{Iterations: 3, Tokens: 3000}) || b.Allowed != (taskrun.BudgetAllowance{Iterations: allowed, Tokens: 1000}) || b.Usage != (taskrun.BudgetUsage{Iterations: iterations, Tokens: tokens}) {
			t.Fatalf("ledger changed original/frozen ceiling or reset allowance/usage: %+v", b)
		}
	}
	first, store, releaseFirst := setup(3)
	if err := store.EnsureConversation(ctx, "owner", "", "fixture"); err != nil {
		t.Fatal(err)
	}
	if err := first.ConfigureBudgetReviews(); err != nil {
		t.Fatal(err)
	}
	accepted, err := first.taskManager.Launch(ctx, dispatch.Spec{Mode: dispatch.Agentic, ConversationID: "owner", Task: "collect evidence", Tools: []string{"Read"}})
	if err != nil {
		t.Fatal(err)
	}
	original := waitPause(first, store, accepted.ID, "budget_1")
	assertLedger(original, 1, 1, 30)
	if !reflect.DeepEqual(original.Execution.Tools, []string{"Read"}) {
		t.Fatalf("unexpected grants: %+v", original.Execution)
	}
	if err := first.closeTaskManagerContext(ctx); err != nil {
		t.Fatal(err)
	}
	releaseFirst()
	if err := store.Close(); err != nil {
		t.Fatal(err)
	}
	second, reopened, releaseSecond := setup(5)
	defer releaseSecond()
	if err := second.ConfigureBudgetReviews(); err != nil {
		t.Fatal(err)
	}
	recovered := waitPause(second, reopened, accepted.ID, "budget_1")
	assertLedger(recovered, 1, 1, 30)
	if !reflect.DeepEqual(recovered, original) || reads.Load() != 1 {
		t.Fatal("recovery changed durable pause or replayed a tool")
	}
	reviewer, err := second.taskManager.BindBudgetReviewer("owner")
	if err != nil {
		t.Fatal(err)
	}
	if err := reviewer.Decide(ctx, accepted.ID, "budget_1", true); err != nil {
		t.Fatal(err)
	}
	continued := waitPause(second, reopened, accepted.ID, "budget_2")
	assertLedger(continued, 2, 2, 60)
	if !reflect.DeepEqual(continued.Execution, original.Execution) || reads.Load() != 2 || continued.Ledger.LastDecision == nil || !continued.Ledger.LastDecision.Approved || continued.Ledger.LastDecision.Request.ID != "budget_1" {
		t.Fatalf("continuation changed grants, replayed work, or lost decision: %+v reads=%d", continued, reads.Load())
	}
	if err := reviewer.Decide(ctx, accepted.ID, "budget_2", true); err != nil {
		t.Fatal(err)
	}
	if _, err := second.taskManager.Wait(ctx, "owner", accepted.ID); err != nil {
		t.Fatal(err)
	}
	after, err := reopened.(conversation.TaskStore).GetTask(ctx, "owner", accepted.ID)
	if err != nil {
		t.Fatal(err)
	}
	if after.Status != "completed" || after.ChildID != accepted.ChildID || reads.Load() != 2 || provider.calls != 3 || !strings.Contains(string(after.ResultJSON), "finished within frozen ceiling") {
		t.Fatalf("task=%+v reads=%d calls=%d", after, reads.Load(), provider.calls)
	}
}
