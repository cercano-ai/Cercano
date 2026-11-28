package server

import (
	"context"
	"encoding/json"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/locus"
	"cercano/source/server/internal/runner"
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
		eng := dispatch.NewEngine(func() inference.Tiers { return inference.Tiers{Cloud: provider, Open: provider} }, func() locus.Mode { return locus.CloudPrimary }, nil)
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
			args, _ := json.Marshal(map[string]any{"task_id": accepted.ID, "request_id": "budget_1", "approve": true, "reason": "retained evidence justifies continuation"})
			if _, err := req.BudgetReview.Tool.Execute(ctx, args); err != nil {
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
