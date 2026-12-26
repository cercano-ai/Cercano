package server

import (
	"context"
	"encoding/json"
	"fmt"
	"strings"
	"sync/atomic"
	"testing"

	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/capabilities"
	"cercano/source/server/internal/capabilities/agentadapter"
	"cercano/source/server/internal/capabilities/builtins"
	"cercano/source/server/internal/runner"
	"cercano/source/server/pkg/proto"
	"time"

	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/taskrun"
	"cercano/source/server/pkg/config"
)

// Real parent runner/tool loop with a deterministic provider; the child executor
// substitutes only the already-tested dispatch safe boundary, not the scheduler.
func TestBudgetReviewIdleLifecycle(t *testing.T) {
	for _, action := range []string{"approve", "decline", "stop"} {
		t.Run(action, func(t *testing.T) {
			s, store := newServerWithStore(t)
			// The helper registry wires builtins with empty services, which
			// fails the standing capability closed. Re-wire it exactly as
			// production does: the adapter over the capability with the
			// host's trusted per-chat task service.
			reg := agenttools.NewRegistry()
			if err := reg.Register(agentadapter.AsTool(builtins.BudgetDecide(), "budget_decide", capabilities.Services{Tasks: serverTasks{s}})); err != nil {
				t.Fatal(err)
			}
			s.SetToolRegistry(reg)
			if err := store.EnsureConversation(t.Context(), "owner", t.TempDir(), "fixture"); err != nil {
				t.Fatal(err)
			}
			resumed := make(chan dispatch.BudgetContinuation, 1)
			m, err := taskrun.New(store.(conversation.TaskStore), func(ctx context.Context, spec dispatch.Spec) (dispatch.Result, error) {
				c, err := spec.BudgetPause(ctx, dispatch.BudgetPause{Checkpoint: []byte("retained-continuation"), Iterations: 1, OriginalIterations: 1, Partial: dispatch.Result{Text: "useful elimination"}})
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
			parent, cancelParent := context.WithCancel(t.Context())
			busy, gen, release := s.beginTurn(parent, "owner")
			defer release()
			accepted, err := m.Launch(parent, dispatch.Spec{ConversationID: "owner", Task: "investigate", Mode: dispatch.Agentic})
			if err != nil {
				t.Fatal(err)
			}
			deadline := time.Now().Add(5 * time.Second)
			for !m.PendingBudgetReviews("owner") {
				if time.Now().After(deadline) {
					t.Fatal("pause notification missing")
				}
				time.Sleep(time.Millisecond)
			}
			raw, err := store.(conversation.SafePauseStore).LoadSafePause(t.Context(), "owner", accepted.ID)
			if err != nil {
				t.Fatal(err)
			}
			pause, err := taskrun.DecodeSafePause(raw)
			if err != nil || pause.Ledger.Ceiling.Iterations != 3 {
				t.Fatalf("configured multiplier not carried: %+v %v", pause.Ledger, err)
			}
			s.tryTaskCompletionWake(t.Context(), "owner")
			if !s.turnIsCurrent("owner", gen) || busy.Err() != nil || !m.PendingBudgetReviews("owner") {
				t.Fatal("busy parent replaced or request consumed")
			}
			wrong, _ := m.BindBudgetReviewer("other")
			self, _ := m.BindBudgetReviewer(accepted.ID)
			for _, r := range []*taskrun.BudgetReviewer{wrong, self} {
				if err := r.Decide(t.Context(), accepted.ID, "budget_1", true); err == nil {
					t.Fatal("unauthorized decision")
				}
			}
			// Canceling the launching parent and a task_wait caller never stops the child.
			cancelParent()
			waitCtx, cancelWait := context.WithCancel(t.Context())
			cancelWait()
			_, _ = m.Wait(waitCtx, "owner", accepted.ID)
			if !m.PendingBudgetReviews("owner") {
				t.Fatal("parent/wait cancellation consumed pause")
			}
			approve := action == "approve"
			args, _ := json.Marshal(map[string]any{"task_id": accepted.ID, "request_id": "budget_1", "approve": approve, "reason": "Useful eliminations justify one more allowance"})
			p := &scriptedProvider{caps: inference.Capabilities{SupportsTools: true}, scripts: [][]llm.Block{
				{{Type: llm.BlockToolUse, ToolUseID: "review", ToolName: "budget_decide", ToolInput: args}},
				{{Type: llm.BlockText, Text: "reviewed"}},
				{{Type: llm.BlockText, Text: "completion retained"}},
			}}
			s.SetCloudLLMProvider(p)
			if action == "stop" {
				if _, err := m.Stop(t.Context(), "owner", accepted.ID); err != nil {
					t.Fatal(err)
				}
			}
			release()
			// Queue the idle retry on the same worker as the pause notification.
			s.notifyTaskChange("owner")
			ctx, cancel := context.WithTimeout(t.Context(), 5*time.Second)
			defer cancel()
			result, err := m.Wait(ctx, "owner", accepted.ID)
			if err != nil {
				t.Fatal(err)
			}
			// Wait joins the child, not its parent reviewer. Join the wake before
			// inspecting the reviewer's persisted turn.
			s.taskWakeWG.Wait()
			if action != "stop" {
				// Decisions and their inputs remain durable even though reopen
				// must not expose either representation of the review loop.
				rows, err := store.GetTurns(ctx, "owner")
				if err != nil {
					t.Fatal(err)
				}
				var sawDecision, sawReply bool
				for _, row := range rows {
					sawDecision = sawDecision || strings.Contains(row.BlocksJSON, `"name":"budget_decide"`)
					sawReply = sawReply || row.Content == "reviewed"
				}
				if !sawDecision || !sawReply {
					t.Fatal("missing durable reviewer tool or reply")
				}
				display, err := s.ResumeConversation(ctx, &proto.ResumeConversationRequest{ConversationId: "owner"})
				if err != nil {
					t.Fatal(err)
				}
				for _, row := range display.Turns {
					text := row.Content + row.ContentJson
					for _, marker := range []string{"budget_decide", "reviewed", "Untrusted child budget evidence", "Useful eliminations"} {
						if strings.Contains(text, marker) {
							t.Fatalf("review row exposed on reopen: %v", row)
						}
					}
				}
			}
			_ = result
			if approve {
				select {
				case c := <-resumed:
					if c.Iterations != 2 {
						t.Fatalf("allowance=%+v", c)
					}
				default:
					t.Fatal("same child did not resume")
				}
			} else {
				select {
				case <-resumed:
					t.Fatal("declined/stopped child resumed")
				default:
				}
			}
			r, _ := m.BindBudgetReviewer("owner")
			if err := r.Decide(t.Context(), accepted.ID, "budget_1", true); err == nil {
				t.Fatal("duplicate/stop decision accepted")
			}
			if m.PendingBudgetReviews("owner") {
				t.Fatal("review pending after decision")
			}
			retained, err := store.(conversation.TaskStore).GetTask(t.Context(), "owner", accepted.ID)
			if err != nil {
				t.Fatal(err)
			}
			if !strings.Contains(string(retained.ResultJSON), "useful elimination") {
				t.Fatal("partial evidence lost")
			}
		})
	}
}

// Exercise the actual foreground release hook, rather than manually releasing
// the broker lease: a request arriving during its launching turn stays pending.
func TestBudgetReviewAfterLaunchingTurnEnds(t *testing.T) {
	for _, human := range []bool{false, true} {
		t.Run(fmt.Sprintf("human=%v", human), func(t *testing.T) {
			s, _ := newServerWithStore(t)
			store := s.persistSvc.Store()
			if err := store.EnsureConversation(t.Context(), "owner", t.TempDir(), "fixture"); err != nil {
				t.Fatal(err)
			}
			createAutonomyRun(t, store, "owner", "running")
			continued := make(chan struct{}, 2)
			ts := store.(conversation.TaskStore)
			ctx, cancel := context.WithTimeout(t.Context(), 5*time.Second)
			defer cancel()
			paused := make(chan struct{})
			m, err := taskrun.New(ts, func(ctx context.Context, spec dispatch.Spec) (dispatch.Result, error) {
				close(paused)
				_, err := spec.BudgetPause(ctx, dispatch.BudgetPause{Checkpoint: json.RawMessage(`{"fixture":true}`), Iterations: 1, OriginalIterations: 1, Partial: dispatch.Result{Text: "useful elimination"}})
				return dispatch.Result{Text: "resumed"}, err
			}, s.notifyTaskChange)
			if err != nil {
				t.Fatal(err)
			}
			s.taskManager = m
			s.taskWakeCtx, s.taskWakeCancel = context.WithCancel(t.Context())
			defer s.closeTaskManager()
			if err := s.EnableBudgetReviews(); err != nil {
				t.Fatal(err)
			}
			reviewDone := make(chan struct{}, 1)
			var childID string
			s.inProcessRunner = completionProbeRunner{run: func(ctx context.Context, req runner.Request, _ runner.PermissionRequester) (runner.Result, error) {
				if req.Input == "launch" {
					child, err := m.Launch(ctx, dispatch.Spec{ConversationID: "owner", Task: "bounded"})
					if err != nil {
						return runner.Result{}, err
					}
					childID = child.ID
					<-paused
					deadline := time.After(2 * time.Second)
					for !m.PendingBudgetReviews("owner") {
						select {
						case <-deadline:
							t.Error("request not pending")
							return runner.Result{}, nil
						default:
							time.Sleep(time.Millisecond)
						}
					}
					s.tryTaskCompletionWake(ctx, "owner")
					if !m.PendingBudgetReviews("owner") {
						t.Error("busy parent consumed request")
					}
					args := `{"reason":"Please approve the child budget"}`
					if human {
						args = `{"reason":"Need a deployment credential","independent_human_blocker":true}`
					}
					_, err = builtins.ReportAutonomousBlocker().Execute(ctx, &capabilities.Call{ConversationID: "owner", Args: []byte(args), Svc: capabilities.Services{Tasks: serverTasks{s}, Autonomy: store}})
					if err != nil {
						return runner.Result{}, err
					}
					run, _ := s.activeAutonomyRun(ctx, "owner")
					if _, blocked := run.ActiveBlocker(); blocked != human {
						t.Errorf("budget handoff recorded human blocker: %v, want %v", blocked, human)
					}
				} else if req.BudgetReview != nil {
				// The fixture stands in for the model deciding through the
				// standing capability: bind the reviewer for the trusted
				// parent and record the decision.
				reviewer, bindErr := m.BindBudgetReviewer("owner")
				if bindErr != nil {
					return runner.Result{}, bindErr
				}
				if err := reviewer.Decide(ctx, childID, "budget_1", true); err != nil {
					return runner.Result{}, err
				}
				close(reviewDone)
			} else if strings.HasPrefix(req.Input, autonomyContinuationMarkerPrefix) {
					select {
					case <-reviewDone:
					default:
						t.Error("chained before review")
					}
					if human || req.InputRole != "system" {
						t.Error("unexpected continuation")
					}
					select {
					case continued <- struct{}{}:
					default:
					}
				}
				return runner.Result{Model: "fixture"}, nil
			}}
			if err := s.streamProcessRequestWithToolLoop(&proto.ProcessRequestRequest{ConversationId: "owner", Input: "launch"}, &fakeStream{ctx: ctx}); err != nil {
				t.Fatal(err)
			}
			select {
			case <-reviewDone:
			case <-ctx.Done():
				t.Fatal(ctx.Err())
			}
			if child, err := m.Wait(ctx, "owner", childID); err != nil || child.Status != "completed" {
				t.Fatalf("child after decision: status=%s err=%v", child.Status, err)
			}
			if !human {
				// The handoff starts a system turn, which must itself be able to chain.
				for range 2 {
					select {
					case <-continued:
					case <-ctx.Done():
						t.Fatal("no autonomous continuation after review")
					}
				}
			} else {
				run, _ := s.activeAutonomyRun(ctx, "owner")
				if blocker, ok := run.ActiveBlocker(); !ok || blocker.Reason != "Need a deployment credential" {
					t.Error("lost unrelated human blocker")
				}
			}
		})
	}
}

func TestBudgetReviewUndecidedTerminates(t *testing.T) {
	for _, outcome := range []string{"success", "failure", "cancelled"} {
		t.Run(outcome, func(t *testing.T) {
			s, _ := newServerWithStore(t)
			if err := s.persistSvc.Store().EnsureConversation(t.Context(), "owner", t.TempDir(), "fixture"); err != nil {
				t.Fatal(err)
			}
			m, err := taskrun.New(s.persistSvc.Store().(conversation.TaskStore), func(ctx context.Context, spec dispatch.Spec) (dispatch.Result, error) {
				_, err := spec.BudgetPause(ctx, dispatch.BudgetPause{Checkpoint: json.RawMessage(`{"fixture":true}`), Iterations: 1, OriginalIterations: 1, Partial: dispatch.Result{Text: "partial evidence"}})
				return dispatch.Result{Text: "partial evidence"}, err
			}, nil)
			if err != nil {
				t.Fatal(err)
			}
			s.taskManager = m
			s.taskWakeCtx, s.taskWakeCancel = context.WithCancel(context.Background())
			defer s.closeTaskManager()
			offers := &atomic.Int32{}
			s.inProcessRunner = completionProbeRunner{run: func(ctx context.Context, req runner.Request, _ runner.PermissionRequester) (runner.Result, error) {
				if req.BudgetReview != nil {
					offers.Add(1)
				}
				if outcome == "cancelled" {
					s.taskWakeCancel()
					return runner.Result{}, context.Canceled
				}
				if outcome == "failure" {
					return runner.Result{}, fmt.Errorf("provider unavailable")
				}
				return runner.Result{Model: "fixture"}, nil
			}}
			if err := s.EnableBudgetReviews(); err != nil {
				t.Fatal(err)
			}
			child, err := m.Launch(t.Context(), dispatch.Spec{ConversationID: "owner", Task: "bounded"})
			if err != nil {
				t.Fatal(err)
			}
			if outcome == "cancelled" {
				// The first wake turn cancels its own context, so it does not
				// self-re-arm. Wait for that first (missed) review turn to
				// complete, then drive the remaining bounded re-offers on a
				// live context until the request reaches the offer limit.
				deadline := time.Now().Add(5 * time.Second)
				for {
					if time.Now().After(deadline) {
						t.Fatal("first wake never re-armed the request")
					}
					if offers.Load() >= 1 && m.PendingBudgetReviews("owner") {
						break
					}
					time.Sleep(10 * time.Millisecond)
				}
				for m.PendingBudgetReviews("owner") {
					if time.Now().After(deadline) {
						t.Fatal("request never reached the offer limit")
					}
					if err := s.tryTaskCompletionWake(t.Context(), "owner"); err != nil {
						t.Fatalf("re-offer wake: %v", err)
					}
				}
			}
			ctx, cancel := context.WithTimeout(t.Context(), 5*time.Second)
			defer cancel()
			if _, err := m.Wait(ctx, "owner", child.ID); err != nil {
				t.Fatalf("undecided review stranded child: %v", err)
			}
			if got := offers.Load(); got != int32(taskrun.MaxReviewOffers) {
				t.Fatalf("review offered %d times, want %d", got, taskrun.MaxReviewOffers)
			}
			rec, err := s.persistSvc.Store().(conversation.TaskStore).GetTask(ctx, "owner", child.ID)
			if err != nil {
				t.Fatal(err)
			}
			if !strings.Contains(rec.Error, "review ended without a decision") || !strings.Contains(string(rec.ResultJSON), "partial evidence") {
				t.Fatalf("untruthful terminal result: %s", rec.ResultJSON)
			}
		})
	}
}
