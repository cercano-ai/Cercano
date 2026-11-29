package taskrun

import (
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
	"context"
	"path/filepath"
	"testing"
)

// Real SQLite reproduction: another terminal writer wins while execution joins.
func TestDuplicateTerminalDoesNotBlockRelease(t *testing.T) {
	ctx := context.Background()
	path := filepath.Join(t.TempDir(), "tasks.db")
	must := func(err error) {
		t.Helper()
		if err != nil {
			t.Fatal(err)
		}
	}
	must(conversation.PrepareCoexistence(ctx, path))
	store, err := conversation.OpenCoexistence(ctx, path, conversation.CurrentCoexistenceDeclaration())
	must(err)
	defer store.Close()
	owner, err := conversation.AcquireOwnership(ctx, store, "parent", "A")
	must(err)
	defer owner.Close()
	owned := conversation.WithOwnership(ctx, owner)
	must(store.EnsureConversation(owned, "parent", "", ""))
	admission := broker.NewAdmission("A")
	identity := broker.Owner{Conversation: "parent", Host: "A", Epoch: owner.Epoch()}
	must(admission.RegisterOwner(identity))
	entered, release := make(chan struct{}), make(chan struct{})
	tasks := store.(conversation.TaskStore)
	m, err := NewPreparedOwned(tasks, func(context.Context, dispatch.Spec) (dispatch.Result, error) {
		close(entered)
		<-release
		return dispatch.Result{Text: "loser"}, nil
	}, nil, admission, func(context.Context, string) (*conversation.Ownership, error) { return owner, nil })
	must(err)
	defer m.cancel()
	task, err := m.Launch(ctx, dispatch.Spec{ConversationID: "parent", Task: "fixture"})
	must(err)
	<-entered
	task.Status = "completed"
	task.ResultJSON = []byte(`{"text":"winner"}`)
	applied, err := tasks.FinishTask(owned, task)
	must(err)
	if !applied {
		t.Fatal("first finish rejected")
	}
	won, err := tasks.ClaimTaskWake(owned, "parent", task.ID)
	must(err)
	if !won {
		t.Fatal("wake not claimed")
	}
	close(release)
	m.wg.Wait()
	got, err := tasks.GetTask(ctx, "parent", task.ID)
	must(err)
	if string(got.ResultJSON) != string(task.ResultJSON) {
		t.Fatalf("first result overwritten: %s", got.ResultJSON)
	}
	t.Logf("durable status=%s; snapshot=%+v", got.Status, admission.Snapshot(identity))
	_, err = admission.CloseOwner(identity, nil)
	must(err)
	must(owner.Release(ctx))
	next, err := conversation.AcquireOwnership(ctx, store, "parent", "B")
	must(err)
	defer next.Close()
	won, err = tasks.ClaimTaskWake(conversation.WithOwnership(ctx, next), "parent", task.ID)
	must(err)
	if won {
		t.Fatal("duplicate reset claimed wake")
	}
}
