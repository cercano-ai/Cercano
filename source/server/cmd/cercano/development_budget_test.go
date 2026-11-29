package main

import (
	"context"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

// Use the real prepared composition, with external dependencies bounded by the
// same fakes as the development graph tests. No provider or worker is executed.
func TestDevelopmentProductionBudgetStartup(t *testing.T) {
	for _, mode := range []string{"", "worker", "in_process"} {
		for _, enabled := range []bool{false, true} {
			name := mode
			if name == "" {
				name = "default"
			}
			if enabled {
				name += "/enabled"
			} else {
				name += "/disabled"
			}
			t.Run(name, func(t *testing.T) {
				o, auth := developmentProductionFixture(t)
				path := filepath.Join(o.State, "config.yaml")
				body, err := os.ReadFile(path)
				if err != nil {
					t.Fatal(err)
				}
				if mode != "" {
					body = append(body, []byte("execution_mode: "+mode+"\n")...)
				}
				if enabled {
					body = append(body, []byte("delegation:\n  extensions:\n    enabled: true\n")...)
				}
				if err := os.WriteFile(path, body, 0600); err != nil {
					t.Fatal(err)
				}
				srv, cleanup, err := newProductionDevelopmentHostWithDependencies(context.Background(), o, auth, enabledDevelopmentFakes(t, developmentProductionDependencies{}))
				if cleanup != nil {
					defer cleanup.Wait(context.Background())
				}
				if enabled && mode != "in_process" {
					if err == nil || !strings.Contains(err.Error(), "worker budget reviews are unsupported") {
						t.Fatalf("expected actionable unsupported-worker error, got %v", err)
					}
					if srv != nil {
						t.Fatal("unsupported startup exposed server")
					}
					return
				}
				if err != nil {
					t.Fatal(err)
				}
				if srv == nil || cleanup == nil {
					t.Fatal("missing prepared server/cleanup")
				}
				after, err := os.ReadFile(path)
				if err != nil || string(after) != string(body) {
					t.Fatalf("startup changed saved config: %v", err)
				}
			})
		}
	}
}

func TestDevelopmentInProcessRejectsNonPreparedPolicy(t *testing.T) {
	for _, policy := range []productionExecutionPolicy{
		{preparedInProcess: true},
		{legacy: true, preparedInProcess: true},
	} {
		if err := policy.validate(); err == nil || !strings.Contains(err.Error(), "requires prepared policy") {
			t.Fatalf("non-prepared embedded policy accepted: %v", err)
		}
	}
}
