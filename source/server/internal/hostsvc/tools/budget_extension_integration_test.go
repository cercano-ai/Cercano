package tools

import (
	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/llm"
	"context"
	"encoding/json"
	"fmt"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"cercano/source/server/internal/capabilities"
	"cercano/source/server/internal/capabilities/agentadapter"
	"cercano/source/server/internal/capabilities/builtins"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/locus"
	"cercano/source/server/internal/managedsettings"
	"cercano/source/server/internal/managedsettings/settingstest"
	"cercano/source/server/internal/taskrun"
	"cercano/source/server/pkg/config"
	v1 "github.com/bryancostanich/Cercano/source/enterpriseapi/v1"
)

func TestBudgetExtensionDispatchIntegration(t *testing.T) {
	for _, managed := range []bool{false, true} {
		for _, action := range []string{"early", "early_stop", "approve", "decline", "stop", "duplicate", "stop_race", "restrict", "ceiling", "tokens", "reopen"} {
			t.Run(map[bool]string{false: "ordinary/", true: "managed/"}[managed]+action, func(t *testing.T) {
				path := t.TempDir() + "/tasks.db"
				store, err := conversation.Open(path)
				if err != nil {
					t.Fatal(err)
				}
				defer store.Close()
				if err = store.EnsureConversation(t.Context(), "parent", "", "model"); err != nil {
					t.Fatal(err)
				}
				p := &historyProbeProvider{name: "cloud", answer: "config.go:42 configuration evidence"}
				if strings.HasPrefix(action, "early") {
					p.early = true
				}
				if action == "ceiling" {
					p.batches = 6
				}
				svc := New(nil, nil, func() conversation.Store { return store }, nil)
				reg := historyProbeRegistry()
				var executed atomic.Int32
				reg = agenttools.NewRegistry()
				for _, name := range []string{"Read", "Grep"} {
					reg.MustRegister(budgetCountTool{historyProbeTool{permStub{name, agenttools.PermR}}, &executed})
				}
				reg.MustRegister(agentadapter.AsTool(builtins.GetSharedSkill(), "", capabilities.Services{}))
				svc.SetRegistry(reg)
				var restricted atomic.Bool
				svc.SetDispatchProfile(func(context.Context, string) (agent.Profile, error) {
					if restricted.Load() {
						return agent.Profile{Name: "host-revoked", AllowedTiers: map[llm.Permission]bool{llm.PermR: false}}, nil
					}
					return agent.Profile{}, nil
				})
				installTestFailureLog(t, svc)
				tiers := inference.Tiers{Cloud: p, Open: p, ManagedRoute: func(context.Context, v1.Route, config.Destination) (inference.Candidate, error) {
					return inference.Candidate{Provider: p, IsCloud: true}, nil
				}}
				eng := dispatch.NewEngine(func() inference.Tiers { return tiers }, func() locus.Mode { return locus.CloudPrimary }, nil)
				eng.SetModelFor(func(bool, config.Tier) string { return "model" })
				eng.SetTaskAssignment(func(config.Task) config.TaskAssignment {
					return config.TaskAssignment{Quality: config.CostEconomy, Destination: config.DestinationPrimary}
				})
				eng.SetDelegationConfig(func() config.DelegationConfig {
					if strings.HasPrefix(action, "early") {
						return config.DelegationConfig{Global: config.DelegationBudget{MaxIterations: 10, TokenBudget: 1000}}
					}
					if action == "tokens" {
						p.usage = 10
						return config.DelegationConfig{Global: config.DelegationBudget{MaxIterations: 10, TokenBudget: 10}}
					}
					return config.DelegationConfig{Global: config.DelegationBudget{MaxIterations: 1, TokenBudget: 1000}}
				})
				svc.SetEngine(eng)
				m, err := taskrun.New(store.(conversation.TaskStore), eng.Dispatch, nil)
				if err != nil {
					t.Fatal(err)
				}
				defer m.Close(context.Background())
				if err = m.EnableBudgetExtensions(func(_ context.Context, parent string) bool { return parent == "parent" }); err != nil {
					t.Fatal(err)
				}
				parent, cancel := context.WithCancel(t.Context())
				defer cancel()
				if managed {
					snapshot := settingstest.Snapshot("company", "1", "")
					snapshot.Policy.TaskDefaults[0].Task = string(config.TaskInvestigation)
					parent = managedsettings.WithSnapshot(parent, snapshot)
				}
				accepted, err := m.Launch(parent, dispatch.Spec{Mode: dispatch.Agentic, RoutingTask: config.TaskInvestigation, ConversationID: "parent", Task: "Read configuration", Tools: []string{"Read", "Grep"}})
				if err != nil {
					t.Fatal(err)
				}
				ctx, cancelWait := context.WithTimeout(t.Context(), 5*time.Second)
				defer cancelWait()
				pauseStore := store.(conversation.SafePauseStore)
				awaitPause := func() taskrun.SafePause {
					t.Helper()
					for {
						raw, e := pauseStore.LoadSafePause(ctx, "parent", accepted.ID)
						if e == nil && len(raw) > 0 {
							p, e := taskrun.DecodeSafePause(raw)
							if e == nil && p.Ledger.Pending != nil {
								return p
							}
						}
						select {
						case <-ctx.Done():
							t.Fatal("no durable budget pause", ctx.Err())
							return taskrun.SafePause{}
						case <-time.After(time.Millisecond):
						}
					}
				}
				pause := awaitPause()
				if action == "reopen" {
					reopened, openErr := conversation.Open(path)
					if openErr != nil {
						t.Fatal(openErr)
					}
					defer reopened.Close()
					recovered, recoverErr := taskrun.New(reopened.(conversation.TaskStore), eng.Dispatch, nil)
					if recoverErr != nil {
						t.Fatal(recoverErr)
					}
					defer recovered.Close(context.Background())
					r, _ := recovered.BindBudgetReviewer("parent")
					if e := r.Decide(ctx, accepted.ID, pause.Ledger.Pending.ID, true); e == nil || !strings.Contains(e.Error(), "not rehydrated") {
						t.Fatalf("unsafe recovery: %v", e)
					}
					raw, e := reopened.(conversation.SafePauseStore).LoadSafePause(ctx, "parent", accepted.ID)
					if e != nil {
						t.Fatal(e)
					}
					saved, e := taskrun.DecodeSafePause(raw)
					if e != nil || saved.Ledger.Pending == nil {
						t.Fatalf("recovered pause lost: %v", e)
					}
				}
				cancel() // parent cancellation must not cancel the paused child
				reviewer, _ := m.BindBudgetReviewer("parent")
				for _, wrong := range []string{"other", accepted.ChildID} {
					r, _ := m.BindBudgetReviewer(wrong)
					if e := r.Decide(ctx, accepted.ID, pause.Ledger.Pending.ID, true); e == nil {
						t.Fatal("unauthorized decision")
					}
				}
				switch action {
				case "early":
					if pause.Ledger.Usage.Iterations != 1 || pause.Ledger.Allowed.Iterations != 10 || !strings.Contains(pause.Ledger.Pending.Evidence, "need verification") {
						t.Fatalf("not early: %+v", pause.Ledger)
					}
					if err = reviewer.Decide(ctx, accepted.ID, pause.Ledger.Pending.ID, true); err != nil {
						t.Fatal(err)
					}
				case "stop", "early_stop":
					if _, err = m.Stop(ctx, "parent", accepted.ID); err != nil {
						t.Fatal(err)
					}
					if err = reviewer.Decide(ctx, accepted.ID, pause.Ledger.Pending.ID, true); err == nil {
						t.Fatal("approval after stop")
					}
				case "stop_race":
					var wg sync.WaitGroup
					wg.Add(2)
					go func() { defer wg.Done(); _ = reviewer.Decide(ctx, accepted.ID, pause.Ledger.Pending.ID, true) }()
					go func() { defer wg.Done(); _, _ = m.Stop(ctx, "parent", accepted.ID) }()
					wg.Wait()
				case "ceiling":
					for i := 1; i < 5; i++ {
						if pause.Ledger.Allowed.Iterations != int64(i) {
							t.Fatalf("allowance=%+v", pause.Ledger)
						}
						old := pause.Ledger.Pending.ID
						if err = reviewer.Decide(ctx, accepted.ID, old, true); err != nil {
							t.Fatal(err)
						}
						if i < 4 {
							for {
								next := awaitPause()
								if next.Ledger.Pending.ID != old {
									pause = next
									break
								}
								time.Sleep(time.Millisecond)
							}
						}
					}
				case "decline":
					if err = reviewer.Decide(ctx, accepted.ID, pause.Ledger.Pending.ID, false); err != nil {
						t.Fatal(err)
					}
				default:
					if action == "duplicate" {
						var wg sync.WaitGroup
						var mu sync.Mutex
						wins := 0
						for i := 0; i < 8; i++ {
							wg.Add(1)
							go func() {
								defer wg.Done()
								if reviewer.Decide(ctx, accepted.ID, pause.Ledger.Pending.ID, true) == nil {
									mu.Lock()
									wins++
									mu.Unlock()
								}
							}()
						}
						wg.Wait()
						if wins != 1 {
							t.Fatalf("claims=%d", wins)
						}
					} else if action == "restrict" {
						restricted.Store(true)
						if err = reviewer.Decide(ctx, accepted.ID, pause.Ledger.Pending.ID, true); err != nil {
							t.Fatal(err)
						}
					} else if err = reviewer.Decide(ctx, accepted.ID, pause.Ledger.Pending.ID, true); err != nil {
						t.Fatal(err)
					}
					if action == "restrict" {
						restricted.Store(true)
					}
					// Second exhausted segment must retain the first segment's allowance/usage.
					for {
						next := awaitPause()
						if next.Ledger.Pending.ID != pause.Ledger.Pending.ID {
							pause = next
							break
						}
						time.Sleep(time.Millisecond)
					}
					if action == "tokens" {
						if pause.Ledger.Allowed.Tokens != 20 || pause.Ledger.Usage.Tokens != 20 || pause.Ledger.Ceiling.Tokens != 50 {
							t.Fatalf("noncumulative tokens: %+v", pause.Ledger)
						}
					} else if pause.Ledger.Allowed.Iterations != 2 || pause.Ledger.Usage.Iterations != 2 || pause.Ledger.Ceiling.Iterations != 5 {
						t.Fatalf("noncumulative ledger: %+v", pause.Ledger)
					}
					if err = reviewer.Decide(ctx, accepted.ID, pause.Ledger.Pending.ID, true); err != nil {
						t.Fatal(err)
					}
				}
				record, err := m.Wait(ctx, "parent", accepted.ID)
				if err != nil {
					t.Fatal(err)
				}
				var result dispatch.Result
				if err = json.Unmarshal(record.ResultJSON, &result); err != nil {
					t.Fatal(err)
				}
				if action == "early" {
					if result.Termination != "completed" || executed.Load() != 3 || len(p.requests) != 3 {
						t.Fatalf("early replay or resume failure: %+v calls=%d", result, executed.Load())
					}
				} else if action == "approve" || action == "duplicate" || action == "restrict" || action == "tokens" || action == "reopen" {
					if result.Termination != "completed" {
						t.Fatalf("%+v", result)
					}
					assertHistoryFormat(t, p, true)
					wantExecuted := int32(2)
					if action == "restrict" {
						wantExecuted = 1
					}
					if executed.Load() != wantExecuted {
						t.Fatalf("completed calls replayed or restrictions bypassed: executed=%d want=%d", executed.Load(), wantExecuted)
					}
					if action == "restrict" && !strings.Contains(fmt.Sprint(p.requests[2].Messages), "host-revoked") && !strings.Contains(fmt.Sprint(p.requests[2].Messages), "dispatch-current") {
						t.Fatal("current host restriction not applied to pending call")
					}
					if result.SubConversationID != accepted.ChildID {
						t.Fatalf("child changed: %+v", result)
					}
				} else if action == "ceiling" {
					if result.Termination != "budget_extension_terminal" || len(p.requests) != 5 {
						t.Fatalf("ceiling not terminal: %+v", result)
					}
				} else if action == "decline" {
					if result.Termination != "budget_extension_terminal" {
						t.Fatalf("decline not terminal: %+v", result)
					}
				} else if action == "stop" || action == "stop_race" || action == "early_stop" {
					if record.Status != "stopped" {
						t.Fatalf("stop lost: %+v", record)
					}
				}
				wantGrants := 2
				if managed {
					wantGrants++
				}
				if len(result.GrantedTools) != wantGrants {
					t.Fatalf("grants changed: %+v", result)
				}
			})
		}
	}
}

// Count execution, not merely history entries: a replayed read is still a bug.
type budgetCountTool struct {
	historyProbeTool
	executed *atomic.Int32
}

func (t budgetCountTool) Execute(ctx context.Context, args json.RawMessage) (*agenttools.Result, error) {
	t.executed.Add(1)
	return t.historyProbeTool.Execute(ctx, args)
}
