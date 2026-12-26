package server

import (
	"context"
	"errors"
	"fmt"
	"net"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
	"cercano/source/server/internal/taskrun"
	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
)

func taskObserverClient(t *testing.T, s *Server) *agentclient.Client {
	t.Helper()
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	server := grpc.NewServer()
	proto.RegisterAgentServer(server, s)
	go server.Serve(listener)
	t.Cleanup(server.Stop)
	client, err := agentclient.DialExisting(t.Context(), listener.Addr().String())
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { client.Close() })
	return client
}
func seedObservedTask(t *testing.T, s *Server, parent, id, child string) {
	t.Helper()
	ctx := t.Context()
	store := s.persistSvc.Store()
	tasks := store.(conversation.TaskStore)
	if err := tasks.InitTasks(ctx); err != nil {
		t.Fatal(err)
	}
	if err := store.EnsureConversation(ctx, parent, "/project", "fixture"); err != nil {
		t.Fatal(err)
	}
	if err := store.EnsureSubagentConversation(ctx, child, parent, "/project", "fixture", nil); err != nil {
		t.Fatal(err)
	}
	if err := tasks.InsertTask(ctx, conversation.TaskRecord{ID: id, ParentID: parent, ChildID: child, Status: "accepted", CreatedAt: time.Now(), UpdatedAt: time.Now()}); err != nil {
		t.Fatal(err)
	}
	if err := tasks.StartTask(ctx, parent, id); err != nil {
		t.Fatal(err)
	}
}
func TestTaskSubscriptionIndependentLiveUpdatesAndIsolation(t *testing.T) {
	s, _ := newServerWithStore(t)
	seedObservedTask(t, s, "owner", "task", "child")
	seedObservedTask(t, s, "foreign", "secret-task", "secret-child")
	store := s.persistSvc.Store().(conversation.DispatchEventStore)
	appendEvent := func(seq int64) {
		t.Helper()
		if err := store.AppendDispatchEvent(t.Context(), conversation.DispatchEvent{ConversationID: "child", Seq: seq, Kind: "note", PayloadJSON: `{"text":"progress"}`}); err != nil {
			t.Fatal(err)
		}
	}
	appendEvent(1)
	client := taskObserverClient(t, s)
	mainCtx, _, release := s.beginTurn(t.Context(), "owner")
	defer release()
	ctx, cancel := context.WithTimeout(t.Context(), 5*time.Second)
	defer cancel()
	updates, err := client.SubscribeTasks(ctx, "owner")
	if err != nil {
		t.Fatal(err)
	}
	sawSnapshot, sawProgress := false, false
	for {
		select {
		case update, ok := <-updates:
			if !ok || update.Err != nil {
				t.Fatalf("stream ended: %v", update.Err)
			}
			if task := update.Event.GetTask(); task != nil {
				if task.TaskId != "task" || task.Status != "running" {
					t.Fatalf("unexpected task: %v", task)
				}
				sawSnapshot = true
			}
			if progress := update.Event.GetProgress(); progress != nil {
				if progress.TaskId != "task" || progress.Sequence != 1 {
					t.Fatalf("unexpected progress: %v", progress)
				}
				sawProgress = true
			}
			if update.Event.GetSnapshotComplete() {
				goto snapshotDone
			}
		case <-ctx.Done():
			t.Fatal(ctx.Err())
		}
	}
snapshotDone:
	if !sawSnapshot || !sawProgress {
		t.Fatal("missing snapshot or durable replay")
	}
	// Superseding the parent does not terminate its task observation stream.
	_, _, releaseNext := s.beginTurn(t.Context(), "owner")
	defer releaseNext()
	if mainCtx.Err() == nil {
		t.Fatal("probe did not supersede parent")
	}
	appendEvent(2)
	for {
		select {
		case update := <-updates:
			if update.Err != nil {
				t.Fatal(update.Err)
			}
			if progress := update.Event.GetProgress(); progress != nil {
				if progress.Sequence != 2 {
					t.Fatalf("duplicate progress: %v", progress)
				}
				goto liveDone
			}
		case <-ctx.Done():
			t.Fatal(ctx.Err())
		}
	}
liveDone:
	cancel()
	for range updates {
	}
	task, err := s.persistSvc.Store().(conversation.TaskStore).GetTask(t.Context(), "owner", "task")
	if err != nil || task.Status != "running" {
		t.Fatalf("observer cancellation changed execution: %v %v", task, err)
	}
}

