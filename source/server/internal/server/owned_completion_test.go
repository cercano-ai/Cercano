package server

import (
	"context"
	"errors"
	"path/filepath"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
	persistsvc "cercano/source/server/internal/hostsvc/persistence"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/locus"
	"cercano/source/server/internal/runner"
	"cercano/source/server/pkg/config"
)

type ownedWakeRunner func(context.Context, runner.PersistFunc) (runner.Result, error)

func (f ownedWakeRunner) RunTurn(ctx context.Context, _ runner.Request, _ runner.EventSink, _ runner.PermissionRequester, persist runner.PersistFunc) (runner.Result, error) {
	return f(ctx, persist)
}

func preparedWakeFixture(t *testing.T, scheduling ...PreparedSchedulingFactory) (*Server, context.Context, broker.Owner, conversation.TaskStore) {
	t.Helper()
	return preparedWakeFixtureWithConfig(t, config.Config{OpenRuntime: "synthetic"}, scheduling...)
}

func preparedWakeFixtureWithConfig(t *testing.T, cfg config.Config, scheduling ...PreparedSchedulingFactory) (*Server, context.Context, broker.Owner, conversation.TaskStore) {
	t.Helper()
	var producers PreparedSchedulingFactory
	if len(scheduling) != 0 {
		producers = scheduling[0]
	}
	dir := t.TempDir()
	path := filepath.Join(dir, "fixture.db")
	if err := conversation.PrepareCoexistence(t.Context(), path); err != nil {
		t.Fatal(err)
	}
	s, err := NewPreparedServer(t.Context(), PreparedServerOptions{
		Scheduling:  producers,
		Coexistence: CoexistenceOptions{StorePath: path, Host: "A", Build: "A", Contract: conversation.CurrentCoexistenceDeclaration(), Reload: func(context.Context, conversation.Store, *conversation.Ownership) error { return nil }, CloseParticipation: func(context.Context) error { return nil }},
		Config:      cfg, ConfigPath: filepath.Join(dir, "never-read"), RoutingPath: filepath.Join(dir, "routing"), FailurePath: filepath.Join(dir, "failures"),
		Agent: func(st conversation.Store) (*agent.Agent, error) {
			return agent.NewAgent(nil, nil, agent.WithPersistentStore(st)), nil
		},
	}, nil, nil, nil, nil)
	if err != nil {
		t.Fatal(err)
	}
	var cap *conversation.Ownership
	// The fixture owns the full server, including diagnostic writers. Drain
	// producers and close server resources before releasing ownership/store;
	// register now so later setup failures also run the same teardown.
	t.Cleanup(func() {
		if err := s.Shutdown(); err != nil {
			t.Errorf("shutdown prepared fixture: %v", err)
		}
		if cap != nil {
			_ = cap.Close()
		}
		_ = s.coexistence.store.Close()
	})
	engine := dispatch.NewEngine(func() inference.Tiers { return inference.Tiers{Open: ownedSyntheticProvider{}} }, func() locus.Mode { return locus.Mode("local") }, nil)
	engine.SetAgenticRunner(func(context.Context, dispatch.Spec, inference.Selection, string) (dispatch.Result, error) {
		return dispatch.Result{Text: "child finished"}, nil
	})
	s.toolSvc.SetEngine(engine)
	owner, err := s.Retain(t.Context(), "parent")
	if err != nil {
		t.Fatal(err)
	}
	cap = s.coexistence.owners["parent"]
	ctx := WithPreparedTaskOwnership(conversation.WithOwnership(t.Context(), cap), owner, cap)
	if err := s.persistSvc.Store().EnsureConversation(ctx, "parent", "", "fixture"); err != nil {
		t.Fatal(err)
	}
	if !s.ensureTaskManager() {
		t.Fatal("manager")
	}
	tasks := s.persistSvc.Store().(conversation.TaskStore)
	record := conversation.TaskRecord{ID: "one", ParentID: "parent", ChildID: "child", Status: "accepted", CreatedAt: time.Now(), UpdatedAt: time.Now()}
	if err := tasks.InsertTask(ctx, record); err != nil {
		t.Fatal(err)
	}
	record.Status = "completed"
	if ok, err := tasks.FinishTask(ctx, record); err != nil || !ok {
		t.Fatal(ok, err)
	}
	return s, ctx, owner, tasks
}

