package conversation

import (
	"database/sql"
	"encoding/json"
	"os"
	"path/filepath"
	"testing"
	"time"
)

// Model the last task schema, not a live database. Reopen must migrate without
// relying on a manager calling InitTasks (prepared managers never do).
func TestLegacyTaskPauseMigration(t *testing.T) {
	for _, mode := range []string{"ordinary", "fixture", "development"} {
		t.Run(mode, func(t *testing.T) {
			ctx := t.Context()
			dir, err := filepath.EvalSymlinks(t.TempDir())
			if err != nil {
				t.Fatal(err)
			}
			if err := os.Chmod(dir, 0700); err != nil {
				t.Fatal(err)
			}
			path := filepath.Join(dir, "legacy.db")
			must := func(err error) {
				t.Helper()
				if err != nil {
					t.Fatal(err)
				}
			}
			if mode == "ordinary" {
				s, err := Open(path)
				must(err)
				must(s.(TaskStore).InitTasks(ctx))
				must(s.Close())
			} else if mode == "fixture" {
				must(PrepareCoexistence(ctx, path))
			} else {
				must(PrepareDevelopmentStore(ctx, path))
			}
			db, err := sql.Open("sqlite", path)
			must(err)
			_, err = db.Exec("ALTER TABLE delegated_tasks DROP COLUMN pause_json")
			must(err)
			must(db.Close())
			open := func() Store {
				var s Store
				var err error
				if mode == "ordinary" {
					s, err = Open(path)
				} else {
					d := CurrentCoexistenceDeclaration()
					if mode == "development" {
						d = DevelopmentCoexistenceDeclaration()
					}
					s, err = OpenCoexistence(ctx, path, d)
				}
				must(err)
				return s
			}
			for attempt := 0; attempt < 2; attempt++ {
				s := open()
				owned := ctx
				var owner *Ownership
				if mode != "ordinary" {
					owner, err = AcquireOwnership(ctx, s, "parent", "host")
					must(err)
					owned = WithOwnership(ctx, owner)
				}
				must(s.EnsureConversation(owned, "parent", "", ""))
				tasks := s.(TaskStore)
				id := "complete"
				if attempt == 1 {
					id = "pause"
				}
				must(tasks.InsertTask(owned, TaskRecord{ID: id, ParentID: "parent", Status: "accepted", Task: "work", CreatedAt: time.Now(), UpdatedAt: time.Now()}))
				must(tasks.StartTask(owned, "parent", id))
				if attempt == 1 {
					ok, err := s.(SafePauseStore).CommitSafePause(owned, "parent", id, nil, json.RawMessage(`{"checkpoint":1}`), json.RawMessage(`{"partial":true}`))
					must(err)
					if !ok {
						t.Fatal("pause not committed")
					}
				}
				status := "completed"
				if attempt == 1 {
					status = "stopped"
				}
				ok, err := tasks.FinishTask(owned, TaskRecord{ID: id, ParentID: "parent", Status: status})
				must(err)
				if !ok {
					t.Fatal("completion not committed")
				}
				got, err := tasks.GetTask(owned, "parent", id)
				must(err)
				if got.Status != status || !got.NotificationPending {
					t.Fatalf("outcome: %+v", got)
				}
				if attempt == 1 && string(got.ResultJSON) != `{"partial":true}` {
					t.Fatalf("lost partial result: %s", got.ResultJSON)
				}
				if owner != nil {
					must(owner.Release(ctx))
					must(owner.Close())
				}
				must(s.Close())
			}
		})
	}
}
