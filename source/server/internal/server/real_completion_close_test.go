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
	"cercano/source/server/internal/dispatch"
	persistsvc "cercano/source/server/internal/hostsvc/persistence"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/taskrun"
	"cercano/source/server/pkg/config"
	pb "cercano/source/server/pkg/proto"
)

type realCompletionCloseProvider struct {
	scriptedProvider
	entered chan context.Context
	proceed chan struct{}
	outcome string
}

func (p *realCompletionCloseProvider) StreamChat(ctx context.Context, req llm.ChatRequest) (llm.StreamReader, error) {
	select {
	case p.entered <- ctx:
	case <-ctx.Done():
		return nil, ctx.Err()
	}
	select {
	case <-p.proceed:
	case <-ctx.Done():
		return nil, ctx.Err()
	}
	switch p.outcome {
	case "error":
		return nil, errors.New("fixture inference execution error")
	case "canceled-write-failure":
		persistsvc.ReportWriteFailure(ctx, errors.New("fixture persistence failure"))
		return nil, context.Canceled
	case "canceled":
		return nil, context.Canceled
	case "write-failure":
		persistsvc.ReportWriteFailure(ctx, errors.New("fixture persistence failure"))
	}
	return p.scriptedProvider.StreamChat(ctx, req)
}

// Regression from the historic characterization: joined inference failure is not a failed write.
// No test code advances or fails tickets; the barrier is inside inference.
func TestRealCompletionOrdinaryClose(t *testing.T) {
	for _, outcome := range []string{"success", "error", "canceled", "write-failure", "canceled-write-failure", "ack-write-failure", "ack-pre-canceled", "ack-unknown-canceled", "ack-lost-response", "ack-joined", "ack-duplicate", "output-write-failure", "ensure-write-failure"} {
		t.Run(outcome, func(t *testing.T) {
			blocksRelease := outcome == "ack-unknown-canceled" || outcome == "ack-lost-response" || outcome == "ack-joined" || outcome == "ensure-write-failure" || outcome == "write-failure" || outcome == "canceled-write-failure" || outcome == "ack-write-failure" || outcome == "output-write-failure"
			s, owned, owner, tasks := preparedWakeFixtureWithConfig(t, config.Config{OpenRuntime: "synthetic", CloudModel: "fixture"})
			// Remove the helper's unrelated pending notification using the durable API.
			if err := tasks.HandleTaskNotification(owned, owner.Conversation, "one"); err != nil {
				t.Fatal(err)
			}
			s.SetPermissions(agent.NewStaticPermissionStore(agent.ModeBypass), nil)
			if err := s.ConfigurePreparedWorker(preparedWorkerPolicy(t)); err != nil {
				t.Fatal(err)
			}
			reg := agenttools.NewRegistry()
			reg.MustRegister(stubDispatchTool{name: "r_read", perm: agenttools.PermR, retText: "unused"})
			s.SetToolRegistry(reg)
			p := &realCompletionCloseProvider{scriptedProvider: scriptedProvider{caps: inference.Capabilities{SupportsTools: true}, scripts: [][]llm.Block{{{Type: llm.BlockText, Text: "followup persisted"}}}}, entered: make(chan context.Context, 1), proceed: make(chan struct{}), outcome: outcome}
			s.SetCloudLLMProvider(p)
			// Exercise the production in-process runner, not the fixture's non-executable worker image.
			s.workerRunner = nil
			child := &scriptedProvider{caps: inference.Capabilities{SupportsTools: true}, scripts: [][]llm.Block{{{Type: llm.BlockText, Text: "child persisted"}}}}
			s.taskManager.Close(context.Background())
			m, err := taskrun.NewPreparedOwnedCompletion(tasks, func(ctx context.Context, spec dispatch.Spec) (dispatch.Result, error) {
				result, err := s.runAgenticDispatch(ctx, spec, inference.Selection{Provider: child}, "fixture")
				if err == nil && outcome == "ensure-write-failure" {
					db, openErr := sql.Open("sqlite", s.coexistence.options.StorePath)
					if openErr != nil {
						return result, openErr
					}
					defer db.Close()
					_, err = db.Exec(fmt.Sprintf("CREATE TRIGGER ensure_failure BEFORE INSERT ON conversations WHEN NEW.id = '%s' BEGIN SELECT RAISE(ABORT, 'real ensure failure'); END", owner.Conversation))
				}
				return result, err
			}, s.notifyOwnedTaskChange, s.coexistence.admission, s.resolvePreparedTaskOwner)
			if err != nil {
				t.Fatal(err)
			}
			s.taskManager = m
			if strings.HasPrefix(outcome, "ack-") && outcome != "ack-write-failure" {
				s.persistSvc = ackFailureService{Service: s.persistSvc, store: scopedAckFault{phase4CompletionStore: tasks.(phase4CompletionStore), outcome: outcome}}
			}
			ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
			defer cancel()
			released := false
			defer func() {
				if !released {
					close(p.proceed)
				}
				m.Close(ctx)
			}()
			task, err := m.Launch(owned, dispatch.Spec{ConversationID: owner.Conversation, Task: "real completed child", Tools: []string{"r_read"}, MaxIterations: 2})
			if err != nil {
				t.Fatal(err)
			}
			var runctx context.Context
			select {
			case runctx = <-p.entered:
			case <-ctx.Done():
				t.Fatal("followup provider not entered", ctx.Err())
			}
			record, err := m.Inspect(ctx, owner.Conversation, task.ID)
			if err != nil || record.Status != "completed" || !record.WakeClaimed {
				t.Fatalf("durable task=%+v err=%v", record, err)
			}
			s.coexistence.options.ControlAuthorize = func(context.Context) error { return nil }
			attachment, e := s.coexistence.admission.AttachTerminal(owner, "terminal")
			if e != nil {
				t.Fatal(e)
			}
			defer attachment.Detach()
			before := s.coexistence.admission.Snapshot(owner)
			t.Logf("entered owner=%+v snapshot=%+v task=%+v", owner, before, record)
			release, err := s.LifecycleRelease(foregroundBinding(reproLoopbackContext(), owner), &pb.LifecycleControlRequest{Target: s.coexistence.controlIdentity(), Source: s.coexistence.controlIdentity(), Owner: wireOwner(owner)})
			if err != nil {
				t.Fatal(err)
			}
			// While inference is held, release must retain the closed session and
			// its host persistence ticket. Joining the wake doesn't join release.
			draining := s.coexistence.admission.Snapshot(owner)
			if !release.GetPending() || !draining.Closed || !draining.Draining || draining.HostWork[broker.PersistenceWork] != 1 || draining.UnresolvedHostWork != 0 {
				t.Fatalf("release=%v draining closure: %+v", release, draining)
			}
			if outcome == "ack-write-failure" || outcome == "output-write-failure" {
				db, err := sql.Open("sqlite", s.coexistence.options.StorePath)
				if err != nil {
					t.Fatal(err)
				}
				defer db.Close()
				table, operation, when := "delegated_tasks", "UPDATE", "WHEN NEW.notification_pending = 0"
				if outcome == "output-write-failure" {
					table, operation, when = "turns", "INSERT", "WHEN NEW.role = 'assistant'"
				}
				if _, err := db.Exec(fmt.Sprintf("CREATE TRIGGER completion_failure BEFORE %s ON %s %s BEGIN SELECT RAISE(ABORT, 'real completion mutation failure'); END", operation, table, when)); err != nil {
					t.Fatal(err)
				}
			}
			close(p.proceed)
			released = true
			joined := make(chan struct{})
			go func() { m.Close(ctx); s.taskWakeWG.Wait(); close(joined) }()
			select {
			case <-joined:
			case <-ctx.Done():
				t.Fatal("task/wake teardown", ctx.Err())
			}
			after := s.coexistence.admission.Snapshot(owner)
			pending, err := tasks.PendingTasks(ctx, owner.Conversation)
			if err != nil {
				t.Fatal(err)
			}
			if after.UnresolvedHostWork != 0 || (blocksRelease && (after.HostWork[broker.PersistenceWork] != 1 || !after.Closed)) {
				t.Fatalf("closure: %+v", after)
			}
			latest := s.latestCompletionTurn(owner.Conversation)
			if outcome == "success" || outcome == "write-failure" || outcome == "ack-write-failure" || strings.HasPrefix(outcome, "ack-") {
				if latest.Content != "followup persisted" {
					t.Fatalf("missing output: %+v", latest)
				}
			} else if outcome == "ensure-write-failure" {
				if latest.Content != "" {
					t.Fatalf("setup failure unexpectedly persisted: %+v", latest)
				}
			} else if latest.Role != "system" {
				t.Fatalf("unexpected output: %+v", latest)
			}
			wf := persistsvc.WriteFailure(runctx)
			t.Logf("outcome=%s WriteFailure=%v pending=%+v snapshot=%+v latest=%+v", outcome, wf, pending, after, s.latestCompletionTurn(owner.Conversation))
			if blocksRelease && wf == nil {
				t.Fatal("missing write failure control")
			}
			if !blocksRelease && wf != nil {
				t.Fatalf("unexpected SQL/write failure: %v", wf)
			}
			if outcome == "ack-lost-response" && !errors.Is(wf, errLostAckResponse) {
				t.Fatalf("post-commit fault not observed: %v", wf)
			}
			acked := outcome == "success" || outcome == "ack-duplicate" || outcome == "ack-lost-response"
			if (acked && len(pending) != 0) || (!acked && (len(pending) != 1 || !pending[0].WakeClaimed)) {
				t.Fatalf("notification: %+v", pending)
			}
			if blocksRelease {
				if len(after.Tickets) != 1 || after.Work[broker.CallbackWork] != 1 {
					t.Fatalf("expected retained wake: %+v", after)
				}
				scope := after.Tickets[0].Scope
				switch outcome {
				case "ack-write-failure", "output-write-failure", "ensure-write-failure":
					// SQLite refused the statement and confirmed rollback. This is not
					// an unknown commit, but the required write still blocks transfer.
					if scope.RequiredWritesPending != 1 || scope.UnknownWrites != 0 || after.UnresolvedWork != 0 {
						t.Fatalf("rollback: %+v", after)
					}
					if outcome == "ack-write-failure" && !strings.Contains(wf.Error(), "real completion mutation failure") {
						t.Fatalf("ack trigger not reached: %v", wf)
					}
				default:
					if scope.UnknownWrites != 1 || scope.RequiredWritesPending != 0 || after.UnresolvedWork != 1 {
						t.Fatalf("unknown outcome: %+v", after)
					}
				}
			} else if len(after.Tickets) != 0 || after.UnresolvedWork != 0 {
				t.Fatalf("unexpected retained wake: %+v", after)
			}
			if blocksRelease && strings.HasPrefix(outcome, "ack-") {
				if len(after.Tickets) != 1 {
					t.Fatalf("tickets: %+v", after)
				}
				ticket := after.Tickets[0]
				if len(before.Tickets) != 1 || ticket.ID != before.Tickets[0].ID || ticket.OriginalOwner != owner || ticket.FirstFailure.Phase != broker.PhaseNotificationAck || ticket.FirstFailure.AuxiliaryOperationID != strings.TrimPrefix(task.ID, "task_") {
					t.Fatalf("ack attribution: %+v", ticket)
				}
			}
			_, sourceEndpoint := serveCutoverFixture(t, s)
			options := s.coexistence.options
			options.Host = "B"
			dir := t.TempDir()
			b, err := NewPreparedDurableServer(ctx, PreparedServerOptions{
				Coexistence: options, Config: config.Config{OpenRuntime: "synthetic", CloudModel: "fixture"},
				ConfigPath: filepath.Join(dir, "never-read"), RoutingPath: filepath.Join(dir, "routing"), FailurePath: filepath.Join(dir, "failures"),
				Agent: func(st conversation.Store) (*agent.Agent, error) {
					return agent.NewAgent(nil, nil, agent.WithPersistentStore(st)), nil
				},
			}, nil, nil, nil, nil)
			if err != nil {
				t.Fatal(err)
			}
			defer b.Shutdown()
			b.SetPermissions(agent.NewStaticPermissionStore(agent.ModeBypass), nil)
			if err := b.ConfigurePreparedWorker(preparedWorkerPolicy(t)); err != nil {
				t.Fatal(err)
			}
			b.SetToolRegistry(reg)
			b.workerRunner = nil
			nextProvider := &scriptedProvider{caps: inference.Capabilities{SupportsTools: true}, scripts: [][]llm.Block{{{Type: llm.BlockText, Text: "human response"}}}}
			b.SetCloudLLMProvider(nextProvider)
			bc, endpoint := serveCutoverFixture(t, b)
			setResumeSource(b, s, sourceEndpoint)
			r := resumeRequest(b, endpoint)
			r.Owner.Conversation = owner.Conversation
			res, re := bc.LifecycleResume(ctx, r)
			t.Logf("ordinary resume=%+v error=%v source=%+v", res, re, s.coexistence.admission.Snapshot(owner))
			if !blocksRelease {
				if re != nil {
					t.Fatal(re)
				}
				// Resume can overlap the deferred commit. Check the final source
				// state only once release has finished its own bookkeeping.
				tick := time.NewTicker(time.Millisecond)
				defer tick.Stop()
				for state := s.coexistence.terminalCloses.observe(owner); state != terminalComplete; state = s.coexistence.terminalCloses.observe(owner) {
					if state != terminalPending {
						t.Fatalf("unexpected terminal close state: %v", state)
					}
					select {
					case <-ctx.Done():
						t.Fatal("terminal release did not complete", ctx.Err())
					case <-tick.C:
					}
				}
				closed := s.coexistence.admission.Snapshot(owner)
				if closed.Retained || closed.Closure != nil || len(closed.HostWork) != 0 || closed.UnresolvedHostWork != 0 {
					t.Fatalf("completed release left source state: %+v", closed)
				}
				newOwner := ownerOf(b.coexistence.owners[owner.Conversation])
				if newOwner == owner {
					t.Fatal("owner epoch did not change")
				}
				if err := tasks.HandleTaskNotification(owned, owner.Conversation, task.ID); err == nil {
					t.Fatal("old owner acknowledged after transfer")
				}
				// Resume is idempotent and must not schedule the claimed notification.
				for i := 0; i < 3; i++ {
					if _, err := bc.LifecycleResume(ctx, r); err != nil {
						t.Fatal(err)
					}
				}
				b.taskWakeWG.Wait()
				if nextProvider.calls != 0 {
					t.Fatalf("resume ran inference: %d", nextProvider.calls)
				}
				currentTasks := b.persistSvc.Store().(conversation.TaskStore)
				if outcome != "success" && outcome != "ack-duplicate" {
					pending, err := currentTasks.PendingTasks(ctx, owner.Conversation)
					if err != nil || len(pending) != 1 || !pending[0].WakeClaimed {
						t.Fatalf("resume changed pending state: %+v %v", pending, err)
					}
					// First human turn succeeds, but its notification followup fails at the real
					// provider (script exhausted). No mutation uncertainty may fence this owner.
					req := &pb.ProcessRequestRequest{ConversationId: owner.Conversation, Input: "check the result"}
					_ = b.StreamProcessRequest(req, newCollectingStream(foregroundBinding(ctx, newOwner)))
					pending, err = currentTasks.PendingTasks(ctx, owner.Conversation)
					if err != nil || len(pending) != 1 || !pending[0].WakeClaimed {
						t.Fatalf("failed human handling lost evidence: %+v %v", pending, err)
					}
					if snap := b.coexistence.admission.Snapshot(newOwner); snap.UnresolvedWork != 0 {
						t.Fatalf("human inference failure fenced ownership: %+v", snap)
					}
					db, err := sql.Open("sqlite", options.StorePath)
					if err != nil {
						t.Fatal(err)
					}
					defer db.Close()
					if _, err := db.Exec(`CREATE TABLE ack_audit (task TEXT); CREATE TRIGGER count_ack AFTER UPDATE ON delegated_tasks WHEN OLD.notification_pending = 1 AND NEW.notification_pending = 0 BEGIN INSERT INTO ack_audit VALUES (NEW.id); END`); err != nil {
						t.Fatal(err)
					}
					handled := &scriptedProvider{caps: inference.Capabilities{SupportsTools: true}, scripts: [][]llm.Block{{{Type: llm.BlockText, Text: "human again"}}, {{Type: llm.BlockText, Text: "handled pending child"}}}}
					b.SetCloudLLMProvider(handled)
					if err := b.StreamProcessRequest(req, newCollectingStream(foregroundBinding(ctx, newOwner))); err != nil {
						t.Fatal(err)
					}
					if handled.calls != 2 || !strings.Contains(fmt.Sprint(handled.seen[1]), task.ID) {
						t.Fatalf("human boundary did not observe child result: %+v", handled.seen)
					}
					pending, err = currentTasks.PendingTasks(ctx, owner.Conversation)
					if err != nil || len(pending) != 0 {
						t.Fatalf("not acknowledged: %+v %v", pending, err)
					}
					var count int
					if err := db.QueryRow(`SELECT count(*) FROM ack_audit`).Scan(&count); err != nil || count != 1 {
						t.Fatalf("ack count=%d err=%v", count, err)
					}
				}

			} else if re == nil {
				t.Fatal("unexpected resume")
			}
		})
	}
}