func TestPreparedOwnedCompletionQueue(t *testing.T) {
	for _, mode := range []string{"ack", "failed-write", "failed-ack"} {
		t.Run(mode, func(t *testing.T) {
			fail := mode != "ack"
			s, ctx, owner, tasks := preparedWakeFixture(t)
			ackCalled := make(chan struct{})
			if mode == "failed-ack" {
				s.persistSvc = ackFailureService{Service: s.persistSvc, store: ackFailureStore{phase4CompletionStore: tasks.(phase4CompletionStore), called: ackCalled}}
			}
			entered, finish := make(chan struct{}), make(chan struct{})
			s.inProcessRunner = ownedWakeRunner(func(runctx context.Context, persist runner.PersistFunc) (runner.Result, error) {
				if _, err := s.resolvePreparedTaskOwner(runctx, "parent"); err != nil {
					t.Error(err)
				}
				close(entered)
				select {
				case <-finish:
				case <-time.After(5 * time.Second):
					return runner.Result{}, errors.New("runner barrier timed out")
				}
				if mode == "failed-write" {
					persistsvc.ReportWriteFailure(runctx, errors.New("write failed"))
				} else {
					persist(llm.Message{Role: llm.RoleAssistant, Blocks: []llm.Block{{Type: llm.BlockText, Text: "handled"}}})
				}
				return runner.Result{FinalText: "handled", Model: "fixture"}, nil
			})
			if err := s.notifyOwnedTaskChange(ctx, owner, "parent"); err != nil {
				t.Fatal(err)
			}
			select {
			case <-entered:
			case <-time.After(5 * time.Second):
				t.Fatal("runner not entered", s.coexistence.admission.Snapshot(owner))
			}
			if err := s.ReleaseRetained(ctx, owner, nil); !errors.Is(err, broker.ErrAdmissionBusy) {
				t.Fatalf("queued callback did not block: %v", err)
			}
			close(finish)
			joined := make(chan struct{})
			go func() { s.taskWakeWG.Wait(); close(joined) }()
			select {
			case <-joined:
			case <-time.After(5 * time.Second):
				t.Fatal("wake did not join", s.coexistence.admission.Snapshot(owner))
			}
			if mode == "failed-ack" {
				select {
				case <-ackCalled:
				default:
					t.Fatal("ack fault not reached")
				}
			}
			pending, err := tasks.PendingTasks(ctx, "parent")
			if err != nil {
				t.Fatal(err)
			}
			if fail {
				if len(pending) != 1 || !pending[0].WakeClaimed {
					t.Fatal(pending)
				}
				if err := s.ReleaseRetained(ctx, owner, nil); !errors.Is(err, broker.ErrAdmissionBusy) {
					t.Fatalf("failure lost blocker: %v", err)
				}
			} else {
				if len(pending) != 0 {
					t.Fatal(pending)
				}
				if err := s.ReleaseRetained(ctx, owner, nil); err != nil {
					t.Fatal(err)
				}
			}
		})
	}
}
func TestPreparedOwnedCompletionBusyAndStale(t *testing.T) {
	s, ctx, owner, tasks := preparedWakeFixture(t)
	_, _, release := s.beginTurn(ctx, "parent")
	s.inProcessRunner = ownedWakeRunner(func(context.Context, runner.PersistFunc) (runner.Result, error) {
		t.Error("busy/stale ran")
		return runner.Result{}, nil
	})
	if err := s.notifyOwnedTaskChange(ctx, owner, "parent"); err != nil {
		t.Fatal(err)
	}
	s.taskWakeWG.Wait()
	release()
	pending, err := tasks.PendingTasks(ctx, "parent")
	if err != nil || len(pending) != 1 || pending[0].WakeClaimed {
		t.Fatal(pending, err)
	}
	if err := s.ReleaseRetained(ctx, owner, nil); err != nil {
		t.Fatal(err)
	}
	if _, err := s.Retain(ctx, "parent"); err != nil {
		t.Fatal(err)
	}
	if err := s.notifyOwnedTaskChange(ctx, owner, "parent"); !errors.Is(err, broker.ErrAdmissionStale) {
		t.Fatal(err)
	}
	pending, err = tasks.PendingTasks(ctx, "parent")
	if err != nil || len(pending) != 1 || pending[0].WakeClaimed {
		t.Fatal(pending, err)
	}
}

// Override only acknowledgement; all claims and terminal writes use the real
// prepared store and its exact capability checks.
type ackFailureStore struct {
	phase4CompletionStore
	called chan struct{}
}

func (s ackFailureStore) HandleTaskNotificationResult(context.Context, string, string) conversation.StorageResult {
	close(s.called)
	return conversation.NewStorageResult(conversation.OutcomeUnknown, errors.New("ack failed"))
}

type ackFailureService struct {
	persistsvc.Service
	store conversation.Store
}

func (s ackFailureService) Store() conversation.Store { return s.store }

type ownedSyntheticProvider struct{ inference.Provider }

func (ownedSyntheticProvider) Name() string                         { return "synthetic" }
func (ownedSyntheticProvider) Capabilities() inference.Capabilities { return inference.Capabilities{} }
func (ownedSyntheticProvider) Chat(context.Context, inference.Call) (inference.Result, error) {
	return inference.Result{}, nil
}

