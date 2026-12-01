package server

import (
	"context"
	"database/sql"
	"errors"
	"fmt"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
	"cercano/source/server/pkg/config"
	pb "cercano/source/server/pkg/proto"
)

type phase4CompletionStore interface {
	conversation.Store
	conversation.TaskStore
	conversation.DispatchEventStore
	ClaimTaskWakeResult(context.Context, string, string) (bool, conversation.StorageResult)
	HandleTaskNotificationResult(context.Context, string, string) conversation.StorageResult
}

type phase4CompletionAckGate struct {
	phase4CompletionStore
	entered           chan conversation.StorageResult
	proceed           chan struct{}
	cancelBeforeEntry bool
	loseResponse      bool
}

func (s phase4CompletionAckGate) HandleTaskNotificationResult(ctx context.Context, parent, id string) conversation.StorageResult {
	if s.cancelBeforeEntry {
		canceled, cancel := context.WithCancel(ctx)
		cancel()
		ctx = canceled
	}
	result := s.phase4CompletionStore.HandleTaskNotificationResult(ctx, parent, id)
	s.entered <- result
	<-s.proceed
	if s.loseResponse && result.Evidence() == conversation.OutcomeCommitted {
		return conversation.NewStorageResult(conversation.OutcomeUnknown, errors.New("injected lost acknowledgement response"))
	}
	return result
}

