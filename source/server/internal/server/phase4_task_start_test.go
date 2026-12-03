package server

import (
	"context"
	"errors"
	"sync/atomic"
	"testing"
	"time"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
	"cercano/source/server/internal/taskrun"
	pb "cercano/source/server/pkg/proto"
)

type phase4StartProbe struct {
	phase4TaskStore
	start func(context.Context, string, string) conversation.StorageResult
}

func (s phase4StartProbe) StartTask(ctx context.Context, parent, id string) error {
	return s.StartTaskResult(ctx, parent, id).Err
}

func (s phase4StartProbe) StartTaskResult(ctx context.Context, parent, id string) conversation.StorageResult {
	return s.start(ctx, parent, id)
}

func TestPhase4TaskStartCloseResume(t *testing.T) {
	for _, mode := range []string{"lost-start", "panic-after-commit", "not-entered", "acknowledged"} {
		t.Run(mode, func(t *testing.T) {
			t.Setenv("CERCANO_DISABLE_CREDENTIALS", "1")
			for _, key := range []string{"HOME", "XDG_CONFIG_HOME", "XDG_DATA_HOME"} {
				t.Setenv(key, t.TempDir())
			}
			h := newPhase1CloseHarness(t)
			h.serve(t)
			must := func(err error) {
				t.Helper()
				if err != nil {
					t.Fatal(err)
				}
			}
			policy, err := h.a.GetCredentialPolicy(h.ctx, nil)
			must(err)
			if !policy.GetCredentialsDisabled() {
				t.Fatal("fixture credentials are enabled")
			}
			store := h.a.coexistence.store.(interface {
				phase4TaskStore
				StartTaskResult(context.Context, string, string) conversation.StorageResult
			})
			reader := h.b.coexistence.store.(conversation.TaskStore)
			startGate, releaseStart := phase1Barrier()
			callbackGate, releaseCallback := phase1Barrier()
			started := make(chan conversation.StorageResult, 1)
			callbackEntered := make(chan struct{}, 1)
			var starts, finishes, callbacks, runs, resolves atomic.Int32
			startPanic := errors.New("start storage panicked after commit")
			startErr := errors.New("start reply lost after commit")
			if mode == "not-entered" {
				startErr = errors.New("start refused before entry")
			}
			terminal := terminalReplyStore{store, func(o conversation.TaskFinishOutcome, r conversation.StorageResult) (conversation.TaskFinishOutcome, conversation.StorageResult) {
				finishes.Add(1)
				if !o.Applied || o.AlreadyTerminal || r.Err != nil || r.Evidence() != conversation.OutcomeCommitted {
					t.Errorf("terminal write not acknowledged: %+v, %+v", o, r)
				}
				return o, r
			}}
			probe := phase4StartProbe{terminal, func(ctx context.Context, parent, id string) conversation.StorageResult {
				if starts.Add(1) != 1 {
					t.Error("start replayed")
					return conversation.NewStorageResult(conversation.OutcomeNotEntered, startErr)
				}
				var r conversation.StorageResult
				if mode == "not-entered" {
					r = conversation.NewStorageResult(conversation.OutcomeNotEntered, startErr)
				} else {
					r = store.StartTaskResult(ctx, parent, id)
				}
				started <- r
				<-startGate
				switch mode {
				case "lost-start":
					return conversation.NewStorageResult(conversation.OutcomeUnknown, startErr)
				case "panic-after-commit":
					panic(startPanic)
				default:
					return r
				}
			}}
			cap := h.a.coexistence.owners[h.old.Conversation]
			m, err := taskrun.NewPreparedOwnedCompletion(probe, func(context.Context, dispatch.Spec) (dispatch.Result, error) {
				runs.Add(1)
				return dispatch.Result{Text: "ran once"}, nil
			}, func(_ context.Context, owner broker.Owner, parent string) error {
				if owner != h.old || parent != h.old.Conversation {
					t.Errorf("callback changed owner: %+v / %q", owner, parent)
				}
				if callbacks.Add(1) == 1 {
					callbackEntered <- struct{}{}
					<-callbackGate
				}
				return nil
			}, h.a.coexistence.admission, func(context.Context, string) (*conversation.Ownership, error) {
				resolves.Add(1)
				return cap, nil
			})
			must(err)
			defer func() {
				releaseStart()
				releaseCallback()
				ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
				defer cancel()
				must(m.Close(ctx))
			}()
			task, err := m.Launch(h.stale, dispatch.Spec{ConversationID: h.old.Conversation, Task: "fixture"})
			must(err)
			state, evidence := "running", conversation.OutcomeCommitted
			if mode == "not-entered" {
				state, evidence = "accepted", conversation.OutcomeNotEntered
			}
			select {
			case r := <-started:
				if r.Evidence() != evidence || (mode != "not-entered" && r.Err != nil) {
					t.Fatalf("unexpected real start reply: %+v", r)
				}
			case <-h.ctx.Done():
				t.Fatal(h.ctx.Err())
			}
			read := func() conversation.TaskRecord {
				t.Helper()
				row, err := reader.GetTask(h.ctx, h.old.Conversation, task.ID)
				must(err)
				return row
			}
			if row := read(); row.Status != state || row.Error != "" || row.NotificationPending || row.WakeClaimed {
				t.Fatalf("row with start reply held: %+v", row)
			}
			h.closeTerminal(t)
			closeReq := &pb.ObserveTerminalCloseRequest{Target: h.a.coexistence.controlIdentity(), Owner: wireOwner(h.old)}
			observe := func(want pb.TerminalCloseState) {
				t.Helper()
				r, err := h.source.ObserveTerminalClose(h.ctx, closeReq)
				must(err)
				if r.GetState() != want {
					t.Errorf("close state = %v, want %v", r.GetState(), want)
				}
			}
			snapshot := func() broker.AdmissionSnapshot { return h.a.coexistence.admission.Snapshot(h.old) }
			observe(terminalPending)
			h.durable(t, "owned", h.old.Host, h.old.Epoch)
			pre := snapshot()
			if !pre.Draining || len(pre.Tickets) != 1 || pre.Tickets[0].OriginalOwner != h.old || pre.Tickets[0].OperationID != task.ID || pre.Tickets[0].CurrentKind != broker.TaskExecutionWork {
				t.Fatalf("expected exact starting ticket: %+v", pre)
			}
			if pre.Tickets[0].Scope.UnreportedWrites != 1 {
				t.Errorf("start not registered before storage: %+v", pre)
			}
			releaseStart()
			select {
			case <-callbackEntered:
			case <-h.ctx.Done():
				t.Fatal(h.ctx.Err())
			}
			unknown, wantRuns, wantStatus, wantError := 0, int32(1), "completed", ""
			if mode != "acknowledged" {
				wantRuns, wantStatus, wantError = 0, "failed", startErr.Error()
			}
			if mode == "lost-start" || mode == "panic-after-commit" {
				unknown = 1
			}
			if mode == "panic-after-commit" {
				wantError = "task executor panic: " + startPanic.Error()
			}
			first := read()
			if first.Status != wantStatus || first.Error != wantError || !first.NotificationPending || first.WakeClaimed {
				t.Fatalf("row after acknowledged terminal write: %+v", first)
			}
			kind, closeState := broker.CallbackWork, terminalPending
			if unknown != 0 {
				// An unresolved ticket cannot advance, but the callback join
				// still belongs to that same ticket.
				kind, closeState = broker.TaskExecutionWork, terminalBlocked
			}
			held := snapshot().Tickets
			if len(held) != 1 || held[0].ID != pre.Tickets[0].ID || held[0].OriginalOwner != h.old || held[0].CurrentKind != kind || held[0].Scope != (broker.ScopeDiagnostic{OutstandingJoins: 1, UnknownWrites: unknown}) {
				t.Errorf("wrong ticket while callback is held: %+v", held)
			}
			observe(closeState)
			h.durable(t, "owned", h.old.Host, h.old.Epoch)
			releaseCallback()
			must(m.Close(h.ctx))
			post := snapshot()
			if unknown != 0 {
				if !post.Closed || post.Open || post.UnresolvedWork != 1 {
					t.Errorf("expected fenced owner with one unresolved ticket: %+v", post)
				}
				if len(post.Tickets) != 1 || post.Tickets[0].ID != pre.Tickets[0].ID || post.Tickets[0].OriginalOwner != h.old || post.Tickets[0].OperationID != task.ID || !post.Tickets[0].Unresolved || post.Tickets[0].Scope != (broker.ScopeDiagnostic{Sealed: true, UnknownWrites: 1}) {
					t.Errorf("start uncertainty lost after producer joined: %+v", post)
				}
				observe(terminalBlocked)
			} else {
				if len(post.Tickets) != 0 {
					t.Fatalf("settled start retained ticket: %+v", post)
				}
			}
			if unknown == 0 {
				// Producer join is not the asynchronous durable release/unlock.
				complete, err := waitTerminalClose(h.ctx, h.source, closeReq)
				must(err)
				if !complete {
					t.Fatal("settled close did not complete")
				}
			}
			h.resume(t, unknown != 0)
			after := read()
			if after.Status != first.Status || after.Error != first.Error || string(after.ResultJSON) != string(first.ResultJSON) || !after.NotificationPending || after.WakeClaimed {
				t.Fatalf("resume changed terminal result or notice: %+v", after)
			}
			if starts.Load() != 1 || finishes.Load() != 1 || callbacks.Load() != 1 || resolves.Load() != 1 || runs.Load() != wantRuns {
				t.Fatalf("starts=%d finishes=%d callbacks=%d owner resolutions=%d executions=%d", starts.Load(), finishes.Load(), callbacks.Load(), resolves.Load(), runs.Load())
			}
		})
	}
}
