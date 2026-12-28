package conversation

import (
	"context"
	"database/sql"
	"errors"
	"os"
	"path/filepath"
	"reflect"
	"testing"
	"time"
)

func TestConversationArchiveMigrationAndReopen(t *testing.T) {
	for _, mode := range []string{"fresh", "legacy", "legacy-fixture", "legacy-development"} {
		t.Run(mode, func(t *testing.T) {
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
			path := filepath.Join(dir, "archive.db")
			project := filepath.Join(dir, "project")
			declared := mode == "legacy-fixture" || mode == "legacy-development"
			declaration := CurrentCoexistenceDeclaration()
			switch mode {
			case "legacy-fixture":
				must(PrepareCoexistence(ctx, path))
			case "legacy-development":
				must(PrepareDevelopmentStore(ctx, path))
				declaration = DevelopmentCoexistenceDeclaration()
			}
			open := func() Store {
				t.Helper()
				var s Store
				var err error
				if declared {
					s, err = OpenCoexistence(ctx, path, declaration)
				} else {
					s, err = Open(path)
				}
				must(err)
				t.Cleanup(func() { _ = s.Close() })
				return s
			}

			s := open()
			withOwners := func(write func(context.Context), ids ...string) {
				t.Helper()
				if !declared {
					write(ctx)
					return
				}
				var owners []*Ownership
				for _, id := range ids {
					owner, err := AcquireOwnership(ctx, s, id, "archive-test")
					must(err)
					defer func() { must(owner.Release(ctx)) }()
					owners = append(owners, owner)
				}
				write(WithOwnership(ctx, owners...))
			}
			for i, id := range []string{"older", "newer"} {
				withOwners(func(writeCtx context.Context) {
					must(s.EnsureConversation(writeCtx, id, project, "model"))
					must(s.Append(writeCtx, Turn{ID: id + "-turn", ConversationID: id, Role: "user", Content: id, CreatedAt: time.Unix(int64(10+i), 0)}))
				}, id)
			}
			withOwners(func(writeCtx context.Context) {
				must(s.EnsureSubagentConversation(writeCtx, "child", "older", project, "model", nil))
				must(s.Append(writeCtx, Turn{ID: "child-turn", ConversationID: "child", Role: "assistant", Content: "child", CreatedAt: time.Unix(12, 0)}))
			}, "older", "child")

			before, err := s.Get(ctx, "older")
			must(err)
			beforeList, err := s.List(ctx, project, 0)
			must(err)
			if len(beforeList) != 2 || beforeList[0].ID != "newer" || beforeList[1].ID != "older" || before.Archived || beforeList[0].Archived || beforeList[1].Archived {
				t.Fatalf("unexpected initial summaries: %+v, %+v", before, beforeList)
			}
			turnsBefore, err := s.GetTurns(ctx, "older")
			must(err)
			query := HistoryQuery{Query: "older", Limit: 1}
			historyBefore, err := s.ReadHistory(ctx, "older", query)
			must(err)
			if len(turnsBefore) != 1 || len(historyBefore) != 1 {
				t.Fatalf("invalid history fixture: %+v, %+v", turnsBefore, historyBefore)
			}
			if mode != "fresh" {
				// Simulate the preceding schema offline: the live connection's
				// temporary ownership triggers reference the archive column.
				must(s.Close())
				uri, err := coexistenceURI(path, "rw")
				must(err)
				db, err := sql.Open("sqlite", uri)
				must(err)
				_, err = db.ExecContext(ctx, `ALTER TABLE conversations DROP COLUMN archived`)
				closeErr := db.Close()
				must(err)
				must(closeErr)
				s = open()
			}

			check := func(s Store, archived bool) {
				t.Helper()
				want := before
				want.Archived = archived
				got, err := s.Get(ctx, "older")
				must(err)
				if !reflect.DeepEqual(got, want) {
					t.Fatalf("Get: got %+v, want %+v", got, want)
				}
				list, err := s.List(ctx, project, 2)
				must(err)
				wantList := append([]Info(nil), beforeList...)
				wantList[1].Archived = archived
				if !reflect.DeepEqual(list, wantList) {
					t.Fatalf("List: got %+v, want %+v", list, wantList)
				}
				turns, err := s.GetTurns(ctx, "older")
				must(err)
				history, err := s.ReadHistory(ctx, "older", query)
				must(err)
				if !reflect.DeepEqual(turns, turnsBefore) || !reflect.DeepEqual(history, historyBefore) {
					t.Fatalf("history changed: %+v, %+v", turns, history)
				}
			}
			check(s, false)
			for _, id := range []string{"missing", "child"} {
				withOwners(func(writeCtx context.Context) {
					if err := s.SetConversationArchived(writeCtx, id, true); !errors.Is(err, sql.ErrNoRows) {
						t.Fatalf("SetConversationArchived(%q): got %v, want sql.ErrNoRows", id, err)
					}
				}, id)
			}
			child, err := s.Get(ctx, "child")
			must(err)
			if child.Archived {
				t.Fatal("subagent was archived")
			}
			set := func(archived bool) {
				t.Helper()
				withOwners(func(writeCtx context.Context) {
					must(s.SetConversationArchived(writeCtx, "older", archived))
					must(s.SetConversationArchived(writeCtx, "older", archived)) // Same value is accepted.
				}, "older")
			}
			if declared {
				if err := s.SetConversationArchived(ctx, "older", true); err == nil {
					t.Fatal("archive write succeeded without ownership")
				}
				withOwners(func(writeCtx context.Context) {
					if err := s.SetConversationArchived(writeCtx, "older", true); err == nil {
						t.Fatal("archive write succeeded with ownership of a different conversation")
					}
				}, "newer")
				check(s, false)
			}
			set(true)
			check(s, true)
			must(s.Close())
			s = open()
			check(s, true)
			set(false)
			must(s.Close())
			check(open(), false)
		})
	}
}
