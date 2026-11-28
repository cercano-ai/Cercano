package server

import (
	"cercano/source/server/internal/dispatch"
	"cercano/source/server/internal/locus"
	"cercano/source/server/pkg/config"
	"strings"
	"testing"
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
				err := s.SelectExecutionMode()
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
