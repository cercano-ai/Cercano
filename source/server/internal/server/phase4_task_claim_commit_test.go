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

type claimReplyStore struct {
	phase4CompletionStore
	reply func(bool, conversation.StorageResult) (bool, conversation.StorageResult)
}

func (s claimReplyStore) ClaimTaskWakeResult(ctx context.Context, parent, id string) (bool, conversation.StorageResult) {
	return s.reply(s.phase4CompletionStore.ClaimTaskWakeResult(ctx, parent, id))
}

func TestPhase4TaskAndClaimCommitReplies(t *testing.T) {
	for _, mode := range []string{"lost-terminal", "lost-initial-claim", "acknowledged"} {
		t.Run(mode, func(t *testing.T) {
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
			committed := make(chan bool, 1)
			gate, release := phase1Barrier()
			defer release()
			lost := errors.New("test: storage reply lost after commit")
			unknown := conversation.NewStorageResult(conversation.OutcomeUnknown, lost)
			terminal := terminalReplyStore{tasks.(phase4TaskStore), func(o conversation.TaskFinishOutcome, r conversation.StorageResult) (conversation.TaskFinishOutcome, conversation.StorageResult) {
				if mode == "lost-terminal" {
					committed <- o.Applied && !o.AlreadyTerminal && r.Err == nil && r.Evidence() == conversation.OutcomeCommitted
					<-gate
					return conversation.TaskFinishOutcome{}, unknown
				}
				return o, r
			}}
			claim := claimReplyStore{tasks.(phase4CompletionStore), func(ok bool, r conversation.StorageResult) (bool, conversation.StorageResult) {
				committed <- ok && r.Err == nil && r.Evidence() == conversation.OutcomeCommitted
				<-gate
				if mode == "lost-initial-claim" {
					return false, unknown
				}
				return ok, r
			}}
			s.persistSvc = ackFailureService{Service: s.persistSvc, store: claim}
			var callbacks, runs atomic.Int32
			m, err := taskrun.NewPreparedOwnedCompletion(terminal, func(context.Context, dispatch.Spec) (dispatch.Result, error) {
				runs.Add(1)
				return dispatch.Result{Text: "first terminal result"}, nil
			}, func(c context.Context, o broker.Owner, parent string) error {
				callbacks.Add(1)
				return s.notifyOwnedTaskChange(c, o, parent)
			}, s.coexistence.admission, s.resolvePreparedTaskOwner)
			must(err)
			s.taskManager = m
			task, err := m.Launch(owned, dispatch.Spec{ConversationID: owner.Conversation, Task: "fixture"})
			must(err)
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
				row, err := b.coexistence.store.(conversation.TaskStore).GetTask(ctx, owner.Conversation, task.ID)
				must(err)
				var first dispatch.Result
				must(json.Unmarshal(row.ResultJSON, &first))
				if row.Status != "completed" || first.Text != "first terminal result" || row.NotificationPending != pending || row.WakeClaimed != claimed {
					t.Fatalf("unexpected durable task: %+v", row)
				}
				return string(row.ResultJSON)
			}
			claimed := mode != "lost-terminal"
			first := checkRow(true, claimed)
			blocked := mode != "acknowledged"
			if blocked {
				// Start ordinary terminal close before storage returns to the producer.
				h.closeTerminal(t)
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
			snap := s.coexistence.admission.Snapshot(owner)
			if blocked {
				if len(snap.Tickets) != 1 || snap.Tickets[0].OriginalOwner != owner || !snap.Tickets[0].Scope.Sealed || snap.Tickets[0].Scope.UnknownWrites != 1 || snap.Tickets[0].Scope.OutstandingJoins != 0 {
					t.Fatalf("returned producer did not retain exact unknown write: %+v", snap.Tickets)
				}
			} else if len(snap.Tickets) != 0 {
				t.Fatalf("acknowledged producer retained: %+v", snap.Tickets)
			}
			if !blocked {
				h.closeTerminal(t)
			}
			h.resume(t, blocked)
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
			if runs.Load() != 1 || callbacks.Load() != wantCallbacks || provider.calls != wantFollowups || destination.calls != 0 {
				t.Fatalf("executions=%d callbacks=%d source turns=%d destination turns=%d", runs.Load(), callbacks.Load(), provider.calls, destination.calls)
			}
		})
	}
}