// Direct streaming probe lets the initial snapshot cancel exactly at its marker.
type taskSnapshotProbe struct {
	grpc.ServerStream
	ctx  context.Context
	send func(*proto.TaskSubscriptionEvent) error
}

func (s *taskSnapshotProbe) Context() context.Context                  { return s.ctx }
func (s *taskSnapshotProbe) Send(e *proto.TaskSubscriptionEvent) error { return s.send(e) }
func TestTaskSubscriptionPaginationCursorAndDismissal(t *testing.T) {
	s, _ := newServerWithStore(t)
	for i := 0; i < conversation.TaskSubscriptionPageSize+2; i++ {
		seedObservedTask(t, s, "owner", fmt.Sprintf("task-%03d", i), fmt.Sprintf("child-%03d", i))
	}
	events := s.persistSvc.Store().(conversation.DispatchEventStore)
	for seq := int64(1); seq <= 3; seq++ {
		if err := events.AppendDispatchEvent(t.Context(), conversation.DispatchEvent{ConversationID: "child-000", Seq: seq, Kind: "note", PayloadJSON: `{}`}); err != nil {
			t.Fatal(err)
		}
	}
	if err := s.persistSvc.Store().MarkSubagentDismissed(t.Context(), "child-001"); err != nil {
		t.Fatal(err)
	}
	request := &proto.SubscribeTasksRequest{ParentId: "owner", Cursors: []*proto.TaskProgressCursor{{TaskId: "task-000", Sequence: 2}, {TaskId: "foreign-task", Sequence: 999}}}
	type result struct {
		err, contextErr     error
		duration            time.Duration
		snapshots, progress int
		complete            bool
	}
	run := func(t *testing.T, deadlineProbe bool) result {
		t.Helper()
		ctx, cancel := context.WithCancel(t.Context())
		defer cancel()
		if deadlineProbe {
			var deadlineCancel context.CancelFunc
			ctx, deadlineCancel = context.WithTimeout(ctx, time.Second)
			defer deadlineCancel()
		}
		done := make(chan result, 1)
		go func() {
			r := result{}
			started := time.Now()
			probe := &taskSnapshotProbe{ctx: ctx, send: func(event *proto.TaskSubscriptionEvent) error {
				if task := event.GetTask(); task != nil {
					r.snapshots++
					if task.ChildId == "child-001" {
						return errors.New("dismissed child resurrected")
					}
					if deadlineProbe {
						// Controlled transport backpressure: do not release the first Send
						// until the deadline expires. No sleep or machine-speed assumption.
						<-ctx.Done()
						return ctx.Err()
					}
				}
				if record := event.GetProgress(); record != nil {
					r.progress++
					if record.Sequence != 3 {
						return fmt.Errorf("cursor replayed old record %v", record)
					}
				}
				if event.GetSnapshotComplete() {
					r.complete = true
					cancel()
					// Model a transport observing cancellation at the completed
					// marker, before a ready polling tick can start another read.
					return ctx.Err()
				}
				return nil
			}}
			r.err = s.SubscribeTasks(request, probe)
			r.contextErr, r.duration = ctx.Err(), time.Since(started)
			done <- r
		}()
		// Harness watchdog, not a stream deadline: expiry is always a failure,
		// never permission to accept a partial snapshot.
		watchdog := time.NewTimer(30 * time.Second)
		defer watchdog.Stop()
		select {
		case r := <-done:
			t.Logf("SubscribeTasks: return=%v context=%v duration=%v complete=%v snapshots=%d progress=%d", r.err, r.contextErr, r.duration, r.complete, r.snapshots, r.progress)
			return r
		case <-watchdog.C:
			cancel()
			t.Fatal("SubscribeTasks harness watchdog expired")
			return result{}
		}
	}
	t.Run("deadline-truncation-reproduction", func(t *testing.T) {
		r := run(t, true)
		if !errors.Is(r.err, context.DeadlineExceeded) || !errors.Is(r.contextErr, context.DeadlineExceeded) || r.complete || r.snapshots != 1 {
			t.Fatalf("deadline probe did not reproduce truncation: %+v", r)
		}
	})
	t.Run("completion-controlled-cancellation", func(t *testing.T) {
		r := run(t, false)
		if !errors.Is(r.err, context.Canceled) || !errors.Is(r.contextErr, context.Canceled) || !r.complete || r.snapshots != conversation.TaskSubscriptionPageSize+1 || r.progress != 1 {
			t.Fatalf("incomplete or incorrectly canceled snapshot: %+v", r)
		}
	})
}