func TestPreparedOwnedManagerCallback(t *testing.T) {
	s, ctx, owner, tasks := preparedWakeFixture(t)
	// Remove the fixture notice: this wake must originate in the lazy manager.
	if err := tasks.HandleTaskNotification(ctx, "parent", "one"); err != nil {
		t.Fatal(err)
	}
	entered, finish := make(chan struct{}), make(chan struct{})
	s.inProcessRunner = ownedWakeRunner(func(ctx context.Context, persist runner.PersistFunc) (runner.Result, error) {
		close(entered)
		<-finish
		persist(llm.Message{Role: llm.RoleAssistant, Blocks: []llm.Block{{Type: llm.BlockText, Text: "handled"}}})
		return runner.Result{FinalText: "handled", Model: "fixture"}, nil
	})
	task, err := s.taskManager.Launch(ctx, dispatch.Spec{ConversationID: "parent", Task: "synthetic child"})
	if err != nil {
		t.Fatal(err)
	}
	<-entered
	if err := s.ReleaseRetained(ctx, owner, nil); !errors.Is(err, broker.ErrAdmissionBusy) {
		t.Fatal(err)
	}
	close(finish)
	if _, err := s.taskManager.Wait(ctx, "parent", task.ID); err != nil {
		t.Fatal(err)
	}
	s.taskManager.Close(ctx) // wait for the synchronous task completion callback too
	s.taskWakeWG.Wait()
	pending, err := tasks.PendingTasks(ctx, "parent")
	if err != nil || len(pending) != 0 {
		t.Fatal(pending, err)
	}
	if err := s.ReleaseRetained(ctx, owner, nil); err != nil {
		t.Fatal(err)
	}
}

// Intentionally expose only the legacy methods. SQLite still performs the
// operation, but its bool/error projection is not scoped transaction evidence.
type legacyWakeStore struct {
	conversation.Store
	conversation.TaskStore
}

func TestScopedLegacyWake(t *testing.T) {
	for _, operation := range []string{"claim", "ack"} {
		for _, refuse := range []bool{false, true} {
			name := "registered"
			if refuse {
				name = "registration-refused"
			}
			t.Run(operation+"/"+name, func(t *testing.T) {
				s, owned, _, tasks := preparedWakeFixture(t)
				legacy := legacyWakeStore{s.persistSvc.Store(), tasks}
				ctx := persistsvc.WithWriteFailure(owned, nil)
				registrations, reports := 0, 0
				ctx = conversation.WithForegroundAccounting(ctx, &conversation.ForegroundAccounting{BeginWrite: func(policy conversation.WritePolicy) (func(conversation.StorageResult) error, error) {
					registrations++
					want := conversation.RequireWrite
					if operation == "ack" {
						want = conversation.AbandonBeforeEntry
					}
					if policy != want {
						t.Fatalf("policy %v, want %v", policy, want)
					}
					if refuse {
						return nil, broker.ErrAdmissionClosed
					}
					return func(r conversation.StorageResult) error {
						reports++
						if r.Err != nil || r.Evidence() != conversation.OutcomeUnknown {
							t.Fatalf("legacy evidence %v / %v", r.Evidence(), r.Err)
						}
						return nil
					}, nil
				}})
				if operation == "claim" {
					_, batch := claimCompletionBatch(ctx, legacy, "parent", []conversation.TaskRecord{{ID: "one"}}, false)
					if len(batch) != 0 {
						t.Fatal("unproven claim authorized inference")
					}
				} else {
					if claimed, err := tasks.ClaimTaskWake(owned, "parent", "one"); err != nil || !claimed {
						t.Fatal(claimed, err)
					}
					s.persistSvc = ackFailureService{Service: s.persistSvc, store: legacy}
					s.handleCompletionBatch(ctx, "parent", []completionNotice{{TaskID: "one"}})
					if persistsvc.WriteFailure(ctx) == nil {
						t.Fatal("unproven ack reported success")
					}
				}
				if registrations != 1 || (refuse && reports != 0) || (!refuse && reports != 1) {
					t.Fatalf("registration=%d reports=%d", registrations, reports)
				}
				rows, err := tasks.PendingTasks(owned, "parent")
				if err != nil {
					t.Fatal(err)
				}
				if operation == "claim" {
					if len(rows) != 1 || rows[0].WakeClaimed == refuse {
						t.Fatalf("claim state: %+v", rows)
					}
				} else if (refuse && (len(rows) != 1 || !rows[0].WakeClaimed)) || (!refuse && len(rows) != 0) {
					t.Fatalf("ack state: %+v", rows)
				}
			})
		}
	}
}
