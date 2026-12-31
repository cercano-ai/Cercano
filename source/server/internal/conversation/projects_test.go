package conversation

import (
	"context"
	"database/sql"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"reflect"
	"runtime"
	"sort"
	"strings"
	"testing"
)

// isolateProjectHome points every user-state resolver at a temp directory so
// no developer history, configuration or account is reachable.
func isolateProjectHome(t *testing.T) {
	t.Helper()
	home := t.TempDir()
	t.Setenv("HOME", home)
	if runtime.GOOS == "windows" {
		t.Setenv("USERPROFILE", home)
	}
	t.Setenv("CERCANO_CONVERSATIONS_DB", "")
}

// dumpNonProjectTables captures every row of every pre-existing table in a
// deterministic form, so an upgrade can be proven byte-for-byte additive.
func dumpNonProjectTables(t *testing.T, db *sql.DB) map[string][]string {
	t.Helper()
	rows, err := db.Query(`SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('projects','project_memberships','project_state','project_actions') ORDER BY name`)
	if err != nil {
		t.Fatal(err)
	}
	var names []string
	for rows.Next() {
		var n string
		if err := rows.Scan(&n); err != nil {
			t.Fatal(err)
		}
		names = append(names, n)
	}
	rows.Close()
	out := map[string][]string{}
	for _, name := range names {
		r, err := db.Query(fmt.Sprintf(`SELECT * FROM "%s"`, name))
		if err != nil {
			t.Fatal(err)
		}
		cols, _ := r.Columns()
		var lines []string
		for r.Next() {
			vals := make([]any, len(cols))
			ptrs := make([]any, len(cols))
			for i := range vals {
				ptrs[i] = &vals[i]
			}
			if err := r.Scan(ptrs...); err != nil {
				t.Fatal(err)
			}
			parts := make([]string, len(cols))
			for i, v := range vals {
				if b, ok := v.([]byte); ok {
					v = string(b)
				}
				parts[i] = fmt.Sprintf("%s=%v", cols[i], v)
			}
			lines = append(lines, strings.Join(parts, "|"))
		}
		r.Close()
		sort.Strings(lines)
		out[name] = lines
	}
	return out
}

func projectCounts(t *testing.T, db *sql.DB) (projects, memberships int, revision int64) {
	t.Helper()
	if err := db.QueryRow(`SELECT (SELECT count(*) FROM projects),(SELECT count(*) FROM project_memberships),(SELECT revision FROM project_state WHERE singleton=1)`).Scan(&projects, &memberships, &revision); err != nil {
		t.Fatal(err)
	}
	return
}

func assertProjectSchema(t *testing.T, db *sql.DB) {
	t.Helper()
	type col struct {
		name, typ string
		notnull   int
		dflt      sql.NullString
		pk        int
	}
	read := func(table string) []col {
		r, err := db.Query(`PRAGMA table_info(` + table + `)`)
		if err != nil {
			t.Fatal(err)
		}
		defer r.Close()
		var cs []col
		for r.Next() {
			var cid int
			var c col
			if err := r.Scan(&cid, &c.name, &c.typ, &c.notnull, &c.dflt, &c.pk); err != nil {
				t.Fatal(err)
			}
			cs = append(cs, c)
		}
		return cs
	}
	none := sql.NullString{}
	empty := sql.NullString{String: "''", Valid: true}
	want := map[string][]col{
		"projects":            {{"id", "TEXT", 0, none, 1}, {"name", "TEXT", 1, none, 0}, {"default_dir", "TEXT", 1, empty, 0}},
		"project_memberships": {{"conversation_id", "TEXT", 0, none, 1}, {"project_id", "TEXT", 1, none, 0}},
		"project_state":       {{"singleton", "INTEGER", 0, none, 1}, {"revision", "INTEGER", 1, none, 0}},
	}
	for table, cols := range want {
		if got := read(table); !reflect.DeepEqual(got, cols) {
			t.Fatalf("%s columns = %+v, want %+v", table, got, cols)
		}
	}
	var fk struct{ table, from, to, onDelete string }
	if err := db.QueryRow(`SELECT "table","from","to",on_delete FROM pragma_foreign_key_list('project_memberships')`).Scan(&fk.table, &fk.from, &fk.to, &fk.onDelete); err != nil {
		t.Fatal(err)
	}
	if fk.table != "projects" || fk.from != "project_id" || fk.to != "id" || fk.onDelete != "CASCADE" {
		t.Fatalf("membership FK = %+v", fk)
	}
	for _, table := range []string{"projects", "project_state"} {
		var n int
		if err := db.QueryRow(`SELECT count(*) FROM pragma_foreign_key_list(?)`, table).Scan(&n); err != nil || n != 0 {
			t.Fatalf("%s must have no foreign keys: n=%d err=%v", table, n, err)
		}
	}
	var idx string
	if err := db.QueryRow(`SELECT il.name FROM pragma_index_list('project_memberships') il JOIN pragma_index_info(il.name) ii WHERE ii.name='project_id' AND il.origin='c'`).Scan(&idx); err != nil {
		t.Fatalf("project_id index missing: %v", err)
	}
	var singleton int
	var revision int64
	if err := db.QueryRow(`SELECT singleton, revision FROM project_state`).Scan(&singleton, &revision); err != nil || singleton != 1 {
		t.Fatalf("project_state singleton=%d revision=%d err=%v", singleton, revision, err)
	}
}