func TestTaskSubscriptionAfterStoreReopenReportsInterruptedWithoutReplay(t *testing.T) {
	path := filepath.Join(t.TempDir(), "tasks.db")
	store, err := conversation.Open(path)
	if err != nil {
		t.Fatal(err)
	}
	s, _ := newTestServer()
	s.persistSvc = &stubPersistSvc{store: store}
	seedObservedTask(t, s, "owner", "task", "child")
	if err := store.(conversation.DispatchEventStore).AppendDispatchEvent(t.Context(), conversation.DispatchEvent{ConversationID: "child", Seq: 1, Kind: "note", PayloadJSON: `{"text":"preserved work"}`}); err != nil {
		t.Fatal(err)
	}
	if err := store.Close(); err != nil {
		t.Fatal(err)
	}
	reopened, err := conversation.Open(path)
	if err != nil {
		t.Fatal(err)
	}
	defer reopened.Close()
	var executions atomic.Int32
	manager, err := taskrun.New(reopened.(conversation.TaskStore), func(context.Context, dispatch.Spec) (dispatch.Result, error) {
		executions.Add(1)
		return dispatch.Result{}, nil
	}, nil)
	if err != nil {
		t.Fatal(err)
	}
	defer manager.Close(t.Context())
	next, _ := newTestServer()
	next.persistSvc = &stubPersistSvc{store: reopened}
	client := taskObserverClient(t, next)
	ctx, cancel := context.WithTimeout(t.Context(), 5*time.Second)
	defer cancel()
	updates, err := client.SubscribeTasks(ctx, "owner")
	if err != nil {
		t.Fatal(err)
	}
	interrupted, preserved := false, false
	for {
		select {
		case update, ok := <-updates:
			if !ok || update.Err != nil {
				t.Fatalf("subscription ended: %v", update.Err)
			}
			if task := update.Event.GetTask(); task != nil {
				interrupted = task.Status == "interrupted"
			}
			if progress := update.Event.GetProgress(); progress != nil {
				preserved = progress.PayloadJson == `{"text":"preserved work"}`
			}
			if update.Event.GetSnapshotComplete() {
				if !interrupted || !preserved || executions.Load() != 0 {
					t.Fatalf("interrupted=%v preserved=%v executions=%d", interrupted, preserved, executions.Load())
				}
				cancel()
				for range updates {
				}
				return
			}
		case <-ctx.Done():
			t.Fatal(ctx.Err())
		}
	}
}

