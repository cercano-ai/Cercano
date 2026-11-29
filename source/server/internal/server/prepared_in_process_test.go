package server

import (
	"context"
	"strings"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/dispatch"
	"cercano/source/server/internal/inference"
	"cercano/source/server/pkg/config"
)

func TestPreparedInProcessBudgetStartup(t *testing.T) {
	for _, enabled := range []bool{false, true} {
		t.Run(map[bool]string{false: "disabled", true: "enabled"}[enabled], func(t *testing.T) {
			s, ctx, owner, _ := preparedWakeFixtureWithConfig(t, config.Config{ExecutionMode: "in_process", Delegation: config.DelegationConfig{Extensions: config.DelegationExtensions{Enabled: enabled}}})
			engine := s.toolSvc.Engine()
			engine.SetDestinationModelFor(func(inference.Selection, config.Tier) string { return "fixture" })
			engine.SetTaskAssignment(func(config.Task) config.TaskAssignment {
				return config.TaskAssignment{Destination: config.DestinationLocal, Quality: config.CostStandard}
			})
			s.SetPermissions(agent.NewStaticPermissionStore(agent.ModeBypass), nil)
			s.SetDispatchEngine(engine)
			engine.SetAgenticRunner(func(ctx context.Context, spec dispatch.Spec, _ inference.Selection, _ string) (dispatch.Result, error) {
				if spec.BudgetPause != nil {
					_, err := spec.BudgetPause(ctx, dispatch.BudgetPause{Checkpoint: []byte("fixture"), Iterations: 1, OriginalIterations: 1})
					return dispatch.Result{}, err
				}
				return dispatch.Result{Termination: "iteration_exhaustion"}, nil
			})
			if err := s.ConfigurePreparedInProcess(); err != nil {
				t.Fatal(err)
			}
			if s.workerRunner != nil {
				t.Fatal("embedded selection installed worker")
			}
			if !s.canReviewBudgetParent(ctx, owner.Conversation) {
				t.Fatal("native main parent not eligible")
			}
			_, _, release := s.beginTurn(ctx, owner.Conversation)
			defer release()
			m := s.budgetReviewManager()
			spec := dispatch.Spec{ConversationID: owner.Conversation, Mode: dispatch.Agentic, Task: "fixture", MaxIterations: 1}
			// An ID without the retained ownership context is still not admission.
			if _, err := m.Launch(context.Background(), spec); err == nil {
				t.Fatal("unowned launch accepted")
			}
			task, err := m.Launch(ctx, spec)
			if err != nil {
				t.Fatal(err)
			}
			wait, cancel := context.WithTimeout(ctx, 3*time.Second)
			defer cancel()
			if enabled {
				for !m.PendingBudgetReviews(owner.Conversation) {
					select {
					case <-wait.Done():
						rec, err := m.Wait(context.Background(), owner.Conversation, task.ID)
						t.Fatalf("prepared native startup did not enable budget reviews: record=%+v err=%v", rec, err)
					case <-time.After(time.Millisecond):
					}
				}
				if _, err := m.Stop(ctx, owner.Conversation, task.ID); err != nil {
					t.Fatal(err)
				}
			} else {
				if _, err := m.Wait(wait, owner.Conversation, task.ID); err != nil {
					t.Fatal(err)
				}
				if m.PendingBudgetReviews(owner.Conversation) {
					t.Fatal("disabled reviews activated")
				}
			}
			// The embedded runner must not weaken retained ownership validation.
			if _, _, err := s.beginPreparedDispatch(context.Background(), owner.Conversation, "unowned-child"); err == nil {
				t.Fatal("unowned dispatch accepted")
			}
		})
	}
}

func TestPreparedInProcessRequiresExplicitSelection(t *testing.T) {
	for _, mode := range []string{"", "worker"} {
		s, _, _, _ := preparedWakeFixtureWithConfig(t, config.Config{ExecutionMode: mode})
		s.SetPermissions(agent.NewStaticPermissionStore(agent.ModeBypass), nil)
		if err := s.ConfigurePreparedInProcess(); err == nil || !strings.Contains(err.Error(), "explicit execution_mode") {
			t.Fatalf("mode=%q error=%v", mode, err)
		}
	}
	if err := (&Server{}).ConfigurePreparedInProcess(); err == nil {
		t.Fatal("missing lifecycle accepted")
	}
}