// Cancellation is introduced at the storage boundary after production completion
// output, not as a substitute for the completion callback or ticket accounting.
type preCanceledAckStore struct {
	outcome string
	conversation.DispatchEventStore
	conversation.Store
	conversation.TaskStore
}

func (s preCanceledAckStore) HandleTaskNotification(ctx context.Context, parent, id string) error {
	switch s.outcome {
	case "ack-unknown-canceled":
		return context.Canceled
	case "ack-lost-response":
		if err := s.TaskStore.HandleTaskNotification(ctx, parent, id); err != nil {
			return err
		}
		return &conversation.MutationError{Err: context.Canceled}
	case "ack-duplicate":
		if err := s.TaskStore.HandleTaskNotification(ctx, parent, id); err != nil {
			return err
		}
		return s.TaskStore.HandleTaskNotification(ctx, parent, id)
	default:
		canceled, cancel := context.WithCancel(ctx)
		cancel()
		err := s.TaskStore.HandleTaskNotification(canceled, parent, id)
		if _, ok := err.(*conversation.NotificationWriteRefused); !ok {
			return fmt.Errorf("expected storage refusal: %w", err)
		}
		if s.outcome == "ack-joined" {
			return errors.Join(err, errors.New("independent failure"))
		}
		return err
	}
}

