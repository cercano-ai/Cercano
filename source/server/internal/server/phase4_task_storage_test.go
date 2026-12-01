package server

import (
	"context"
	"database/sql"
	"errors"
	"testing"
	"time"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
	persistsvc "cercano/source/server/internal/hostsvc/persistence"
	"cercano/source/server/internal/taskrun"
)

type phase4TaskStore interface {
	conversation.TaskStore
	InsertTaskResult(context.Context, conversation.TaskRecord) conversation.StorageResult
	FinishTaskResult(context.Context, conversation.TaskRecord) (conversation.TaskFinishOutcome, conversation.StorageResult)
}

// Interpose at the producer boundary, not on SQL. For the lost acknowledgement
// case the real SQLite write must have committed before its proof is discarded.
type phase4TaskProbe struct {
	phase4TaskStore
	lostInsert error
	afterRead  func(conversation.TaskRecord)
}

func (s phase4TaskProbe) InsertTask(ctx context.Context, task conversation.TaskRecord) error {
	return s.InsertTaskResult(ctx, task).Err
}

func (s phase4TaskProbe) InsertTaskResult(ctx context.Context, task conversation.TaskRecord) conversation.StorageResult {
	r := s.phase4TaskStore.InsertTaskResult(ctx, task)
	if r.Evidence() == conversation.OutcomeCommitted && s.lostInsert != nil {
		return conversation.NewStorageResult(conversation.OutcomeUnknown, s.lostInsert)
	}
	return r
}

func (s phase4TaskProbe) GetTask(ctx context.Context, parent, id string) (conversation.TaskRecord, error) {
	task, err := s.phase4TaskStore.GetTask(ctx, parent, id)
	if err == nil && s.afterRead != nil {
		s.afterRead(task)
	}
	return task, err
}

