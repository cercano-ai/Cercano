package taskrun

import (
	"context"
	"database/sql"
	"os"
	"path/filepath"
	"testing"
	"time"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
)

func TestPreparedLegacyStoreCompletionWithoutExtensions(t *testing.T) {
	ctx := t.Context()
	must := func(err error) {
		t.Helper()
		if err != nil {
			t.Fatal(err)
		}
	}
	dir, err := filepath.EvalSymlinks(t.TempDir())
	must(err)
	must(os.Chmod(dir, 0700))
	path := filepath.Join(dir, "legacy.db")
	must(conversation.PrepareDevelopmentStore(ctx, path))
	db, err := sql.Open("sqlite", path)
	must(err)
	_, err = db.Exec("ALTER TABLE delegated_tasks DROP COLUMN pause_json")
	must(err)
	must(db.Close())
	// Real prepared startup: OpenCoexistence, then a manager that does NOT call InitTasks.
	store, err := conversation.OpenCoexistence(ctx, path, conversation.DevelopmentCoexistenceDeclaration())
	must(err)
	defer store.Close()
	owner, err := conversation.AcquireOwnership(ctx, store, "parent", "host")
	must(err)
	defer owner.Close()
	must(store.EnsureConversation(conversation.WithOwnership(ctx, owner), "parent", "", ""))
	admission := broker.NewAdmission("host")
	must(admission.RegisterOwner(broker.Owner{Conversation: "parent", Host: "host", Epoch: owner.Epoch()}))
	manager, err := NewPreparedOwnedCompletion(store.(conversation.TaskStore), func(context.Context, dispatch.Spec) (dispatch.Result, error) {
		return dispatch.Result{}, nil
	}, func(context.Context, broker.Owner, string) error { return nil }, admission, func(context.Context, string) (*conversation.Ownership, error) { return owner, nil })
	must(err)
	defer manager.Close(context.Background())
	// No budget/safe-pause extensions installed. Ordinary completion still references pause_json.
	task, err := manager.Launch(ctx, dispatch.Spec{ConversationID: "parent", Task: "ordinary delegated work"})
	must(err)
	waitCtx, cancel := context.WithTimeout(ctx, 5*time.Second)
	defer cancel()
	outcome, err := manager.Wait(waitCtx, "parent", task.ID)
	must(err)
	if outcome.Status != "completed" || !outcome.NotificationPending {
		t.Fatalf("outcome: %+v", outcome)
	}
}