// TestProjectUpgradeLeavesLegacyStoreUnfiled seeds a synthetic pre-project
// store with terminal chats, shared directories, development worktrees,
// archived chats, sub-agents and a rollover, then proves the upgrade is
// additive: every prior row is identical and every chat is unfiled. Pins are
// client-local (chat-navigation.json) and are not stored here.
func TestProjectUpgradeLeavesLegacyStoreUnfiled(t *testing.T) {
	isolateProjectHome(t)
	ctx := context.Background()
	path, err := DefaultPath()
	if err != nil {
		t.Fatal(err)
	}
	seed, err := Open(path)
	if err != nil {
		t.Fatal(err)
	}
	s := seed.(*sqliteStore)
	shared, worktree := filepath.Join(t.TempDir(), "shared"), filepath.Join(t.TempDir(), "worktree")
	for i, c := range []struct{ id, dir string }{{"term-a", shared}, {"term-b", shared}, {"term-c", "/synthetic/other"}, {"term-wt", shared}, {"term-archived", shared}} {
		if err := s.EnsureConversation(ctx, c.id, c.dir, "synthetic-model"); err != nil {
			t.Fatal(err)
		}
		if err := s.Append(ctx, Turn{ConversationID: c.id, Role: "user", Content: fmt.Sprintf("synthetic %d", i)}); err != nil {
			t.Fatal(err)
		}
	}
	if err := s.SetDevWorkDir(ctx, "term-wt", worktree); err != nil {
		t.Fatal(err)
	}
	if err := s.SetConversationArchived(ctx, "term-archived", true); err != nil {
		t.Fatal(err)
	}
	if err := s.EnsureSubagentConversation(ctx, "sub-1", "term-a", shared, "synthetic-model", []string{"Read"}); err != nil {
		t.Fatal(err)
	}
	if err := s.CreateRolledOver(ctx, "term-a2", shared, "synthetic-model", "term-a", Turn{ConversationID: "term-a2", Role: "user", Content: "handoff"}); err != nil {
		t.Fatal(err)
	}
	// Reduce to the pre-project schema: an old build never created these.
	if _, err := s.db.ExecContext(ctx, `DROP TABLE project_memberships; DROP TABLE projects; DROP TABLE project_state; DROP TABLE project_actions;`); err != nil {
		t.Fatal(err)
	}
	before := dumpNonProjectTables(t, s.db)
	if len(before["conversations"]) != 7 || len(before["turns"]) < 6 {
		t.Fatalf("seed incomplete: %d conversations, %d turns", len(before["conversations"]), len(before["turns"]))
	}
	if err := seed.Close(); err != nil {
		t.Fatal(err)
	}

	for pass := 1; pass <= 2; pass++ { // upgrade, then idempotent reopen
		up, err := Open(path)
		if err != nil {
			t.Fatalf("pass %d open: %v", pass, err)
		}
		db := up.(*sqliteStore).db
		assertProjectSchema(t, db)
		if after := dumpNonProjectTables(t, db); !reflect.DeepEqual(before, after) {
			t.Fatalf("pass %d altered existing data:\nbefore=%v\nafter=%v", pass, before, after)
		}
		if p, m, rev := projectCounts(t, db); p != 0 || m != 0 || rev != 0 {
			t.Fatalf("pass %d: projects=%d memberships=%d revision=%d, want all unfiled", pass, p, m, rev)
		}
		info, err := up.Get(ctx, "term-wt")
		if err != nil || info.ProjectDir != shared || info.DevWorkDir != filepath.Clean(worktree) {
			t.Fatalf("directory fields repurposed: %+v %v", info, err)
		}
		up.Close()
	}
}

