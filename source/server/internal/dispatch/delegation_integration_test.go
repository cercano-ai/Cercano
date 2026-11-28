package dispatch

import (
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/locus"
	"cercano/source/server/internal/managedsettings"
	"cercano/source/server/internal/managedsettings/settingstest"
	"cercano/source/server/pkg/config"
	"context"
	v1 "github.com/bryancostanich/Cercano/source/enterpriseapi/v1"
	"testing"
)

func TestDelegationPolicyOrdinaryAndManaged(t *testing.T) {
	for _, managed := range []bool{false, true} {
		for _, task := range []config.Task{config.TaskInvestigation, config.TaskImplementation, config.TaskReconnaissance} {
			for _, custom := range []bool{false, true} {
				t.Run(string(task)+map[bool]string{false: "/ordinary", true: "/managed"}[managed]+map[bool]string{false: "/default", true: "/override"}[custom], func(t *testing.T) {
					p := &echoProvider{}
					tiers := inference.Tiers{Open: p, Cloud: p, ManagedRoute: func(context.Context, v1.Route, config.Destination) (inference.Candidate, error) {
						return inference.Candidate{Provider: p, IsCloud: true}, nil
					}}
					eng := NewEngine(func() inference.Tiers { return tiers }, func() locus.Mode { return locus.CloudPrimary }, nil)
					eng.SetModelFor(func(bool, config.Tier) string { return "model" })
					eng.SetTaskAssignment(func(config.Task) config.TaskAssignment {
						return config.TaskAssignment{Quality: config.CostEconomy, Destination: config.DestinationPrimary}
					})
					ctx := t.Context()
					if managed {
						snapshot := settingstest.Snapshot("company", "1", "")
						snapshot.Policy.TaskDefaults[0].Task = string(task)
						snapshot.Policy.TaskDefaults[0].Quality = "economy"
						ctx = managedsettings.WithSnapshot(ctx, snapshot)
					}
					spec := Spec{Mode: Agentic, RoutingTask: task, Task: "inspect", Tools: []string{"Read"}, ReadOnly: true}
					want := config.DelegationBudget{MaxIterations: 500, TokenBudget: 25_000_000}
					if task == config.TaskReconnaissance {
						want = config.DelegationBudget{MaxIterations: 200, TokenBudget: 1_000_000}
					}
					if custom {
						eng.SetDelegationConfig(func() config.DelegationConfig {
							return config.DelegationConfig{Global: config.DelegationBudget{MaxIterations: 9, TokenBudget: 900}, Classes: map[config.Task]config.DelegationBudget{task: {TokenBudget: 700}}}
						})
						spec.MaxIterations = 3
						want = config.DelegationBudget{MaxIterations: 3, TokenBudget: 700}
					}
					called := false
					eng.SetAgenticRunner(func(_ context.Context, s Spec, _ inference.Selection, _ string) (Result, error) {
						called = true
						if s.MaxIterations != want.MaxIterations || s.TokenBudget != want.TokenBudget {
							t.Fatalf("resolved %+v want %+v", s, want)
						}
						if !s.ReadOnly || len(s.Tools) != 1 || s.Tools[0] != "Read" {
							t.Fatalf("permissions changed: %+v", s)
						}
						return Result{}, nil
					})
					if _, err := eng.Dispatch(ctx, spec); err != nil {
						t.Fatal(err)
					}
					if !called {
						t.Fatal("runner not invoked")
					}
				})
			}
		}
	}
}
