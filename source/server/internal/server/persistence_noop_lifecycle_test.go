package server

import (
	"context"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
	persistsvc "cercano/source/server/internal/hostsvc/persistence"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/taskrun"
)

// Isolated real SQLite/service paths, not a claim about historical tickets.
func TestProvenPersistenceNoopReleaseAndResume(t *testing.T) {
	for _, mode := range []string{"canceled-user", "duplicate-terminal"} {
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
			old, err := a.Retain(ctx, "chat")
			must(err)
			cap := a.coexistence.owners["chat"]
			owned := conversation.WithOwnership(ctx, cap)
			store := a.coexistence.store
			must(store.EnsureConversation(owned, "chat", "", ""))
			if mode == "canceled-user" {
				ticket, err := a.AdmitRetainedWork(old, broker.ForegroundWork)
				must(err)
				work := persistsvc.WithWriteFailure(owned, func(_ error) { _ = ticket.PersistenceFailed(broker.CauseTurnWrite) })
				ag := agent.NewAgent(nil, nil, agent.WithPersistentStore(store))
				canceled, stop := context.WithCancel(work)
				stop()
				persistsvc.New(ag, nil, nil, nil, nil, nil, nil, nil).PersistTurn(canceled, "chat", llm.Message{Role: llm.RoleUser, Blocks: []llm.Block{{Type: llm.BlockText, Text: "fixture"}}})
				if err := persistsvc.WriteFailure(work); err != nil {
					t.Fatal(err)
				}
				turns, err := store.GetTurns(ctx, "chat")
				must(err)
				if len(turns) != 0 {
					t.Fatal("canceled append mutated turns")
				}
				must(ticket.Complete())
			} else {
				entered, finish := make(chan struct{}), make(chan struct{})
				tasks := store.(conversation.TaskStore)
				m, err := taskrun.NewPreparedOwned(tasks, func(context.Context, dispatch.Spec) (dispatch.Result, error) {
					close(entered)
					<-finish
					return dispatch.Result{Text: "loser"}, nil
				}, nil, a.coexistence.admission, func(context.Context, string) (*conversation.Ownership, error) { return cap, nil })
				must(err)
				task, err := m.Launch(ctx, dispatch.Spec{ConversationID: "chat", Task: "fixture"})
				must(err)
				<-entered
				task.Status = "completed"
				task.ResultJSON = []byte(`{"text":"winner"}`)
				applied, err := tasks.FinishTask(owned, task)
				must(err)
				if !applied {
					t.Fatal("first writer rejected")
				}
				close(finish)
				must(m.Close(ctx))
				got, err := tasks.GetTask(ctx, "chat", task.ID)
				must(err)
				if string(got.ResultJSON) != string(task.ResultJSON) {
					t.Fatal("first terminal result lost")
				}
			}
			must(a.ReleaseRetained(ctx, old, nil))
			durable, err := conversation.ReadOwnership(ctx, store, "chat")
			must(err)
			if durable.State != "released" {
				t.Fatalf("not durably released: %+v", durable)
			}
			client, endpoint := serveCutoverFixture(t, b)
			got, err := client.LifecycleResume(ctx, resumeRequest(b, endpoint))
			must(err)
			if !got.GetReady() || got.GetOwner().GetHost() != "B" || got.GetOwner().GetEpoch() == old.Epoch {
				t.Fatalf("new-owner resume failed: %v", got)
			}
		})
	}
}
