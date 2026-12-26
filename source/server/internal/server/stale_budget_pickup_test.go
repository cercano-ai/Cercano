package server

import (
	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/runner"
	"cercano/source/server/internal/taskrun"
	"cercano/source/server/pkg/config"
	"context"
	"encoding/json"
	"errors"
	"google.golang.org/grpc/metadata"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

// Compare acquisition by an already-running destination with a foreground release
// on the launching manager. Only the first notifier substitutes an old epoch.
func TestStaleBudgetPickup(t *testing.T) {
	for _, mode := range []string{"passive_retain", "busy_retain", "foreground_release_control"} {
		t.Run(mode, func(t *testing.T) {
			ctx, cancel := context.WithTimeout(t.Context(), 10*time.Second)
			defer cancel()
			path := filepath.Join(t.TempDir(), "coexist.db")
			if err := conversation.PrepareCoexistence(ctx, path); err != nil {
				t.Fatal(err)
			}
			var reads atomic.Int32
			provider := &scriptedProvider{caps: inference.Capabilities{SupportsTools: true}, scripts: [][]llm.Block{
				{{Type: llm.BlockToolUse, ToolUseID: "read-once", ToolName: "Read", ToolInput: json.RawMessage(`{}`)}},
				{{Type: llm.BlockText, Text: "finished after recovery"}},
			}}
			var reviews atomic.Int32
			var wantTask, wantID string
			hostServer := func(host string) *Server {
				dir := t.TempDir()
				s, err := NewPreparedDurableServer(t.Context(), PreparedServerOptions{
					Coexistence: CoexistenceOptions{StorePath: path, Host: host, Build: host, Contract: conversation.CurrentCoexistenceDeclaration(), CloseParticipation: func(context.Context) error { return nil }},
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
				s.inProcessRunner = completionProbeRunner{run: func(c context.Context, req runner.Request, _ runner.PermissionRequester) (runner.Result, error) {
					if req.BudgetReview != nil {
						reviews.Add(1)
						cap, e := s.resolvePreparedTaskOwner(c, "parent")
						if e != nil || cap.HostInstance() != host {
							t.Error("wrong delivery capability", e)
						}
						if !strings.Contains(req.Input, `"task_id":"`+wantTask+`"`) || !strings.Contains(req.Input, `"id":"`+wantID+`"`) {
							t.Errorf("unexpected review: %s", req.Input)
						}
					}
					return runner.Result{Model: "fixture"}, nil
				}}
				return s
			}
			a := hostServer("A")
			b := hostServer("B")
			if err := b.EnableBudgetReviews(); err != nil {
				t.Fatal(err)
			}
			retain := func(s *Server) (broker.Owner, context.Context) {
				o, e := s.Retain(ctx, "parent")
				if e != nil {
					t.Fatal(e)
				}
				cap := s.coexistence.owners["parent"]
				return o, WithPreparedTaskOwnership(conversation.WithOwnership(ctx, cap), o, cap)
			}
			old, stale := retain(a)
			if err := a.ReleaseRetained(ctx, old, nil); err != nil {
				t.Fatal(err)
			}
			current, live := retain(a)
			if old == current {
				t.Fatal("epoch did not change")
			}
			if err := a.coexistence.store.EnsureConversation(live, "parent", "", "fixture"); err != nil {
				t.Fatal(err)
			}
			if !a.canReviewBudgetParent(live, "parent") {
				t.Fatal("parent ineligible")
			}
			rejected := make(chan error, 1)
			m := a.taskManager
			if e := m.EnableBudgetReviews(func(_ context.Context, o broker.Owner, parent string) error {
				if o != current {
					t.Error("wrong launch owner")
				}
				err := a.notifyOwnedTaskChange(stale, old, parent)
				rejected <- err
				return err
			}, a.canReviewBudgetParent); e != nil {
				t.Fatal(e)
			}
			task, e := m.Launch(live, dispatch.Spec{ConversationID: "parent", Mode: dispatch.Agentic, Task: "read evidence", Tools: []string{"Read"}})
			if e != nil {
				t.Fatal(e)
			}
			select {
			case err := <-rejected:
				if !errors.Is(err, broker.ErrAdmissionStale) {
					t.Fatal("stale callback:", err)
				}
			case <-ctx.Done():
				t.Fatalf("first notification for %s: %v", task.ID, ctx.Err())
			}
			saved := func(s *Server, c context.Context) string {
				rec, e := s.coexistence.store.(conversation.TaskStore).GetTask(c, "parent", task.ID)
				if e != nil || rec.Status != "safe_paused" {
					t.Fatalf("status=%s err=%v", rec.Status, e)
				}
				raw, e := s.coexistence.store.(conversation.SafePauseStore).LoadSafePause(c, "parent", task.ID)
				if e != nil {
					t.Fatal(e)
				}
				p, e := taskrun.DecodeSafePause(raw)
				if e != nil || p.Ledger.Pending == nil || p.Ledger.Pending.ID == "" || p.Ledger.LastDecision != nil || p.Ledger.Allowed != p.Ledger.Original {
					t.Fatalf("unexpected pause: %v %+v", e, p.Ledger)
				}
				return p.Ledger.Pending.ID
			}
			wantTask, wantID = task.ID, saved(a, live)
			if reviews.Load() != 0 || !m.PendingBudgetReviews("parent") {
				t.Fatal("stale callback consumed review")
			}
			t.Logf("stale rejected; saved %s/%s; no grant", wantTask, wantID)
			if mode != "foreground_release_control" {
				if e := a.closeTaskManagerContext(ctx); e != nil {
					t.Fatal(e)
				}
				if e := a.ReleaseRetained(ctx, current, nil); e != nil {
					t.Fatal(e)
				}
				sibling, e := b.Retain(ctx, "sibling")
				if e != nil {
					t.Fatal(e)
				}
				b.taskWakeWG.Wait()
				if b.taskManager.PendingBudgetReviews("parent") || reviews.Load() != 0 {
					t.Fatal("sibling retain picked up parent review")
				}
				if e := b.ReleaseRetained(ctx, sibling, nil); e != nil {
					t.Fatal(e)
				}
				// Let a real destination foreground turn win the lease before the
				// initial owned wake attempts delivery.
				gate := make(chan struct{})
				if mode == "busy_retain" {
					b.SetBackgroundWorkAdmission(func(c context.Context) (context.Context, func(), error) {
						if c.Value(ownedCompletionKey{}) != nil {
							select {
							case <-gate:
							case <-ctx.Done():
								return nil, nil, ctx.Err()
							}
						}
						return c, func() {}, nil
					})
				}
				owner, dest := retain(b)
				if _, e := b.Retain(ctx, "parent"); !errors.Is(e, broker.ErrAdmissionBusy) {
					t.Fatalf("duplicate retain: %v", e)
				}
				if mode == "busy_retain" {
					bound := metadata.NewIncomingContext(ctx, metadata.Pairs("cercano-host-instance", owner.Host, "cercano-conversation-id", "parent", "cercano-ownership-epoch", owner.Epoch, "cercano-terminal-attachment", "busy"))
					c, w, e := b.beginForeground(bound, "parent")
					if e != nil {
						t.Fatal(e)
					}
					defer w.finish()
					_, release := b.foregroundAgentTurn(c, "parent", w)
					close(gate)
					b.taskWakeWG.Wait()
					if reviews.Load() != 0 || !b.taskManager.PendingBudgetReviews("parent") || saved(b, dest) != wantID {
						t.Fatal("busy wake consumed recovered request")
					}
					release()
				}
				b.taskWakeWG.Wait()
				if reviews.Load() == 0 && saved(b, dest) != wantID {
					t.Fatal("request changed on transfer")
				}
			} else {
				// Exercise the real foreground release hook on the still-live manager, not a passive reload.
				bound := metadata.NewIncomingContext(ctx, metadata.Pairs("cercano-host-instance", current.Host, "cercano-conversation-id", "parent", "cercano-ownership-epoch", current.Epoch, "cercano-terminal-attachment", "control"))
				c, w, e := a.beginForeground(bound, "parent")
				if e != nil {
					t.Fatal(e)
				}
				defer w.finish()
				_, release := a.foregroundAgentTurn(c, "parent", w)
				release()
				a.taskWakeWG.Wait()
				if _, e := m.Wait(live, "parent", task.ID); e != nil {
					t.Fatal(e)
				}
				a.taskWakeWG.Wait()
				rec, e := a.coexistence.store.(conversation.TaskStore).GetTask(live, "parent", task.ID)
				if e != nil || !strings.Contains(rec.Error, "review ended without a decision") {
					t.Fatalf("control terminal status=%s error=%q err=%v", rec.Status, rec.Error, e)
				}
			}
			if reads.Load() != 1 || provider.calls != 1 {
				t.Fatalf("child replay: reads=%d calls=%d", reads.Load(), provider.calls)
			}
			// The fixture runner never records a budget_decide decision, so every
			// review turn is a miss: the batch is re-offered until the bounded
			// re-offer limit, then the still-undecided request is declined as
			// review_undecided exactly as the old single-offer path did at miss 1.
			if n := reviews.Load(); n != taskrun.MaxReviewOffers {
				t.Fatalf("%s: same-request review deliveries=%d, want %d", mode, n, taskrun.MaxReviewOffers)
			}
			t.Logf("same-request deliveries=%d; child declined at the re-offer bound, not resumed", reviews.Load())
		})
	}
}