func TestPhase4TaskStorageSQLite(t *testing.T) {
	for _, mode := range []string{"insert-lost-ack", "insert-rollback", "finish-rollback", "stop-duplicate-callback", "stop-stale-epoch"} {
		t.Run(mode, func(t *testing.T) {
			ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
			defer cancel()
			must := func(err error) {
				t.Helper()
				if err != nil {
					t.Fatal(err)
				}
			}
			a, b, _ := lifecycleFixture(t)
			owner, err := a.Retain(ctx, "chat")
			must(err)
			cap := a.coexistence.owners["chat"]
			owned := conversation.WithOwnership(ctx, cap)
			store := a.coexistence.store
			must(store.EnsureConversation(owned, "chat", "", ""))
			tasks := store.(phase4TaskStore)
			probe := phase4TaskProbe{phase4TaskStore: tasks}
			lost := &conversation.MutationError{Err: errors.New("lost insert acknowledgement")}
			if mode == "insert-lost-ack" {
				probe.lostInsert = lost
			}
			if mode == "insert-rollback" || mode == "finish-rollback" {
				db, err := sql.Open("sqlite", a.coexistence.options.StorePath)
				must(err)
				defer db.Close()
				trigger := `CREATE TRIGGER refuse_task BEFORE INSERT ON delegated_tasks BEGIN SELECT RAISE(ABORT, 'insert refused'); END`
				if mode == "finish-rollback" {
					trigger = `CREATE TRIGGER refuse_task BEFORE UPDATE ON delegated_tasks WHEN NEW.notification_pending=1 BEGIN SELECT RAISE(ABORT, 'finish refused'); END`
				}
				_, err = db.ExecContext(ctx, trigger)
				must(err)
			}
			callbackEntered := make(chan context.Context, 1)
			callbackReturn := make(chan struct{})
			defer func() {
				select {
				case <-callbackReturn:
				default:
					close(callbackReturn)
				}
			}()
			if mode == "stop-duplicate-callback" {
				// Deterministic interleaving: a second authority user commits and claims
				// after Stop's read, before its attempted terminal write.
				probe.afterRead = func(task conversation.TaskRecord) {
					if task.Terminal() {
						return
					}
					task.Status = "completed"
					task.ResultJSON = []byte(`{"text":"first"}`)
					outcome, result := tasks.FinishTaskResult(owned, task)
					must(result.Err)
					if !outcome.Applied || result.Evidence() != conversation.OutcomeCommitted {
						t.Errorf("first finish: %+v %v", outcome, result.Evidence())
						return
					}
					claimed, err := tasks.ClaimTaskWake(owned, task.ParentID, task.ID)
					must(err)
					if !claimed {
						t.Error("first wake not claimed")
					}
				}
			}
			if mode == "stop-stale-epoch" {
				// Test-only interposition: change durable epochs between the read
				// and update, without granting the manager the replacement.
				probe.afterRead = func(conversation.TaskRecord) {
					must(cap.Release(ctx))
					fresh, err := conversation.AcquireOwnership(ctx, store, "chat", "replacement")
					must(err)
					t.Cleanup(func() { _ = fresh.Close() })
					if fresh.Epoch() == owner.Epoch {
						t.Fatal("epoch unchanged")
					}
				}
			}
			m, err := taskrun.NewPreparedOwnedCompletion(probe, func(context.Context, dispatch.Spec) (dispatch.Result, error) {
				if mode != "finish-rollback" {
					t.Error("unexpected execution")
				}
				return dispatch.Result{Text: "fixture"}, nil
			}, func(cb context.Context, got broker.Owner, parent string) error {
				if got != owner || parent != owner.Conversation {
					t.Error("callback lost authority")
				}
				callbackEntered <- cb
				select {
				case <-callbackReturn:
					return nil
				case <-ctx.Done():
					return ctx.Err()
				}
			}, a.coexistence.admission, func(context.Context, string) (*conversation.Ownership, error) { return cap, nil })
			must(err)
			snapshot := func() broker.AdmissionSnapshot { return a.coexistence.admission.Snapshot(owner) }
			if mode == "stop-stale-epoch" {
				task := conversation.TaskRecord{ID: "recovered", ParentID: "chat", ChildID: conversation.NewID(), Status: "accepted", Task: "fixture", CreatedAt: time.Now(), UpdatedAt: time.Now()}
				must(tasks.InsertTask(owned, task))
				if _, err := m.Stop(owned, "chat", task.ID); err == nil {
					t.Fatal("stale stop succeeded")
				}
				must(m.Close(ctx))
				row, err := tasks.GetTask(ctx, "chat", task.ID)
				must(err)
				if row.Status != "accepted" || row.NotificationPending {
					t.Fatalf("stale write changed task: %+v", row)
				}
				if tickets := snapshot().Tickets; len(tickets) != 1 || tickets[0].Scope.RequiredWritesPending != 1 || tickets[0].Scope.UnknownWrites != 0 {
					t.Fatalf("missing old owner pending write: %+v", tickets)
				}
				select {
				case <-callbackEntered:
					t.Fatal("stale stop scheduled callback")
				default:
				}
				return
			}
			if mode == "stop-duplicate-callback" {
				task := conversation.TaskRecord{ID: "recovered", ParentID: "chat", ChildID: conversation.NewID(), Status: "accepted", Task: "fixture", CreatedAt: time.Now(), UpdatedAt: time.Now()}
				must(tasks.InsertTask(owned, task))
				call, cancelCall := context.WithCancel(owned)
				defer cancelCall()
				done := make(chan error, 1)
				go func() { _, err := m.Stop(call, "chat", task.ID); done <- err }()
				var cb context.Context
				select {
				case cb = <-callbackEntered:
				case err := <-done:
					t.Fatalf("Stop returned before callback: %v", err)
				case <-ctx.Done():
					t.Fatal(ctx.Err())
				}
				cancelCall()
				if cb.Err() != nil {
					t.Fatalf("callback inherited cancellation: %v", cb.Err())
				}
				snap := snapshot()
				if len(snap.Tickets) != 1 || snap.Tickets[0].Scope.OutstandingJoins != 1 || snap.Tickets[0].Scope.UnknownWrites != 0 || snap.Tickets[0].Scope.UnreportedWrites != 0 || snap.Work[broker.CallbackWork] != 1 {
					t.Fatalf("expected only callback lifetime blocker: %+v", snap.Tickets)
				}
				if err := a.ReleaseRetained(ctx, owner, nil); !errors.Is(err, broker.ErrAdmissionBusy) {
					t.Fatalf("release during callback: %v", err)
				}
				close(callbackReturn)
				select {
				case err := <-done:
					if err != nil && !errors.Is(err, context.Canceled) {
						t.Fatal(err)
					}
				case <-ctx.Done():
					t.Fatal(ctx.Err())
				}
				pending, err := tasks.PendingTasks(owned, "chat")
				must(err)
				if len(pending) != 1 || !pending[0].WakeClaimed || !pending[0].NotificationPending || string(pending[0].ResultJSON) != `{"text":"first"}` {
					t.Fatalf("changed first outcome: %+v", pending)
				}
			} else {
				spec := dispatch.Spec{ConversationID: "chat", Task: "fixture"}
				var task conversation.TaskRecord
				if mode == "insert-rollback" {
					gate := persistsvc.WithWriteFailure(owned, nil)
					tracked := conversation.WithForegroundAccounting(gate, &conversation.ForegroundAccounting{BeginWrite: func(conversation.WritePolicy) (func(conversation.StorageResult) error, error) {
						t.Error("duplicate foreground write")
						return func(conversation.StorageResult) error { return nil }, nil
					}})
					wrapper := serverTasks{&Server{taskManager: m}}
					task, err = wrapper.Launch(tracked, spec)
					if err == nil || persistsvc.WriteFailure(gate) != err {
						t.Fatal("rollback did not gate launch")
					}
				} else {
					task, err = m.Launch(owned, spec)
				}
				if mode == "finish-rollback" {
					must(err)
					if _, err := m.Wait(ctx, "chat", task.ID); err == nil || !conversation.IsMutationFailure(err) {
						t.Fatalf("terminal write error: %v", err)
					}
				} else if task.ID != "" || err == nil {
					t.Fatalf("launch published failed acceptance: %+v %v", task, err)
				}
				if mode == "insert-lost-ack" && err != lost {
					t.Fatalf("lost storage error: %v", err)
				}
				must(m.Close(ctx))
				rows, err := tasks.ListTasks(ctx, "chat", 10)
				must(err)
				switch mode {
				case "insert-rollback":
					if len(rows) != 0 {
						t.Fatalf("insert survived rollback: %+v", rows)
					}
				case "insert-lost-ack":
					if len(rows) != 1 || rows[0].Status != "accepted" {
						t.Fatalf("lost-ack insert not durable: %+v", rows)
					}
				case "finish-rollback":
					if len(rows) != 1 || rows[0].Terminal() || rows[0].NotificationPending {
						t.Fatalf("finish survived rollback: %+v", rows)
					}
				}
				select {
				case <-callbackEntered:
					t.Fatal("failed write scheduled notification")
				default:
				}
			}
			must(m.Close(ctx))
			snap := snapshot()
			if mode == "finish-rollback" || mode == "insert-lost-ack" {
				if len(snap.Tickets) != 1 {
					t.Fatalf("missing exact retained blocker: %+v", snap.Tickets)
				}
				s := snap.Tickets[0].Scope
				if !s.Sealed || s.OutstandingJoins != 0 || s.UnreportedWrites != 0 {
					t.Fatalf("operation did not return: %+v", s)
				}
				if mode == "finish-rollback" && (s.RequiredWritesPending != 1 || s.UnknownWrites != 0) {
					t.Fatalf("rollback not distinguished from uncertainty: %+v", s)
				}
				if mode == "insert-lost-ack" && (s.RequiredWritesPending != 0 || s.UnknownWrites != 1) {
					t.Fatalf("lost acknowledgement was not retained: %+v", s)
				}
				if err := a.ReleaseRetained(ctx, owner, nil); !errors.Is(err, broker.ErrAdmissionBusy) {
					t.Fatalf("retained write allowed release: %v", err)
				}
				if _, err := b.Retain(ctx, "chat"); err == nil {
					t.Fatal("destination acquired blocked owner")
				}
				return
			}
			if len(snap.Tickets) != 0 {
				t.Fatalf("unexpected blocker: %+v", snap.Tickets)
			}
			must(a.ReleaseRetained(ctx, owner, nil))
			client, endpoint := serveCutoverFixture(t, b)
			resumed, err := client.LifecycleResume(ctx, resumeRequest(b, endpoint))
			must(err)
			if !resumed.GetReady() || resumed.GetOwner().GetEpoch() == owner.Epoch {
				t.Fatalf("fresh resume: %v", resumed)
			}
		})
	}
}
