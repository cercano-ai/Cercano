package server

import (
	"context"
	"encoding/json"
	"errors"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/capabilities"
	"cercano/source/server/internal/capabilities/agentadapter"
	"cercano/source/server/internal/capabilities/builtins"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/runner"
	"cercano/source/server/internal/taskrun"
	"cercano/source/server/pkg/config"
)

// The standing budget_decide capability must let a BUSY parent decide a paused
// child mid-turn: presence appears when the child pauses, an empty call lists
// the request, a full-arguments call approves it and the child resumes without
// waiting for the turn to end, the ledger applies exactly once, and no wake
// review turn runs afterwards.
func TestBudgetDecideMidTurnResumesChild(t *testing.T) {
	ctx, cancel := context.WithTimeout(t.Context(), 10*time.Second)
	defer cancel()
	s, store := newServerWithStore(t)
	// Wire the standing capability exactly as production does: the adapter
	// over the capability with the host's trusted per-chat task service.
	reg := agenttools.NewRegistry()
	if err := reg.Register(agentadapter.AsTool(builtins.BudgetDecide(), "budget_decide", capabilities.Services{Tasks: serverTasks{s}})); err != nil {
		t.Fatal(err)
	}
	s.SetToolRegistry(reg)
	if err := store.EnsureConversation(ctx, "owner", t.TempDir(), "fixture"); err != nil {
		t.Fatal(err)
	}
	svc := capabilities.Services{Tasks: serverTasks{s}}
	capability := builtins.BudgetDecide()
	present := func() bool {
		return capability.(capabilities.ConvoPresence).Present(svc, "owner")
	}
	resumed := make(chan dispatch.BudgetContinuation, 1)
	m, err := taskrun.New(store.(conversation.TaskStore), func(ctx context.Context, spec dispatch.Spec) (dispatch.Result, error) {
		c, err := spec.BudgetPause(ctx, dispatch.BudgetPause{Checkpoint: []byte("checkpoint"), Iterations: 1, OriginalIterations: 1, Partial: dispatch.Result{Text: "useful elimination"}})
		if err == nil {
			resumed <- c
		}
		return dispatch.Result{Text: "useful elimination", Termination: "completed"}, err
	}, nil)
	if err != nil {
		t.Fatal(err)
	}
	s.taskManager = m
	s.taskWakeCtx, s.taskWakeCancel = context.WithCancel(context.Background())
	t.Cleanup(s.closeTaskManager)
	s.SetConfigPersistence("", config.Config{Delegation: config.DelegationConfig{Extensions: config.DelegationExtensions{Enabled: true, LifetimeMultiplier: 3}}})
	if err := s.EnableBudgetReviews(); err != nil {
		t.Fatal(err)
	}
	if present() {
		t.Fatal("tool present before any pause")
	}
	// The parent's live turn: hold the lease for the whole test.
	_, _, release := s.beginTurn(ctx, "owner")
	defer release()
	accepted, err := m.Launch(ctx, dispatch.Spec{ConversationID: "owner", Task: "investigate", Mode: dispatch.Agentic})
	if err != nil {
		t.Fatal(err)
	}
	deadline := time.Now().Add(5 * time.Second)
	for !m.PendingBudgetReviews("owner") {
		if time.Now().After(deadline) {
			t.Fatal("pause not pending")
		}
		time.Sleep(time.Millisecond)
	}
	if !present() {
		t.Fatal("tool absent mid-turn while a request is pending")
	}
	// Empty call: list the pending request with untrusted evidence.
	listing, err := capability.Execute(ctx, &capabilities.Call{ConversationID: "owner", Svc: svc})
	if err != nil {
		t.Fatal(err)
	}
	if !strings.Contains(listing.Text, accepted.ID) || !strings.Contains(listing.Text, "budget_1") || !strings.Contains(listing.Text, "Untrusted child budget evidence") {
		t.Fatalf("mid-turn listing incomplete: %s", listing.Text)
	}
	// Full-arguments call: approve mid-turn; the child must resume now.
	args, _ := json.Marshal(map[string]any{"task_id": accepted.ID, "request_id": "budget_1", "approve": true, "reason": "useful elimination justifies one more allowance"})
	decision, err := capability.Execute(ctx, &capabilities.Call{ConversationID: "owner", Args: args, Svc: svc})
	if err != nil {
		t.Fatal(err)
	}
	if !strings.Contains(decision.Text, "Budget decision recorded") {
		t.Fatalf("decision result: %s", decision.Text)
	}
	select {
	case c := <-resumed:
		if c.Iterations != 2 {
			t.Fatalf("allowance=%+v", c)
		}
	case <-time.After(5 * time.Second):
		t.Fatal("child did not resume mid-turn")
	}
	if present() {
		t.Fatal("tool present after the decision")
	}
	// Ledger idempotence: the same request cannot be decided twice.
	if _, err := capability.Execute(ctx, &capabilities.Call{ConversationID: "owner", Args: args, Svc: svc}); err == nil {
		t.Fatal("duplicate decision accepted")
	}
	// No wake review turn may run afterwards: the wake finds nothing pending.
	var wakeReviews atomic.Int32
	s.inProcessRunner = completionProbeRunner{run: func(_ context.Context, req runner.Request, _ runner.PermissionRequester) (runner.Result, error) {
		if req.BudgetReview != nil {
			wakeReviews.Add(1)
		}
		return runner.Result{Model: "fixture"}, nil
	}}
	if err := s.tryTaskCompletionWake(ctx, "owner"); err != nil {
		t.Fatal(err)
	}
	if wakeReviews.Load() != 0 {
		t.Fatal("wake re-offered a decided request")
	}
	record, err := m.Wait(ctx, "owner", accepted.ID)
	if err != nil || record.Status != "completed" {
		t.Fatalf("child after mid-turn decision: status=%s err=%v", record.Status, err)
	}
	if !strings.Contains(string(record.ResultJSON), "useful elimination") {
		t.Fatal("partial evidence lost")
	}
}

