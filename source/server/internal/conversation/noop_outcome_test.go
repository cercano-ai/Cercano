package conversation

import (
	"context"
	"errors"
	"path/filepath"
	"testing"
)

func TestNoopProofDoesNotHideSQLOrCommitFailure(t *testing.T) {
	for _, operation := range []string{"turn", "task"} {
		for _, phase := range []string{"sql", "commit"} {
			t.Run(operation+"/"+phase, func(t *testing.T) {
				ctx := context.Background()
				store, err := Open(filepath.Join(t.TempDir(), "store.db"))
				if err != nil {
					t.Fatal(err)
				}
				defer store.Close()
				s := store.(*sqliteStore)
				must := func(err error) {
					t.Helper()
					if err != nil {
						t.Fatal(err)
					}
				}
				must(s.EnsureConversation(ctx, "parent", "", ""))
				must(s.InitTasks(ctx))
				task := TaskRecord{ID: "task", ParentID: "parent", Status: "accepted"}
				must(s.InsertTask(ctx, task))
				table, event := "turns", "INSERT"
				if operation == "task" {
					table, event = "delegated_tasks", "UPDATE"
				}
				body := "SELECT RAISE(ABORT,'private sql error');"
				if phase == "commit" {
					_, err = s.db.Exec(`CREATE TABLE commit_probe(id INTEGER PRIMARY KEY, parent INTEGER REFERENCES commit_probe(id) DEFERRABLE INITIALLY DEFERRED)`)
					must(err)
					body = "INSERT INTO commit_probe VALUES(1,2);"
				}
				_, err = s.db.Exec("CREATE TRIGGER reject_mutation AFTER " + event + " ON " + table + " BEGIN " + body + " END")
				must(err)
				if operation == "turn" {
					err = s.Append(ctx, Turn{ConversationID: "parent", Role: "user", Content: "fixture"})
				} else {
					task.Status = "completed"
					var outcome TaskFinishOutcome
					outcome, err = s.FinishTaskWithOutcome(ctx, task)
					if outcome.Applied || outcome.AlreadyTerminal {
						t.Fatalf("false proof: %+v", outcome)
					}
				}
				if err == nil {
					t.Fatal("injection did not fail")
				}
				if _, ok := err.(*TurnWriteRefused); ok {
					t.Fatal("SQL/commit classified as preflight")
				}
				var mutation *MutationError
				if phase == "commit" && operation == "task" && !errors.As(err, &mutation) {
					t.Fatalf("commit uncertainty missing: %v", err)
				}
			})
		}
	}
}
