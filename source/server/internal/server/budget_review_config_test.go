package server

import (
	"cercano/source/server/internal/dispatch"
	"cercano/source/server/internal/locus"
	"cercano/source/server/internal/worker"
	"cercano/source/server/pkg/config"
	"context"
	"strings"
	"testing"
	"time"
)

func TestBudgetReviewSavedStartupPolicy(t *testing.T) {
	for _, mode := range []string{"in_process", "worker", ""} {
		for _, enabled := range []bool{false, true} {
			t.Run(mode+map[bool]string{false: "/disabled", true: "/enabled"}[enabled], func(t *testing.T) {
				s, p := observabilityDispatchRig(t)
				eng := dispatch.NewEngine(func() dispatch.Providers { return dispatch.Providers{Open: p} }, func() locus.Mode { return locus.OpenOnly }, nil)
				s.SetDispatchEngine(eng)
				t.Cleanup(s.closeTaskManager)
				s.SetConfigPersistence("", config.Config{ExecutionMode: mode, Delegation: config.DelegationConfig{Extensions: config.DelegationExtensions{Enabled: enabled, LifetimeMultiplier: 3}}})
				s.selectExecutionMode(worker.SpawnPolicy{})
				err := s.ConfigureBudgetReviews()
				if enabled && mode != "in_process" {
					if err == nil || !strings.Contains(err.Error(), "in_process") {
						t.Fatalf("unsupported worker lacks actionable error: %v", err)
					}
				} else if err != nil {
					t.Fatal(err)
				}
			})
		}
	}
}

func TestBudgetReviewSavedWorkerSetterOrder(t *testing.T) {
	s, p := observabilityDispatchRig(t)
	eng := dispatch.NewEngine(func() dispatch.Providers { return dispatch.Providers{Open: p} }, func() locus.Mode { return locus.OpenOnly }, nil)
	s.SetDispatchEngine(eng)
	t.Cleanup(s.closeTaskManager)
	cfg := config.Config{ExecutionMode: "in_process", Delegation: config.DelegationConfig{Extensions: config.DelegationExtensions{Enabled: true}}}
	s.SetConfigPersistence("", cfg)
	if err := s.SelectExecutionMode(); err != nil {
		t.Fatal(err)
	}
	cfg.ExecutionMode = "worker"
	s.SetConfigPersistence("", cfg)
	if err := s.SelectExecutionMode(); err == nil {
		t.Fatal("enabled worker setter silently accepted")
	}
}

// Exercise the explicit post-runner startup hook, including composition roots
// that install a runner without going through SelectExecutionMode.
func TestConfigureBudgetReviewsStartup(t *testing.T) {
	for _, enabled := range []bool{false, true} {
		t.Run(map[bool]string{false: "disabled", true: "enabled"}[enabled], func(t *testing.T) {
			s, p := observabilityDispatchRig(t)
			eng := dispatch.NewEngine(func() dispatch.Providers { return dispatch.Providers{Open: p} }, func() locus.Mode { return locus.OpenOnly }, nil)
			eng.SetModelFor(func(bool, config.Tier) string { return "fixture" })
			s.SetDispatchEngine(eng)
			t.Cleanup(s.closeTaskManager)
			s.SetConfigPersistence("", config.Config{ExecutionMode: "in_process", Delegation: config.DelegationConfig{Extensions: config.DelegationExtensions{Enabled: enabled}}})
			if err := s.ConfigureBudgetReviews(); err != nil {
				t.Fatal(err)
			}
			ctx := context.Background()
			if err := s.persistSvc.Store().EnsureConversation(ctx, "parent", "", "fixture"); err != nil {
				t.Fatal(err)
			}
			_, _, release := s.beginTurn(ctx, "parent")
			defer release() // Keep automatic review consumption out of this startup check.
			m := s.budgetReviewManager()
			task, err := m.Launch(ctx, dispatch.Spec{ConversationID: "parent", Mode: dispatch.Agentic, RoutingTask: config.TaskReconnaissance, Task: "collect evidence", Tools: []string{"r_read"}, MaxIterations: 1})
			if err != nil {
				t.Fatal(err)
			}
			wait, cancel := context.WithTimeout(ctx, 2*time.Second)
			defer cancel()
			if enabled {
				for !m.PendingBudgetReviews("parent") {
					select {
					case <-wait.Done():
						t.Fatal("saved native opt-in did not activate reviews")
					case <-time.After(time.Millisecond):
					}
				}
				if _, err := m.Stop(ctx, "parent", task.ID); err != nil {
					t.Fatal(err)
				}
			} else {
				if _, err := m.Wait(wait, "parent", task.ID); err != nil {
					t.Fatal(err)
				}
				if m.PendingBudgetReviews("parent") {
					t.Fatal("disabled startup activated reviews")
				}
			}
		})
	}
}

func TestConfigureBudgetReviewsWithoutDispatch(t *testing.T) {
	for _, enabled := range []bool{false, true} {
		s, _ := newServerWithStore(t)
		s.SetConfigPersistence("", config.Config{Delegation: config.DelegationConfig{Extensions: config.DelegationExtensions{Enabled: enabled}}})
		err := s.ConfigureBudgetReviews()
		if enabled && (err == nil || !strings.Contains(err.Error(), "task manager unavailable")) {
			t.Fatalf("unsupported standalone startup: %v", err)
		}
		if !enabled && err != nil {
			t.Fatal(err)
		}
		if s.budgetReviewManager() != nil {
			t.Fatal("unsupported startup created task manager")
		}
	}
}
