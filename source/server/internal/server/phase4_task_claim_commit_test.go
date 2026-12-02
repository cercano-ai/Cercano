package server

import (
	"context"
	"encoding/json"
	"errors"
	"sync/atomic"
	"testing"
	"time"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
	"cercano/source/server/internal/taskrun"
	"cercano/source/server/pkg/config"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

// Interpose on the typed replies, never on the transaction. Stop at the reply
// boundary so an independent connection can verify what actually committed.
type terminalReplyStore struct {
	phase4TaskStore
	reply func(conversation.TaskFinishOutcome, conversation.StorageResult) (conversation.TaskFinishOutcome, conversation.StorageResult)
}

func (s terminalReplyStore) FinishTaskResult(ctx context.Context, t conversation.TaskRecord) (conversation.TaskFinishOutcome, conversation.StorageResult) {
	return s.reply(s.phase4TaskStore.FinishTaskResult(ctx, t))
}

// The manager consumes the legacy error-only start reply. Use the typed
// SQLite method underneath to prove the transition before discarding its reply.
type startReplyStore struct {
	terminalReplyStore
	start func(context.Context, string, string) error
}

func (s startReplyStore) StartTask(ctx context.Context, parent, id string) error {
	return s.start(ctx, parent, id)
}

type claimReplyStore struct {
	phase4CompletionStore
	reply func(bool, conversation.StorageResult) (bool, conversation.StorageResult)
}

func (s claimReplyStore) ClaimTaskWakeResult(ctx context.Context, parent, id string) (bool, conversation.StorageResult) {
	return s.reply(s.phase4CompletionStore.ClaimTaskWakeResult(ctx, parent, id))
}

func TestPhase4TaskAndClaimCommitReplies(t *testing.T) {
	for _, mode := range []string{"lost-start-and-terminal", "lost-terminal", "lost-initial-claim", "acknowledged"} {
		t.Run(mode, func(t *testing.T) {
			t.Setenv("CERCANO_DISABLE_CREDENTIALS", "1")
			lostStart := mode == "lost-start-and-terminal"
			lostTerminal := lostStart || mode == "lost-terminal"
			for _, key := range []string{"HOME", "XDG_CONFIG_HOME", "XDG_DATA_HOME"} {
				t.Setenv(key, t.TempDir())
			}
			s, owned, owner, tasks := preparedWakeFixtureWithConfig(t, config.Config{OpenRuntime: "synthetic", CloudModel: "fixture"})
			ctx, cancel := context.WithTimeout(t.Context(), 10*time.Second)
			defer cancel()
			must := func(err error) {
				t.Helper()
				if err != nil {
					t.Fatal(err)
				}
			}
			must(tasks.HandleTaskNotification(owned, owner.Conversation, "one")) // unrelated fixture seed
			must(s.taskManager.Close(ctx))
			provider := phase4UseInProcessProvider(t, s, "handled")
			b := phase4FreshServer(t, ctx, s.coexistence.options)
			destination := phase4UseInProcessProvider(t, b, "unexpected replay")
			h := phase1CloseHarness{ctx: ctx, a: s, b: b, old: owner, stale: owned}
			h.serve(t)
			h.request.Owner.Conversation = owner.Conversation
			policy, err := s.GetCredentialPolicy(ctx, nil)
			must(err)
			if !policy.GetCredentialsDisabled() {
				t.Fatal("fixture credentials are enabled")
			}
			observeClose := func(want pb.TerminalCloseState) {
				t.Helper()
				reply, err := h.source.ObserveTerminalClose(ctx, &pb.ObserveTerminalCloseRequest{
					Target: s.coexistence.controlIdentity(), Owner: wireOwner(owner),
				})
				must(err)
				if reply.GetState() != want {
					t.Fatalf("terminal close state = %v, want %v", reply.GetState(), want)
				}
			}
			committed := make(chan bool, 1)
			gate, release := phase1Barrier()
			startGate, releaseStart := phase1Barrier()
			started := make(chan conversation.StorageResult, 1)
			startErr := errors.New("test: StartTask reply lost after commit")
			var starts, finishes atomic.Int32
			lost := errors.New("test: storage reply lost after commit")
			unknown := conversation.NewStorageResult(conversation.OutcomeUnknown, lost)
			terminal := terminalReplyStore{tasks.(phase4TaskStore), func(o conversation.TaskFinishOutcome, r conversation.StorageResult) (conversation.TaskFinishOutcome, conversation.StorageResult) {
				if finishes.Add(1) == 1 && lostTerminal {
					committed <- o.Applied && !o.AlreadyTerminal && r.Err == nil && r.Evidence() == conversation.OutcomeCommitted
					<-gate
					return conversation.TaskFinishOutcome{}, unknown
				}
				return o, r
			}}
			var store phase4TaskStore = terminal
			if lostStart {
				sqlite := tasks.(interface {
					StartTaskResult(context.Context, string, string) conversation.StorageResult
				})
				store = startReplyStore{terminal, func(c context.Context, parent, id string) error {
					first := starts.Add(1) == 1
					r := sqlite.StartTaskResult(c, parent, id)
					if first {
						started <- r
						<-startGate
						return startErr
					}
					return r.Err
				}}
			}
			claim := claimReplyStore{tasks.(phase4CompletionStore), func(ok bool, r conversation.StorageResult) (bool, conversation.StorageResult) {
				if !lostTerminal {
					committed <- ok && r.Err == nil && r.Evidence() == conversation.OutcomeCommitted
					<-gate
				}
				if mode == "lost-initial-claim" {
					return false, unknown
				}
				return ok, r
			}}
			s.persistSvc = ackFailureService{Service: s.persistSvc, store: claim}
			var callbacks, runs atomic.Int32
			m, err := taskrun.NewPreparedOwnedCompletion(store, func(context.Context, dispatch.Spec) (dispatch.Result, error) {
				runs.Add(1)
				return dispatch.Result{Text: "first terminal result"}, nil
			}, func(c context.Context, o broker.Owner, parent string) error {
				callbacks.Add(1)
				return s.notifyOwnedTaskChange(c, o, parent)
			}, s.coexistence.admission, s.resolvePreparedTaskOwner)
			must(err)
			s.taskManager = m
			defer func() {
				// On early failure unblock both replies before joining the producer.
				releaseStart()
				release()
				cleanup, cancel := context.WithTimeout(context.Background(), 10*time.Second)
				defer cancel()
				if err := m.Close(cleanup); err != nil {
					t.Errorf("drain task producer: %v", err)
				}
			}()
			task, err := m.Launch(owned, dispatch.Spec{ConversationID: owner.Conversation, Task: "fixture"})
			must(err)
			reader := b.coexistence.store.(conversation.TaskStore)
			var startTicket string
			if lostStart {
				select {
				case r := <-started:
					if r.Err != nil || r.Evidence() != conversation.OutcomeCommitted {
						t.Fatalf("StartTask did not commit: %v (%v)", r.Err, r.Evidence())
					}
				case <-ctx.Done():
					t.Fatalf("waiting for StartTask commit: %v", ctx.Err())
				}
				row, err := reader.GetTask(ctx, owner.Conversation, task.ID)
				must(err)
				if row.Status != "running" || row.Error != "" || row.NotificationPending || row.WakeClaimed {
					t.Fatalf("unexpected durable task with start reply held: %+v", row)
				}
				h.closeTerminal(t)
				observeClose(terminalPending)
				h.durable(t, "owned", owner.Host, owner.Epoch)
				pre := s.coexistence.admission.Snapshot(owner)
				if !pre.Draining || len(pre.Tickets) != 1 || pre.Tickets[0].OriginalOwner != owner || pre.Tickets[0].OperationID != task.ID {
					t.Fatalf("close did not retain the starting task: %+v", pre)
				}
				startTicket = pre.Tickets[0].ID
				releaseStart()
			}
			select {
			case ok := <-committed:
				if !ok {
					t.Fatal("interposed call did not commit")
				}
			case <-ctx.Done():
				t.Fatal(ctx.Err())
			}
			checkRow := func(pending, claimed bool) string {
				t.Helper()
				row, err := reader.GetTask(ctx, owner.Conversation, task.ID)
				must(err)
				var first dispatch.Result
				must(json.Unmarshal(row.ResultJSON, &first))
				wantStatus, wantText, wantError := "completed", "first terminal result", ""
				if lostStart {
					wantStatus, wantText, wantError = "failed", "", startErr.Error()
				}
				if row.Status != wantStatus || first.Text != wantText || row.Error != wantError || row.NotificationPending != pending || row.WakeClaimed != claimed {
					t.Fatalf("unexpected durable task: %+v", row)
				}
				return string(row.ResultJSON)
			}
			claimed := !lostTerminal
			first := checkRow(true, claimed)
			blocked := mode != "acknowledged"
			if blocked && !lostStart {
				// Start ordinary terminal close before storage returns to the producer.
				h.closeTerminal(t)
				h.durable(t, "owned", owner.Host, owner.Epoch)
			}
			if lostStart {
				h.durable(t, "owned", owner.Host, owner.Epoch)
			}
			release()
			_, err = m.Wait(ctx, owner.Conversation, task.ID)
			if !claimed {
				if !errors.Is(err, lost) {
					t.Fatalf("terminal error = %v", err)
				}
			} else {
				must(err)
			}
			must(m.Close(ctx))
			s.taskWakeWG.Wait()
			if lostStart {
				outcomes := m.UnresolvedTerminalOutcomes(owner.Conversation)
				if len(outcomes) != 1 || outcomes[task.ID] != lost {
					t.Fatalf("missing exact terminal persistence error: %v", outcomes)
				}
			}
			snap := s.coexistence.admission.Snapshot(owner)
			if blocked {
				if len(snap.Tickets) != 1 || snap.Tickets[0].OriginalOwner != owner || !snap.Tickets[0].Scope.Sealed || snap.Tickets[0].Scope.UnknownWrites != 1 || snap.Tickets[0].Scope.OutstandingJoins != 0 {
					t.Fatalf("returned producer did not retain exact unknown write: %+v", snap.Tickets)
				}
				if lostStart {
					d := snap.Tickets[0]
					// Start is an execution error at this boundary; only the
					// lost terminal reply is an unknown scoped write.
					if d.ID != startTicket || d.OperationID != task.ID || !d.Unresolved || snap.UnresolvedWork != 1 || d.InitialKind != broker.TaskAcceptanceWork || d.CurrentKind != broker.PersistenceWork || d.Scope != (broker.ScopeDiagnostic{Sealed: true, UnknownWrites: 1}) {
						t.Fatalf("unexpected task ticket uncertainty: %+v", snap)
					}
				}
			} else if len(snap.Tickets) != 0 {
				t.Fatalf("acknowledged producer retained: %+v", snap.Tickets)
			}
			if !blocked {
				h.closeTerminal(t)
			}
			if lostStart {
				observeClose(terminalBlocked)
				reply, err := h.dest.LifecycleResume(ctx, h.request)
				// The existing terminal drain conflicts with cooperative handover.
				if status.Code(err) != codes.Unknown || status.Convert(err).Message() != broker.ErrAdmissionBusy.Error() || reply.GetCurrentOwner() || reply.GetReady() {
					t.Fatalf("ordinary resume did not refuse unresolved persistence: %v %v", reply, err)
				}
				h.durable(t, "owned", owner.Host, owner.Epoch)
			} else {
				h.resume(t, blocked)
			}
			b.taskWakeWG.Wait()
			s.taskWakeWG.Wait()
			if checkRow(blocked, claimed) != first {
				t.Fatal("close/resume changed first terminal result")
			}
			wantCallbacks := int32(1)
			if !claimed {
				wantCallbacks = 0
			}
			wantFollowups := 1
			if blocked {
				wantFollowups = 0
			}
			wantRuns := int32(1)
			if lostStart {
				wantRuns = 0
				pending, err := reader.PendingTasks(ctx, owner.Conversation)
				must(err)
				if len(pending) != 1 || pending[0].ID != task.ID || pending[0].WakeClaimed {
					t.Fatalf("expected one pending unclaimed notice: %+v", pending)
				}
				if starts.Load() != 1 || finishes.Load() != 1 {
					t.Fatalf("replayed task writes: starts=%d finishes=%d", starts.Load(), finishes.Load())
				}
			}
			if runs.Load() != wantRuns || callbacks.Load() != wantCallbacks || provider.calls != wantFollowups || destination.calls != 0 {
				t.Fatalf("executions=%d callbacks=%d source turns=%d destination turns=%d", runs.Load(), callbacks.Load(), provider.calls, destination.calls)
			}
		})
	}
}