func TestTaskSubscriptionBudgetReviewStatus(t *testing.T) {
	for _, name := range []string{"undecided", "denied", "approved_then_failed"} {
		t.Run(name, func(t *testing.T) {
			s, store := newServerWithStore(t)
			const owner = "owner"
			workdir := t.TempDir()
			if err := store.EnsureConversation(t.Context(), owner, workdir, "fixture"); err != nil {
				t.Fatal(err)
			}
			ts := store.(conversation.TaskStore)
			const handoff = "Partial work — task NOT completed. 315 completed tool calls (5 reported errors).\nRecent executed actions:\n- example"
			const declined = "budget extension declined; partial work retained"
			const undecided = "budget review ended without a decision; partial work retained"
			partial := dispatch.Result{Text: handoff, Termination: "budget_extension_terminal", GrantedTools: []string{"read"}}
			resumed := make(chan struct{}, 1)
			m, err := taskrun.New(ts, func(ctx context.Context, spec dispatch.Spec) (dispatch.Result, error) {
				_, err := spec.BudgetPause(ctx, dispatch.BudgetPause{Checkpoint: []byte("fixture"), Iterations: 1, OriginalIterations: 1, Partial: partial})
				if err != nil {
					return partial, fmt.Errorf("%w\n%s", err, handoff)
				}
				resumed <- struct{}{}
				// Same diagnostic as denial: text must not drive the UI decision.
				return partial, errors.New(declined + "\n" + handoff)
			}, nil)
			if err != nil {
				t.Fatal(err)
			}
			t.Cleanup(func() { _ = m.Close(context.Background()) })
			if err := m.EnableBudgetExtensions(func(context.Context, string) bool { return true }); err != nil {
				t.Fatal(err)
			}
			ctx, cancel := context.WithTimeout(t.Context(), 5*time.Second)
			defer cancel()
			accepted, err := m.Launch(ctx, dispatch.Spec{ConversationID: owner, WorkDir: workdir, Task: "bounded", Mode: dispatch.Agentic})
			if err != nil {
				t.Fatal(err)
			}
			updates, err := taskObserverClient(t, s).SubscribeTasks(ctx, owner)
			if err != nil {
				t.Fatal(err)
			}
			await := func(status string) *proto.TaskLifecycleSnapshot {
				t.Helper()
				for {
					select {
					case update, ok := <-updates:
						if !ok || update.Err != nil {
							t.Fatalf("stream ended waiting for %s: %v", status, update.Err)
						}
						if task := update.Event.GetTask(); task != nil && task.TaskId == accepted.ID && task.Status == status {
							return task
						}
					case <-ctx.Done():
						t.Fatalf("waiting for %s: %v", status, ctx.Err())
					}
				}
			}
			paused := await("safe_paused")
			raw, err := store.(conversation.SafePauseStore).LoadSafePause(ctx, owner, accepted.ID)
			if err != nil {
				t.Fatal(err)
			}
			pause, err := taskrun.DecodeSafePause(raw)
			if err != nil || pause.Ledger.Pending == nil {
				t.Fatalf("missing durable pending request: %v", err)
			}
			reviewer, err := m.BindBudgetReviewer(owner)
			if err != nil {
				t.Fatal(err)
			}
			deny := name == "denied"
			want := declined
			switch name {
			case "undecided":
				scope, _ := reviewer.ClaimBudgetReview()
				if len(scope) == 0 {
					t.Fatal("no batch to miss")
				}
				for i := 0; i < taskrun.MaxReviewOffers; i++ {
					if err := reviewer.MissOffers(ctx, scope); err != nil {
						t.Fatal(err)
					}
					if i < taskrun.MaxReviewOffers-1 {
						if again, _ := reviewer.ClaimBudgetReview(); len(again) == 0 {
							t.Fatal("undecided review was declined before the offer limit")
						}
					}
				}
				want = undecided
			case "approved_then_failed":
				want += "\n" + handoff
				fallthrough
			case "denied":
				if err := reviewer.Decide(ctx, accepted.ID, pause.Ledger.Pending.ID, !deny); err != nil {
					t.Fatal(err)
				}
			}
			failed := await("failed")
			retained, err := ts.GetTask(ctx, owner, accepted.ID)
			if err != nil || !strings.Contains(retained.Error, handoff) ||
				(name != "approved_then_failed" && (!strings.Contains(string(retained.ResultJSON), "315 completed tool calls") || !strings.Contains(string(retained.ResultJSON), `"read"`))) {
				t.Fatalf("partial evidence lost: %+v %v", retained, err)
			}
			if failed.Error != want {
				t.Errorf("live child status: got %q, want %q", failed.Error, want)
			}
			if (len(resumed) != 0) != (name == "approved_then_failed") {
				t.Fatalf("unexpected resumed count: %d", len(resumed))
			}
			if paused.GetBudgetDenied() || failed.GetBudgetDenied() != deny {
				t.Fatalf("expected budget_denied=%v only on terminal snapshot; paused=%v failed=%v", deny, paused, failed)
			}
			// A restored tab receives this same terminal snapshot on re-subscription.
			updates, err = taskObserverClient(t, s).SubscribeTasks(ctx, owner)
			if err != nil {
				t.Fatal(err)
			}
			restored := await("failed")
			if restored.Error != want || restored.BudgetDenied != deny {
				t.Errorf("restored child status: got %q, denied=%v; want %q, denied=%v", restored.Error, restored.BudgetDenied, want, deny)
			}
		})
	}
}

