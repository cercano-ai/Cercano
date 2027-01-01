package conversation

import (
	"context"
	"database/sql"
	"os"
	"path/filepath"
	"testing"
)

// Stores from before the planning column gain it on open, for both kinds of
// store, and the flag then survives reopening.
func TestPlanningMigrationAndReopen(t *testing.T) {
	for _, owned := range []bool{false, true} {
		t.Run(map[bool]string{false: "ordinary", true: "chat-bound"}[owned], func(t *testing.T) {
			ctx := t.Context()
			must := func(err error) {
				t.Helper()
				if err != nil {
					t.Fatal(err)
				}
			}
			dir, err := filepath.EvalSymlinks(t.TempDir())
			must(err)
			must(os.Chmod(dir, 0o700))
			path := filepath.Join(dir, "conversations.db")
			if owned {
				must(PrepareCoexistence(ctx, path))
			}
			open := func() *sqliteStore {
				t.Helper()
				var s Store
				var err error
				if owned {
					s, err = OpenCoexistence(ctx, path, CurrentCoexistenceDeclaration())
				} else {
					s, err = Open(path)
				}
				must(err)
				t.Cleanup(func() { _ = s.Close() })
				return s.(*sqliteStore)
			}
			write := func(s *sqliteStore, id string, run func(context.Context) error) {
				t.Helper()
				if !owned {
					must(run(ctx))
					return
				}
				owner, err := AcquireOwnership(ctx, s, id, "planning-test")
				must(err)
				must(run(WithOwnership(ctx, owner)))
				must(owner.Release(ctx))
			}
			check := func(s *sqliteStore, want bool) {
				t.Helper()
				got, err := s.Planning(ctx, "chat")
				must(err)
				listed, err := s.List(ctx, "", 0)
				must(err)
				if got != want || len(listed) != 1 || listed[0].Planning != want {
					t.Fatalf("planning = %v, list = %+v, want %v", got, listed, want)
				}
			}

			s := open()
			write(s, "chat", func(ctx context.Context) error {
				if err := s.EnsureConversation(ctx, "chat", "/p", "m"); err != nil {
					return err
				}
				return s.Append(ctx, Turn{ConversationID: "chat", Role: "user", Content: "go"})
			})
			must(s.Close())
			db, err := sql.Open("sqlite", path)
			must(err)
			_, err = db.Exec(`ALTER TABLE conversations DROP COLUMN planning`)
			must(err)
			must(db.Close())

			s = open()
			check(s, false)
			if owned && s.SetPlanning(ctx, "chat", true) == nil {
				t.Fatal("planning saved without ownership")
			}
			check(s, false)
			write(s, "chat", func(ctx context.Context) error { return s.SetPlanning(ctx, "chat", true) })
			must(s.Close())
			s = open()
			check(s, true)

			// Planning before the first message keeps the mode but lists no empty
			// chat, and the first turn still fills in the project and model.
			write(s, "fresh", func(ctx context.Context) error {
				if err := s.SetPlanning(ctx, "fresh", true); err != nil {
					return err
				}
				check(s, true)
				return s.EnsureConversation(ctx, "fresh", "/p", "m")
			})
			info, err := s.Get(ctx, "fresh")
			must(err)
			if on, err := s.Planning(ctx, "fresh"); err != nil || !on || info.ProjectDir != "/p" || info.Model != "m" || info.TitleSource != "auto" {
				t.Fatalf("fresh chat = %+v, planning %v %v", info, on, err)
			}

			write(s, "chat", func(ctx context.Context) error { return s.SetPlanning(ctx, "chat", false) })
			must(s.Close())
			check(open(), false)
		})
	}
}