// TestProjectSchemaFreshAndReopen covers a new store and preservation of
// project rows and an advanced revision across reopen (no re-seeding).
func TestProjectSchemaFreshAndReopen(t *testing.T) {
	isolateProjectHome(t)
	ctx := context.Background()
	path := filepath.Join(t.TempDir(), "fresh.db")
	st, err := Open(path)
	if err != nil {
		t.Fatal(err)
	}
	s := st.(*sqliteStore)
	assertProjectSchema(t, s.db)
	if p, m, rev := projectCounts(t, s.db); p != 0 || m != 0 || rev != 0 {
		t.Fatalf("fresh store: %d %d %d", p, m, rev)
	}
	if err := s.EnsureConversation(ctx, "c1", "/synthetic", ""); err != nil {
		t.Fatal(err)
	}
	ch, err := s.beginProjectChange(ctx, 0, "c1")
	if err != nil {
		t.Fatal(err)
	}
	if _, err := ch.Tx().ExecContext(ctx, `INSERT INTO projects(id,name) VALUES('p1','Synthetic'); INSERT INTO projects(id,name,default_dir) VALUES('empty','Empty','/synthetic'); INSERT INTO project_memberships VALUES('c1','p1')`); err != nil {
		t.Fatal(err)
	}
	if rev, r := ch.commit(ctx); r.Err != nil || rev != 1 || r.Evidence() != OutcomeCommitted {
		t.Fatalf("commit rev=%d %+v", rev, r)
	}
	st.Close()
	again, err := Open(path)
	if err != nil {
		t.Fatal(err)
	}
	defer again.Close()
	db := again.(*sqliteStore).db
	if p, m, rev := projectCounts(t, db); p != 2 || m != 1 || rev != 1 {
		t.Fatalf("after reopen: projects=%d memberships=%d revision=%d", p, m, rev)
	}
	var dir string
	if err := db.QueryRow(`SELECT default_dir FROM projects WHERE id='p1'`).Scan(&dir); err != nil || dir != "" {
		t.Fatalf("default_dir default = %q %v", dir, err)
	}
}