var errLostAckResponse = fmt.Errorf("injected lost ack response: %w", context.Canceled)

// Keep dispatch and claim on SQLite; intercept the scoped ack result, not its legacy projection.
type scopedAckFault struct {
	phase4CompletionStore
	outcome string
}

func (s scopedAckFault) HandleTaskNotificationResult(ctx context.Context, parent, id string) conversation.StorageResult {
	switch s.outcome {
	case "ack-unknown-canceled":
		return conversation.NewStorageResult(conversation.OutcomeUnknown, context.Canceled)
	case "ack-lost-response", "ack-duplicate":
		r := s.phase4CompletionStore.HandleTaskNotificationResult(ctx, parent, id)
		if r.Err != nil || r.Evidence() != conversation.OutcomeCommitted {
			return r
		}
		if s.outcome == "ack-lost-response" {
			return conversation.NewStorageResult(conversation.OutcomeUnknown, &conversation.MutationError{Err: errLostAckResponse})
		}
		return s.phase4CompletionStore.HandleTaskNotificationResult(ctx, parent, id)
	default:
		canceled, cancel := context.WithCancel(ctx)
		cancel()
		r := s.phase4CompletionStore.HandleTaskNotificationResult(canceled, parent, id)
		if s.outcome == "ack-joined" {
			return conversation.NewStorageResult(conversation.OutcomeUnknown, errors.Join(r.Err, errors.New("independent failure")))
		}
		return r
	}
}