// Exercise the two client transports used by attached and resumed chats. The
// terminal transition must expose the same diagnostic through both, without a
// model-driven follow-up turn.
func TestLandingSuiteDeliveryOverClient(t *testing.T) {
	s, _ := newServerWithStore(t)
	seedObservedTask(t, s, "owner", "outer", "delegate")
	if err := s.persistSvc.Store().EnsureSubagentConversation(t.Context(), "nested", "delegate", "", "sync", nil); err != nil {
		t.Fatal(err)
	}
	seedObservedTask(t, s, "nested", "suite_probe", "child")
	ctx, cancel := context.WithTimeout(t.Context(), 5*time.Second)
	defer cancel()
	client := taskObserverClient(t, s)
	updates, err := client.SubscribeTasks(ctx, "owner")
	if err != nil {
		t.Fatal(err)
	}
	const diagnostic = "Full suite failed at abc: --- FAIL: TestFixture; log: abc.log"
	terminal := conversation.TaskRecord{ParentID: "nested", ChildID: "child", ID: "suite_probe", Status: "failed", Error: diagnostic}
	for update := range updates {
		if update.Err != nil {
			t.Fatal(update.Err)
		}
		task := update.Event.GetTask()
		if task == nil || task.TaskId == "outer" {
			continue
		}
		if task.ChildId != "child" || task.ParentId != "nested" || task.TaskId != terminal.ID {
			t.Fatal(task)
		}
		if task.Status == "running" {
			if _, err := s.persistSvc.Store().(conversation.TaskStore).FinishTask(ctx, terminal); err != nil {
				t.Fatal(err)
			}
			continue
		}
		if task.Status != "failed" || task.Error != diagnostic {
			t.Fatal(task)
		}
		tabs, err := client.ListSubAgents(ctx, "nested")
		if err != nil || len(tabs) != 0 {
			t.Errorf("resume tabs: %+v %v", tabs, err)
		}
		turns, err := client.ResumeConversation(ctx, "owner")
		if err != nil || len(turns) != 1 || turns[0].Content != diagnostic {
			t.Fatalf("resume transcript: %+v %v", turns, err)
		}
		for _, id := range []string{"owner", "delegate", "nested", "foreign"} {
			history, err := s.persistSvc.Store().(conversation.HistoryReader).ReadHistory(ctx, id, conversation.HistoryQuery{TurnID: terminal.ID, Limit: 2})
			if err != nil || (id == "owner" && (len(history) != 1 || history[0].Content != diagnostic)) || (id != "owner" && len(history) != 0) {
				t.Fatalf("history %s: %+v %v", id, history, err)
			}
		}
		return
	}
	t.Fatal("subscription ended before failure")
}