func TestPhase4CompletionWakeSQLite(t *testing.T) {
	for _, mode := range []string{"committed", "pre-canceled", "commit-failed", "lost-response"} {
		t.Run(mode, func(t *testing.T) {
			s, owned, owner, _ := preparedWakeFixtureWithConfig(t, config.Config{OpenRuntime: "synthetic", CloudModel: "fixture"})
			ctx, cancel := context.WithTimeout(t.Context(), 10*time.Second)
			defer cancel()
			options := s.coexistence.options
			ambiguous := mode == "commit-failed" || mode == "lost-response"
			capability := s.coexistence.owners[owner.Conversation]
			if mode == "commit-failed" {
				db, err := sql.Open("sqlite", options.StorePath)
				if err != nil {
					t.Fatal(err)
				}
				defer db.Close()
				_, err = db.ExecContext(ctx, `CREATE TABLE completion_fk_parent (id INTEGER PRIMARY KEY);
     CREATE TABLE completion_fk_child (id INTEGER REFERENCES completion_fk_parent(id) DEFERRABLE INITIALLY DEFERRED);
     CREATE TRIGGER completion_commit_failure AFTER UPDATE OF notification_pending ON delegated_tasks
     WHEN NEW.notification_pending=0 BEGIN INSERT INTO completion_fk_child VALUES(1); END;`)
				if err != nil {
					t.Fatal(err)
				}
			}
			proceed := make(chan struct{})
			left := false
			defer func() {
				if !left {
					close(proceed)
				}
			}()
			gate := phase4CompletionAckGate{phase4CompletionStore: s.persistSvc.Store().(phase4CompletionStore), entered: make(chan conversation.StorageResult, 1), proceed: proceed, cancelBeforeEntry: mode == "pre-canceled", loseResponse: mode == "lost-response"}
			s.persistSvc = ackFailureService{Service: s.persistSvc, store: gate}
			phase4UseInProcessProvider(t, s, "handled")
			if err := s.notifyOwnedTaskChange(owned, owner, owner.Conversation); err != nil {
				t.Fatal(err)
			}
			select {
			case result := <-gate.entered:
				want := map[string]conversation.MutationEvidence{"committed": conversation.OutcomeCommitted, "pre-canceled": conversation.OutcomeNotEntered, "commit-failed": conversation.OutcomeUnknown, "lost-response": conversation.OutcomeCommitted}[mode]
				if result.Evidence() != want {
					t.Fatalf("storage outcome: %v, error: %v", result.Evidence(), result.Err)
				}
			case <-ctx.Done():
				t.Fatal("wake never used the SQLite acknowledgement result interface")
			}
			before := s.coexistence.admission.Snapshot(owner)
			if len(before.Tickets) != 1 || before.Tickets[0].Scope.OutstandingJoins == 0 || before.Tickets[0].Scope.UnreportedWrites != 1 {
				t.Fatalf("ack result has not returned: %+v", before.Tickets)
			}
			if err := s.ReleaseRetained(owned, owner, nil); !errors.Is(err, broker.ErrAdmissionBusy) {
				t.Fatalf("pending callback did not block release: %v", err)
			}
			close(proceed)
			left = true
			s.taskWakeWG.Wait()
			after := s.coexistence.admission.Snapshot(owner)
			if ambiguous {
				if len(after.Tickets) != 1 || !after.Tickets[0].Scope.Sealed || after.Tickets[0].Scope.OutstandingJoins != 0 || after.Tickets[0].Scope.UnknownWrites != 1 {
					t.Fatalf("commit uncertainty: %+v", after.Tickets)
				}
				if err := s.ReleaseRetained(owned, owner, nil); !errors.Is(err, broker.ErrAdmissionBusy) {
					t.Fatalf("ambiguous acknowledgement did not block release: %v", err)
				}
			} else if err := s.ReleaseRetained(owned, owner, nil); err != nil {
				t.Fatal(err)
			}
			if err := s.Shutdown(); err != nil {
				t.Fatal(err)
			}
			if err := s.CloseCoexistenceStore(); err != nil {
				t.Fatal(err)
			}
			reopened, err := conversation.OpenCoexistence(ctx, options.StorePath, options.Contract)
			if err != nil {
				t.Fatal(err)
			}
			defer reopened.Close()
			pending, err := reopened.(conversation.TaskStore).PendingTasks(ctx, owner.Conversation)
			if err != nil {
				t.Fatal(err)
			}
			if mode == "committed" || mode == "lost-response" {
				if len(pending) != 0 {
					t.Fatalf("ack did not survive reopen: %+v", pending)
				}
			} else if len(pending) != 1 || !pending[0].WakeClaimed {
				t.Fatalf("pending/claimed did not survive reopen: %+v", pending)
			}
			turns, _, _, err := reopened.GetTailTurns(ctx, owner.Conversation, 1)
			if err != nil || len(turns) != 1 || turns[0].Role != "assistant" || turns[0].Content != "handled" {
				t.Fatalf("follow-up did not survive reopen: %+v, %v", turns, err)
			}
			if mode == "pre-canceled" {
				phase4ReloadAndHandle(t, ctx, options, owner, pending[0].ID)
			} else if ambiguous {
				// Dispose only the fixture's lock, not its durable ownership row.
				// A fresh server must refuse even without in-process accounting
				// or lock contention, regardless of the pending bit on disk.
				if err := capability.Close(); err != nil {
					t.Fatal(err)
				}
				b := phase4FreshServer(t, ctx, options)
				p := phase4UseInProcessProvider(t, b)
				fresh, err := b.Retain(ctx, owner.Conversation)
				var conflict *conversation.OwnershipConflict
				if fresh != (broker.Owner{}) || !errors.As(err, &conflict) || !strings.Contains(conflict.Error(), "is owned") {
					t.Fatalf("fresh acquisition did not refuse the unreleased owner: %+v, %v", fresh, err)
				}
				b.taskWakeWG.Wait()
				if p.calls != 0 {
					t.Fatalf("refused acquisition reached inference: %d calls", p.calls)
				}
			}
		})
	}
}