// TestProjectChangeRevisionAndRollback: stale revisions write nothing, a
// rolled-back action leaves the revision unchanged, and deleting a project
// cascades to memberships only.
func TestProjectChangeRevisionAndRollback(t *testing.T) {
	isolateProjectHome(t)
	ctx := context.Background()
	st, err := Open(filepath.Join(t.TempDir(), "rev.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer st.Close()
	s := st.(*sqliteStore)
	for _, id := range []string{"c1", "c2"} {
		if err := s.EnsureConversation(ctx, id, "/synthetic", ""); err != nil {
			t.Fatal(err)
		}
	}
	if _, err := s.beginProjectChange(ctx, 5); !errors.Is(err, ErrProjectRevisionConflict) {
		t.Fatalf("stale revision: %v", err)
	}
	ch, err := s.beginProjectChange(ctx, 0)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := ch.Tx().ExecContext(ctx, `INSERT INTO projects(id,name) VALUES('gone','Rolled back')`); err != nil {
		t.Fatal(err)
	}
	if r := ch.rollback(ctx, errors.New("injected")); r.Evidence() != OutcomeRolledBack {
		t.Fatalf("rollback %+v", r)
	}
	if p, _, rev := projectCounts(t, s.db); p != 0 || rev != 0 {
		t.Fatalf("rollback leaked: projects=%d rev=%d", p, rev)
	}
	ch, err = s.beginProjectChange(ctx, 0)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := ch.Tx().ExecContext(ctx, `INSERT INTO projects(id,name) VALUES('p','P'); INSERT INTO project_memberships VALUES('c1','p'),('c2','p')`); err != nil {
		t.Fatal(err)
	}
	if _, r := ch.commit(ctx); r.Err != nil {
		t.Fatal(r.Err)
	}
	if _, err := s.db.ExecContext(ctx, `INSERT INTO project_memberships VALUES('c1','p')`); err == nil {
		t.Fatal("membership must be unique per chat")
	}
	ch, err = s.beginProjectChange(ctx, 1)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := ch.Tx().ExecContext(ctx, `DELETE FROM projects WHERE id='p'`); err != nil {
		t.Fatal(err)
	}
	if rev, r := ch.commit(ctx); r.Err != nil || rev != 2 {
		t.Fatalf("delete commit rev=%d %v", rev, r.Err)
	}
	if p, m, _ := projectCounts(t, s.db); p != 0 || m != 0 {
		t.Fatalf("cascade: projects=%d memberships=%d", p, m)
	}
	var chats int
	if err := s.db.QueryRow(`SELECT count(*) FROM conversations WHERE id IN ('c1','c2')`).Scan(&chats); err != nil || chats != 2 {
		t.Fatalf("project deletion must never delete chats: %d %v", chats, err)
	}
}

// TestProjectOwnershipFence: in a coexistence store, project rows change only
// inside a project change, and membership rows additionally require a live
// capability for each affected conversation.
func TestProjectOwnershipFence(t *testing.T) {
	isolateProjectHome(t)
	ctx, path, s := ownershipFixture(t)
	assertProjectSchema(t, s.db)
	a := take(t, ctx, s, "a", "A-instance")
	b := take(t, ctx, s, "b", "A-instance")
	mustCoexist(t, s.EnsureConversation(WithOwnership(ctx, a), "a", "/synthetic", ""))
	mustCoexist(t, s.EnsureConversation(WithOwnership(ctx, b), "b", "/synthetic", ""))

	// Raw owned writes cannot touch project state, even with a capability.
	_, err := s.execOwned(WithOwnership(ctx, a), `INSERT INTO projects(id,name) VALUES('x','x')`)
	refused(t, err)
	_, err = s.execOwned(WithOwnership(ctx, a), `UPDATE project_state SET revision=99`)
	refused(t, err)

	// A project-only action needs no conversation capability.
	ch, err := s.beginProjectChange(ctx, 0)
	mustCoexist(t, err)
	_, err = ch.Tx().ExecContext(ctx, `INSERT INTO projects(id,name) VALUES('p','P')`)
	mustCoexist(t, err)
	// ...but cannot file a chat without its capability.
	_, err = ch.Tx().ExecContext(ctx, `INSERT INTO project_memberships VALUES('a','p')`)
	refused(t, err)
	ch.rollback(ctx, err)

	// Missing member capability is refused before anything is entered.
	_, err = s.beginProjectChange(WithOwnership(ctx, a), 0, "a", "b")
	refused(t, err)

	ch, err = s.beginProjectChange(WithOwnership(ctx, a, b), 0, "a", "b")
	mustCoexist(t, err)
	_, err = ch.Tx().ExecContext(ctx, `INSERT INTO projects(id,name) VALUES('p','P'); INSERT INTO project_memberships VALUES('a','p'),('b','p')`)
	mustCoexist(t, err)
	rev, r := ch.commit(ctx)
	mustCoexist(t, r.Err)
	if rev != 1 {
		t.Fatalf("revision %d", rev)
	}

	// Deleting the project cascades into memberships, which are fenced: the
	// delete needs every affected member's capability.
	ch, err = s.beginProjectChange(WithOwnership(ctx, a), 1, "a")
	mustCoexist(t, err)
	_, err = ch.Tx().ExecContext(ctx, `DELETE FROM projects WHERE id='p'`)
	refused(t, err)
	ch.rollback(ctx, err)
	ch, err = s.beginProjectChange(WithOwnership(ctx, a, b), 1, "a", "b")
	mustCoexist(t, err)
	_, err = ch.Tx().ExecContext(ctx, `DELETE FROM projects WHERE id='p'`)
	mustCoexist(t, err)
	_, r = ch.commit(ctx)
	mustCoexist(t, r.Err)

	// The fence and data survive reopen through the coexistence opener.
	s.Close()
	re, err := OpenCoexistence(ctx, path, CurrentCoexistenceDeclaration())
	mustCoexist(t, err)
	defer re.Close()
	if p, m, rev := projectCounts(t, re.(*sqliteStore).db); p != 0 || m != 0 || rev != 2 {
		t.Fatalf("after reopen: %d %d %d", p, m, rev)
	}
	_, err = re.(*sqliteStore).beginProjectChange(ctx, 0)
	if !errors.Is(err, ErrProjectRevisionConflict) {
		t.Fatalf("stale revision after reopen: %v", err)
	}
}

// TestProjectTablesAddedToLegacyCoexistenceStore: a declared store prepared
// before project tables existed gains them on OpenCoexistence, unfiled.
func TestProjectTablesAddedToLegacyCoexistenceStore(t *testing.T) {
	isolateProjectHome(t)
	ctx := context.Background()
	path := filepath.Join(t.TempDir(), "declared.db")
	mustCoexist(t, PrepareCoexistence(ctx, path))
	raw, err := openCoexistenceDB(path, "rw")
	mustCoexist(t, err)
	_, err = raw.ExecContext(ctx, `DROP TABLE project_memberships; DROP TABLE projects; DROP TABLE project_state; DROP TABLE project_actions;`)
	mustCoexist(t, err)
	before := dumpNonProjectTables(t, raw)
	raw.Close()
	st, err := OpenCoexistence(ctx, path, CurrentCoexistenceDeclaration())
	mustCoexist(t, err)
	defer st.Close()
	db := st.(*sqliteStore).db
	assertProjectSchema(t, db)
	if after := dumpNonProjectTables(t, db); !reflect.DeepEqual(before, after) {
		t.Fatal("coexistence upgrade altered existing data")
	}
	if _, err := os.Stat(path); err != nil {
		t.Fatal(err)
	}
}
