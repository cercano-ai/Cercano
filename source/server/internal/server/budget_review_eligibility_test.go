package server

import (
	"context"
	"database/sql"
	"encoding/json"
	"errors"
	"strings"
	"testing"
	"time"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
	"cercano/source/server/internal/locus"
	"cercano/source/server/pkg/config"
)

// Real host manager, dispatch engine and tool loop; no provider or worker process
// leaves this test. An occupied parent prevents unrelated completion turns.
func TestBudgetReviewUnsupportedLaunchExhausts(t *testing.T) {
	for _, scenario := range []string{"nested", "missing_parent", "worker_before_enable", "worker_after_enable", "default_worker_after_enable", "nil_capability", "native_idle", "native_busy"} {
		t.Run(scenario, func(t *testing.T) {
			s, p := observabilityDispatchRig(t)
			store := s.persistSvc.Store()
			ctx := t.Context()
			if err := store.EnsureConversation(ctx, "root", "", "fixture"); err != nil {
				t.Fatal(err)
			}
			parent := "root"
			if scenario == "nested" {
				parent = "nested-parent"
				if err := store.EnsureSubagentConversation(ctx, parent, "root", "", "fixture", []string{"r_read"}); err != nil {
					t.Fatal(err)
				}
			} else if scenario == "missing_parent" {
				parent = "unbound"
			}
			eng := dispatch.NewEngine(func() dispatch.Providers { return dispatch.Providers{Open: p} }, func() locus.Mode { return locus.OpenOnly }, nil)
			eng.SetModelFor(func(bool, config.Tier) string { return "fixture" })
			s.SetDispatchEngine(eng)
			t.Cleanup(s.closeTaskManager)
			m := s.budgetReviewManager()
			selectWorker := func(mode string) {
				s.SetConfigPersistence("", config.Config{ExecutionMode: mode})
				s.SelectExecutionMode()
			}
			if scenario == "worker_before_enable" {
				selectWorker("worker")
			}
			err := s.EnableBudgetReviews()
			if scenario == "worker_before_enable" {
				if err == nil {
					t.Fatal("worker reviews unexpectedly enabled")
				}
			} else if err != nil {
				t.Fatal(err)
			}
			if scenario == "worker_after_enable" {
				selectWorker("worker")
			}
			if scenario == "default_worker_after_enable" {
				selectWorker("")
			}
			if scenario == "nil_capability" {
				if err := m.EnableBudgetExtensions(nil); err != nil {
					t.Fatal(err)
				}
			}
			if scenario == "native_idle" {
				// Isolate launch capability from automatic review consumption. The native
				// scheduler itself is covered by TestBudgetReviewIdleLifecycle.
				if err := m.EnableBudgetReviews(func(context.Context, broker.Owner, string) error { return nil }, s.canReviewBudgetParent); err != nil {
					t.Fatal(err)
				}
			} else {
				_, _, release := s.beginTurn(ctx, parent)
				defer release()
			}
			task, err := m.Launch(ctx, dispatch.Spec{ConversationID: parent, Mode: dispatch.Agentic, RoutingTask: config.TaskReconnaissance, Task: "collect evidence", Tools: []string{"r_read"}, MaxIterations: 1,
				// Manager must discard caller-supplied pause behavior, even with nil capability.
				BudgetPause: func(context.Context, dispatch.BudgetPause) (dispatch.BudgetContinuation, error) {
					t.Error("caller-supplied pause callback invoked")
					return dispatch.BudgetContinuation{}, errors.New("untrusted pause callback")
				},
			})
			if err != nil {
				t.Fatalf("valid delegation rejected: %v", err)
			}
			wait, cancel := context.WithTimeout(ctx, 2*time.Second)
			defer cancel()
			if scenario == "native_idle" || scenario == "native_busy" {
				for !m.PendingBudgetReviews(parent) {
					select {
					case <-wait.Done():
						t.Fatal("supported native parent never paused")
					case <-time.After(time.Millisecond):
					}
				}
				raw, err := store.(conversation.SafePauseStore).LoadSafePause(ctx, parent, task.ID)
				if err != nil || len(raw) == 0 {
					t.Fatalf("native pause not durable: %s %v", raw, err)
				}
				if _, err := m.Stop(ctx, parent, task.ID); err != nil {
					t.Fatal(err)
				}
				return
			}
			record, err := m.Wait(wait, parent, task.ID)
			if err != nil {
				t.Fatalf("unsupported reviewer left task nonterminal: %v; pending=%v", err, m.PendingBudgetReviews(parent))
			}
			var result dispatch.Result
			if err := json.Unmarshal(record.ResultJSON, &result); err != nil {
				t.Fatal(err)
			}
			if result.Termination != "iteration_exhaustion" || !strings.Contains(result.Text, "done") {
				t.Fatalf("ordinary exhaustion/partial answer lost: %+v error=%s", result, record.Error)
			}
			child, err := store.Get(ctx, task.ChildID)
			if err != nil || child.Kind != "subagent" || child.ParentID != parent {
				t.Fatalf("immediate parent changed: %+v %v", child, err)
			}
			turns, err := store.GetTurns(ctx, task.ChildID)
			if err != nil || len(turns) < 3 {
				t.Fatalf("partial tool evidence missing: %d %v", len(turns), err)
			}
			raw, err := store.(conversation.SafePauseStore).LoadSafePause(ctx, parent, task.ID)
			if err != nil && !errors.Is(err, sql.ErrNoRows) {
				t.Fatal(err)
			}
			if len(raw) != 0 || m.PendingBudgetReviews(parent) || m.PendingBudgetReviews("root") {
				t.Fatalf("unreviewable request created: %s", raw)
			}
		})
	}
}