// The source has released the exact owner and closed its server and store.
// Use the production durable reload bridge and foreground turn path, stubbing
// only the inference provider on the destination.
func phase4ReloadAndHandle(t *testing.T, ctx context.Context, options CoexistenceOptions, old broker.Owner, taskID string) {
	t.Helper()
	db, err := sql.Open("sqlite", options.StorePath)
	if err != nil {
		t.Fatal(err)
	}
	defer db.Close()
	if _, err := db.ExecContext(ctx, `CREATE TABLE wake_ack_audit (task TEXT);
		CREATE TRIGGER wake_count_ack AFTER UPDATE OF notification_pending ON delegated_tasks
		WHEN OLD.notification_pending = 1 AND NEW.notification_pending = 0
		BEGIN INSERT INTO wake_ack_audit VALUES (NEW.id); END;`); err != nil {
		t.Fatal(err)
	}
	b := phase4FreshServer(t, ctx, options)
	p := phase4UseInProcessProvider(t, b, "human response", "handled pending notification", "second human response")
	fresh, err := b.Retain(ctx, old.Conversation)
	if err != nil || fresh.Host != "B" || fresh.Epoch == old.Epoch {
		t.Fatalf("fresh ownership: %+v, %v", fresh, err)
	}
	b.taskWakeWG.Wait() // Retain has returned from the synchronous reload scheduling boundary.
	if p.calls != 0 {
		t.Fatalf("reload replayed automatic handling: %d provider calls", p.calls)
	}
	tasks := b.persistSvc.Store().(conversation.TaskStore)
	pending, err := tasks.PendingTasks(ctx, fresh.Conversation)
	if err != nil || len(pending) != 1 || pending[0].ID != taskID || !pending[0].WakeClaimed {
		t.Fatalf("reload changed the pending claim: %+v, %v", pending, err)
	}
	for i := 1; i <= 2; i++ {
		req := &pb.ProcessRequestRequest{ConversationId: fresh.Conversation, Input: fmt.Sprintf("human request %d", i)}
		if err := b.StreamProcessRequest(req, newCollectingStream(foregroundBinding(ctx, fresh))); err != nil {
			t.Fatal(err)
		}
		b.taskWakeWG.Wait()
		if p.calls != i+1 {
			t.Fatalf("human request %d: got %d provider calls, want %d", i, p.calls, i+1)
		}
		if i == 1 && !strings.Contains(fmt.Sprint(p.seen[1]), fmt.Sprintf(`"task_id":%q`, taskID)) {
			t.Fatalf("human follow-up did not receive the pending task: %+v", p.seen[1])
		}
		pending, err := tasks.PendingTasks(ctx, fresh.Conversation)
		if err != nil || len(pending) != 0 {
			t.Fatalf("human request %d left pending notifications: %+v, %v", i, pending, err)
		}
	}
	var count int
	if err := db.QueryRowContext(ctx, `SELECT count(*) FROM wake_ack_audit WHERE task = ?`, taskID).Scan(&count); err != nil || count != 1 {
		t.Fatalf("durable acknowledgement count=%d, err=%v", count, err)
	}
	if err := b.ReleaseRetained(ctx, fresh, nil); err != nil {
		t.Fatalf("human handling did not drain: %v", err)
	}
}

func phase4FreshServer(t *testing.T, ctx context.Context, options CoexistenceOptions) *Server {
	t.Helper()
	options.Host = "B"
	dir := t.TempDir()
	b, err := NewPreparedDurableServer(ctx, PreparedServerOptions{
		Coexistence: options, Config: config.Config{OpenRuntime: "synthetic", CloudModel: "fixture"},
		ConfigPath: filepath.Join(dir, "config"), RoutingPath: filepath.Join(dir, "routing"), FailurePath: filepath.Join(dir, "failures"),
		Agent: func(st conversation.Store) (*agent.Agent, error) {
			return agent.NewAgent(nil, nil, agent.WithPersistentStore(st)), nil
		},
	}, nil, nil, nil, nil)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() {
		if err := b.Shutdown(); err != nil {
			t.Error(err)
		}
		if err := b.CloseCoexistenceStore(); err != nil {
			t.Error(err)
		}
	})
	return b
}

func phase4UseInProcessProvider(t *testing.T, s *Server, texts ...string) *scriptedProvider {
	t.Helper()
	s.SetPermissions(agent.NewStaticPermissionStore(agent.ModeBypass), nil)
	if err := s.ConfigurePreparedWorker(preparedWorkerPolicy(t)); err != nil {
		t.Fatal(err)
	}
	reg := agenttools.NewRegistry()
	reg.MustRegister(stubDispatchTool{name: "r_read", perm: agenttools.PermR, retText: "unused"})
	s.SetToolRegistry(reg)
	s.workerRunner = nil // use the production in-process runner
	p := &scriptedProvider{caps: inference.Capabilities{SupportsTools: true}}
	for _, text := range texts {
		p.scripts = append(p.scripts, []llm.Block{{Type: llm.BlockText, Text: text}})
	}
	s.SetCloudLLMProvider(p)
	return p
}