// In coexistence mode the mid-turn decision must construct its authority from
// the host's live-owner registry — never from the calling context alone — and
// a conversation whose ownership is not live fails closed.
func TestBudgetDecideMidTurnCoexistenceAuthority(t *testing.T) {
	ctx, cancel := context.WithTimeout(t.Context(), 15*time.Second)
	defer cancel()
	path := filepath.Join(t.TempDir(), "coexist.db")
	if err := conversation.PrepareCoexistence(ctx, path); err != nil {
		t.Fatal(err)
	}
	var reads atomic.Int32
	provider := &scriptedProvider{caps: inference.Capabilities{SupportsTools: true}, scripts: [][]llm.Block{
		{{Type: llm.BlockToolUse, ToolUseID: "read-once", ToolName: "Read", ToolInput: json.RawMessage(`{}`)}},
		{{Type: llm.BlockText, Text: "finished after approval"}},
	}}
	var reviews atomic.Int32
	dir := t.TempDir()
	s, err := NewPreparedDurableServer(t.Context(), PreparedServerOptions{
		Coexistence: CoexistenceOptions{StorePath: path, Host: "A", Build: "A", Contract: conversation.CurrentCoexistenceDeclaration(), CloseParticipation: func(context.Context) error { return nil }},
		Config:      config.Config{OpenRuntime: "synthetic"}, ConfigPath: filepath.Join(dir, "config"), RoutingPath: filepath.Join(dir, "routing"), FailurePath: filepath.Join(dir, "failures"),
		Agent: func(st conversation.Store) (*agent.Agent, error) {
			return agent.NewAgent(nil, nil, agent.WithPersistentStore(st)), nil
		},
	}, nil, nil, nil, nil)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() {
		if err := s.Shutdown(); err != nil {
			t.Error(err)
		}
		for _, cap := range s.coexistence.owners {
			_ = cap.Close()
		}
		_ = s.coexistence.store.Close()
	})
	reg := agenttools.NewRegistry()
	reg.MustRegister(recoveryRead{&reads})
	if err := reg.Register(agentadapter.AsTool(builtins.BudgetDecide(), "budget_decide", capabilities.Services{Tasks: serverTasks{s}})); err != nil {
		t.Fatal(err)
	}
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
	s.SetCloudLLMProvider(provider)
	s.inProcessRunner = completionProbeRunner{run: func(_ context.Context, req runner.Request, _ runner.PermissionRequester) (runner.Result, error) {
		if req.BudgetReview != nil {
			reviews.Add(1)
		}
		return runner.Result{Model: "fixture"}, nil
	}}
	if err := s.EnableBudgetReviews(); err != nil {
		t.Fatal(err)
	}
	owner, err := s.Retain(ctx, "parent")
	if err != nil {
		t.Fatal(err)
	}
	cap := s.coexistence.owners["parent"]
	live := WithPreparedTaskOwnership(conversation.WithOwnership(ctx, cap), owner, cap)
	if err := s.coexistence.store.EnsureConversation(live, "parent", "", "fixture"); err != nil {
		t.Fatal(err)
	}
	// The parent's live turn holds the lease while the child pauses and the
	// standing capability decides.
	_, _, release := s.beginTurn(live, "parent")
	defer release()
	m := s.taskManager
	accepted, err := m.Launch(live, dispatch.Spec{ConversationID: "parent", Mode: dispatch.Agentic, Task: "read evidence", Tools: []string{"Read"}})
	if err != nil {
		t.Fatal(err)
	}
	deadline := time.Now().Add(10 * time.Second)
	for !m.PendingBudgetReviews("parent") {
		if time.Now().After(deadline) {
			t.Fatal("pause not pending")
		}
		time.Sleep(time.Millisecond)
	}
	if reads.Load() != 1 {
		t.Fatalf("reads before decision=%d", reads.Load())
	}
	// Decide mid-turn through the host service with a PLAIN context — no
	// prepared authority in it. The service must construct authority from the
	// live-owner registry and the decision path must re-validate it.
	decisions := serverTasks{s}
	if err := decisions.DecideBudget(context.Background(), "parent", accepted.ID, "budget_1", true); err != nil {
		t.Fatal(err)
	}
	if reviews.Load() != 0 {
		t.Fatal("wake review ran alongside the mid-turn decision")
	}
	// A conversation whose ownership is not live on this host fails closed.
	if err := decisions.DecideBudget(context.Background(), "absent-owner", accepted.ID, "budget_1", true); err == nil {
		t.Fatal("decision accepted without live ownership")
	}
	// The ledger applies exactly once.
	if err := decisions.DecideBudget(context.Background(), "parent", accepted.ID, "budget_1", true); err == nil {
		t.Fatal("duplicate decision accepted")
	}
	waitCtx, waitCancel := context.WithTimeout(ctx, 10*time.Second)
	defer waitCancel()
	record, err := m.Wait(waitCtx, "parent", accepted.ID)
	if err != nil || record.Status != "completed" {
		t.Fatalf("child after mid-turn decision: status=%s err=%v", record.Status, err)
	}
	if reads.Load() != 1 && !strings.Contains(string(record.ResultJSON), "finished after approval") {
		t.Fatalf("replayed child evidence: reads=%d", reads.Load())
	}
	if m.PendingBudgetReviews("parent") {
		t.Fatal("review pending after decision")
	}
	_ = errors.Is // keep errors import if assertions above change
	_ = broker.ErrAdmissionStale
}
