package conversation

import (
	"context"
	"database/sql"
	"errors"
	"fmt"
	"path/filepath"
	"reflect"
	"strings"
	"sync"
	"testing"
)

// All tests use a synthetic HOME (isolateProjectHome) and temp stores only.

func openProjectStore(t *testing.T) (context.Context, string, *sqliteStore) {
	t.Helper()
	isolateProjectHome(t)
	path := filepath.Join(t.TempDir(), "projects.db")
	st, err := Open(path)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { st.Close() })
	return context.Background(), path, st.(*sqliteStore)
}

func seedChats(t *testing.T, ctx context.Context, s *sqliteStore, n int) []string {
	t.Helper()
	var ids []string
	for i := 0; i < n; i++ {
		id := fmt.Sprintf("chat-%02d", i)
		dir := fmt.Sprintf("/synthetic/dir-%d", i%3)
		if err := s.EnsureConversation(ctx, id, dir, "synthetic-model"); err != nil {
			t.Fatal(err)
		}
		if err := s.Append(ctx, Turn{ConversationID: id, Role: "user", Content: "synthetic prompt " + id}); err != nil {
			t.Fatal(err)
		}
		ids = append(ids, id)
	}
	return ids
}

type projectTester struct {
	t     *testing.T
	ctx   context.Context
	s     *sqliteStore
	actor string
	n     int
}

func (p *projectTester) req() ProjectRequest {
	p.t.Helper()
	rev, err := p.s.ProjectRevision(p.ctx)
	if err != nil {
		p.t.Fatal(err)
	}
	p.n++
	return ProjectRequest{Actor: p.actor, ActionID: fmt.Sprintf("%s-%d", p.actor, p.n), ExpectedRevision: rev}
}

func ok(t *testing.T) func(ProjectActionResult, StorageResult) ProjectActionResult {
	return func(res ProjectActionResult, r StorageResult) ProjectActionResult {
		t.Helper()
		if r.Err != nil || (r.Evidence() != OutcomeCommitted && r.Evidence() != OutcomeNoOp) {
			t.Fatalf("action failed: %+v %v", r, r.Err)
		}
		return res
	}
}

func historyLen(t *testing.T, db *sql.DB) int {
	t.Helper()
	var n int
	if err := db.QueryRow(`SELECT count(*) FROM project_actions`).Scan(&n); err != nil {
		t.Fatal(err)
	}
	return n
}

func memberships(t *testing.T, ctx context.Context, s *sqliteStore) map[string]string {
	t.Helper()
	snap, err := s.ProjectSnapshot(ctx, "")
	if err != nil {
		t.Fatal(err)
	}
	return snap.Memberships
}

func dirs(t *testing.T, db *sql.DB) string {
	t.Helper()
	rows, err := db.Query(`SELECT id, project_dir, dev_work_dir FROM conversations ORDER BY id`)
	if err != nil {
		t.Fatal(err)
	}
	defer rows.Close()
	var b strings.Builder
	for rows.Next() {
		var id, pd, dd string
		if err := rows.Scan(&id, &pd, &dd); err != nil {
			t.Fatal(err)
		}
		fmt.Fprintf(&b, "%s=%s|%s;", id, pd, dd)
	}
	return b.String()
}

// Task 3: validated create, rename, default directory, delete, move, unfile
// and batch; deletion unfiles only; directories never change.
func TestProjectActionsValidatedChanges(t *testing.T) {
	ctx, _, s := openProjectStore(t)
	chats := seedChats(t, ctx, s, 4)
	if err := s.EnsureSubagentConversation(ctx, "sub", chats[0], "/synthetic", "m", nil); err != nil {
		t.Fatal(err)
	}
	dirsBefore := dirs(t, s.db)
	p := &projectTester{t: t, ctx: ctx, s: s, actor: "client-a"}

	for _, bad := range []struct{ name, dir string }{{"", ""}, {"   ", ""}, {"ok", "relative/dir"}, {"bad\x00name", ""}, {strings.Repeat("x", 121), ""}} {
		if _, r := s.CreateProject(ctx, p.req(), bad.name, bad.dir); !errors.Is(r.Err, ErrProjectInvalid) || r.Evidence() != OutcomeNotEntered {
			t.Fatalf("invalid create %q accepted: %+v", bad.name, r)
		}
	}
	if _, r := s.CreateProject(ctx, ProjectRequest{Actor: "", ActionID: "x"}, "P", ""); !errors.Is(r.Err, ErrProjectInvalid) {
		t.Fatalf("empty actor accepted: %v", r.Err)
	}
	empty := ok(t)(s.CreateProject(ctx, p.req(), "  Empty  ", "")).ProjectID
	alpha := ok(t)(s.CreateProject(ctx, p.req(), "Alpha", "/synthetic/alpha/../alpha")).ProjectID
	snap, _ := s.ProjectSnapshot(ctx, "client-a")
	if len(snap.Projects) != 2 || snap.Projects[0].Name != "Alpha" || snap.Projects[0].DefaultDir != "/synthetic/alpha" || snap.Projects[1].Name != "Empty" || snap.Projects[1].Members != 0 {
		t.Fatalf("snapshot %+v", snap.Projects)
	}
	if snap.Revision != 2 || snap.NextUndo == nil || snap.NextUndo.Label != "Undo Create project \u201cAlpha\u201d" {
		t.Fatalf("revision/label %+v %+v", snap.Revision, snap.NextUndo)
	}
	// Stale revision writes nothing.
	if _, r := s.RenameProject(ctx, ProjectRequest{Actor: "client-a", ActionID: "stale", ExpectedRevision: 0}, alpha, "Beta"); !errors.Is(r.Err, ErrProjectRevisionConflict) || r.Evidence() != OutcomeNotEntered {
		t.Fatalf("stale rename: %+v", r)
	}
	ok(t)(s.RenameProject(ctx, p.req(), alpha, "Beta"))
	ok(t)(s.SetProjectDefaultDir(ctx, p.req(), alpha, ""))
	if _, r := s.RenameProject(ctx, p.req(), "missing", "X"); !errors.Is(r.Err, ErrProjectNotFound) || r.Evidence() != OutcomeRolledBack {
		t.Fatalf("missing project: %+v", r)
	}
	ok(t)(s.MoveConversation(ctx, p.req(), chats[0], alpha))
	if _, r := s.MoveConversation(ctx, p.req(), "sub", alpha); !errors.Is(r.Err, ErrProjectConversationNotFound) {
		t.Fatalf("sub-agent filed: %v", r.Err)
	}
	if _, r := s.MoveConversation(ctx, p.req(), "nope", alpha); !errors.Is(r.Err, ErrProjectConversationNotFound) {
		t.Fatalf("missing chat filed: %v", r.Err)
	}
	if _, r := s.MoveConversation(ctx, p.req(), chats[1], "nope"); !errors.Is(r.Err, ErrProjectNotFound) {
		t.Fatalf("missing destination: %v", r.Err)
	}
	ok(t)(s.MoveConversation(ctx, p.req(), chats[0], "")) // unfile
	steps, rev := historyLen(t, s.db), snap.Revision
	rev, _ = s.ProjectRevision(ctx)

	// No-op requests add no step and keep the revision.
	res := ok(t)(s.MoveConversation(ctx, p.req(), chats[0], ""))
	res2 := ok(t)(s.RenameProject(ctx, p.req(), alpha, "Beta"))
	if !res.NoOp || !res2.NoOp || historyLen(t, s.db) != steps {
		t.Fatalf("no-op recorded: %+v %+v", res, res2)
	}
	if r2, _ := s.ProjectRevision(ctx); r2 != rev {
		t.Fatalf("no-op advanced revision %d -> %d", rev, r2)
	}

	// A batch is all-or-nothing: one invalid move rejects every entry.
	bad := ProjectBatch{NewProjects: []NewProject{{Key: "n", Name: "New"}}, Moves: []ProjectMove{{ConversationID: chats[1], NewProjectKey: "n"}, {ConversationID: "nope", ProjectID: alpha}}}
	if _, r := s.ApplyProjectBatch(ctx, p.req(), bad); !errors.Is(r.Err, ErrProjectConversationNotFound) || r.Evidence() != OutcomeRolledBack {
		t.Fatalf("partial batch: %+v", r)
	}
	for _, b := range []ProjectBatch{
		{Moves: []ProjectMove{{ConversationID: chats[1]}, {ConversationID: chats[1]}}},
		{Moves: []ProjectMove{{ConversationID: chats[1], NewProjectKey: "missing"}}},
		{Moves: []ProjectMove{{ConversationID: chats[1], ProjectID: alpha, NewProjectKey: "n"}}, NewProjects: []NewProject{{Key: "n", Name: "N"}}},
		{NewProjects: []NewProject{{Key: "n", Name: "N"}, {Key: "n", Name: "M"}}},
	} {
		if _, r := s.ApplyProjectBatch(ctx, p.req(), b); !errors.Is(r.Err, ErrProjectInvalid) {
			t.Fatalf("invalid batch accepted: %+v", r)
		}
	}
	if historyLen(t, s.db) != steps {
		t.Fatal("failed requests added history steps")
	}
	if snap, _ := s.ProjectSnapshot(ctx, ""); len(snap.Projects) != 2 || len(snap.Memberships) != 0 {
		t.Fatalf("failed batch leaked: %+v", snap)
	}
	b := ok(t)(s.ApplyProjectBatch(ctx, p.req(), ProjectBatch{
		NewProjects: []NewProject{{Key: "n", Name: "New", DefaultDir: "/synthetic/new"}},
		Moves:       []ProjectMove{{ConversationID: chats[1], NewProjectKey: "n"}, {ConversationID: chats[2], ProjectID: alpha}, {ConversationID: chats[3], ProjectID: alpha}},
	}))
	if b.Label != "Organize 3 chats (1 new project)" || historyLen(t, s.db) != steps+1 {
		t.Fatalf("batch label %q", b.Label)
	}
	newID := b.CreatedProjects["n"]
	if m := memberships(t, ctx, s); !reflect.DeepEqual(m, map[string]string{chats[1]: newID, chats[2]: alpha, chats[3]: alpha}) {
		t.Fatalf("memberships %v", m)
	}
	// Delete removes only the project and its memberships.
	ok(t)(s.DeleteProject(ctx, p.req(), alpha))
	if m := memberships(t, ctx, s); !reflect.DeepEqual(m, map[string]string{chats[1]: newID}) {
		t.Fatalf("after delete %v", m)
	}
	var n int
	s.db.QueryRow(`SELECT count(*) FROM conversations`).Scan(&n)
	if n != 5 || dirs(t, s.db) != dirsBefore {
		t.Fatalf("chats or directories changed: n=%d", n)
	}
	_ = empty
}

// Task 4: atomic identity, actor scope, images, retry results; no prompts or
// recaps in history; injected failures and lost acknowledgements.
func TestProjectActionIdentityAndRetry(t *testing.T) {
	ctx, path, s := openProjectStore(t)
	chats := seedChats(t, ctx, s, 2)
	if err := s.UpdateRecap(ctx, chats[0], "SECRET-RECAP"); err != nil {
		t.Fatal(err)
	}
	req := ProjectRequest{Actor: "client-a", ActionID: "create-1", ExpectedRevision: 0}
	first := ok(t)(s.CreateProject(ctx, req, "Alpha", ""))
	again, r := s.CreateProject(ctx, req, "Alpha", "")
	if r.Err != nil || r.Evidence() != OutcomeNoOp || !again.Replayed || again.ProjectID != first.ProjectID || again.Seq != first.Seq {
		t.Fatalf("replay %+v %+v", again, r)
	}
	if _, r := s.CreateProject(ctx, req, "Other", ""); !errors.Is(r.Err, ErrProjectActionReused) {
		t.Fatalf("reuse: %v", r.Err)
	}
	// The same action ID under another actor is a separate action.
	other := ok(t)(s.CreateProject(ctx, ProjectRequest{Actor: "client-b", ActionID: "create-1", ExpectedRevision: 1}, "Beta", ""))
	if other.ProjectID == first.ProjectID || other.Revision != 2 {
		t.Fatalf("actor scope %+v", other)
	}

	// Injected commit failure: nothing durable, no step; retry applies once.
	failCtx := context.WithValue(ctx, mutationTxHooksKey{}, mutationTxHooks{commit: func(tx *sql.Tx) error {
		tx.Rollback()
		return errors.New("injected commit failure")
	}})
	mv := ProjectRequest{Actor: "client-a", ActionID: "move-1", ExpectedRevision: 2}
	if _, r := s.MoveConversation(failCtx, mv, chats[0], first.ProjectID); r.Err == nil || r.Evidence() != OutcomeUnknown {
		t.Fatalf("injected failure: %+v", r)
	}
	if historyLen(t, s.db) != 2 || len(memberships(t, ctx, s)) != 0 {
		t.Fatal("failed commit left state")
	}
	// Lost acknowledgement after a real commit: retry replays, no duplicate.
	lostCtx := context.WithValue(ctx, mutationTxHooksKey{}, mutationTxHooks{commit: func(tx *sql.Tx) error {
		if err := tx.Commit(); err != nil {
			return err
		}
		return errors.New("ack lost")
	}})
	if _, r := s.MoveConversation(lostCtx, mv, chats[0], first.ProjectID); r.Evidence() != OutcomeUnknown {
		t.Fatalf("lost ack: %+v", r)
	}
	retry, r := s.MoveConversation(ctx, mv, chats[0], first.ProjectID)
	if r.Err != nil || !retry.Replayed || retry.Revision != 3 || historyLen(t, s.db) != 3 {
		t.Fatalf("retry after lost ack %+v %v", retry, r.Err)
	}
	// History never contains prompts, titles or recaps.
	var blob string
	s.db.QueryRow(`SELECT group_concat(label||images_json||result_json, '') FROM project_actions`).Scan(&blob)
	for _, secret := range []string{"SECRET-RECAP", "synthetic prompt"} {
		if strings.Contains(blob, secret) {
			t.Fatalf("history stores %q", secret)
		}
	}
	// Reopen: retry still replays with the stored result.
	s.Close()
	st, err := Open(path)
	if err != nil {
		t.Fatal(err)
	}
	defer st.Close()
	re := st.(*sqliteStore)
	again, r = re.MoveConversation(ctx, mv, chats[0], first.ProjectID)
	if r.Err != nil || !again.Replayed || again.Seq != retry.Seq {
		t.Fatalf("replay after reopen %+v %v", again, r.Err)
	}
}

// Task 6 acceptance: 30 filed chats + 1 move + 1 move, then Undo B, Undo A,
// Undo all 30 removing only safe batch-created projects; plus rename,
// deletion, external members, repeated Undo requests and reopen.
func TestProjectUndo30Plus1Plus1(t *testing.T) {
	ctx, path, s := openProjectStore(t)
	chats := seedChats(t, ctx, s, 33)
	p := &projectTester{t: t, ctx: ctx, s: s, actor: "client-a"}
	ext := &projectTester{t: t, ctx: ctx, s: s, actor: "client-b"}
	existing := ok(t)(s.CreateProject(ctx, ext.req(), "Existing", "")).ProjectID
	ok(t)(s.MoveConversation(ctx, ext.req(), chats[0], existing)) // pre-filed
	dirsBefore := dirs(t, s.db)
	original := memberships(t, ctx, s)

	batch := ProjectBatch{NewProjects: []NewProject{{Key: "red", Name: "Red"}, {Key: "green", Name: "Green"}, {Key: "blue", Name: "Blue"}}}
	keys := []string{"red", "green", "blue"}
	for i := 0; i < 30; i++ {
		m := ProjectMove{ConversationID: chats[i], NewProjectKey: keys[i%3]}
		if i == 29 {
			m = ProjectMove{ConversationID: chats[i], ProjectID: existing}
		}
		batch.Moves = append(batch.Moves, m)
	}
	B := ok(t)(s.ApplyProjectBatch(ctx, p.req(), batch))
	red, green, blue := B.CreatedProjects["red"], B.CreatedProjects["green"], B.CreatedProjects["blue"]
	proposed := memberships(t, ctx, s)
	if len(proposed) != 30 || B.Label != "Organize 30 chats (3 new projects)" {
		t.Fatalf("batch %d %q", len(proposed), B.Label)
	}
	moveA := ok(t)(s.MoveConversation(ctx, p.req(), chats[1], red))  // A
	moveB := ok(t)(s.MoveConversation(ctx, p.req(), chats[1], blue)) // B: same chat again
	_ = ok(t)(s.MoveConversation(ctx, ext.req(), chats[31], green))  // external member of Green
	ok(t)(s.RenameProject(ctx, ext.req(), blue, "Blue (renamed)"))   // external rename of Blue
	scratch := ok(t)(s.CreateProject(ctx, ext.req(), "Scratch", "")).ProjectID
	ok(t)(s.MoveConversation(ctx, ext.req(), chats[32], scratch))
	ok(t)(s.DeleteProject(ctx, ext.req(), scratch)) // unrelated deletion

	snap, _ := s.ProjectSnapshot(ctx, "client-a")
	if snap.NextUndo.ActionID != moveB.ActionID || snap.NextUndo.Label != "Undo Move chat to \u201cBlue\u201d" {
		t.Fatalf("label %+v", snap.NextUndo)
	}
	// A stale label is refused without consuming anything.
	if _, r := s.UndoProjectAction(ctx, "client-a", "u0", moveA.ActionID); !errors.Is(r.Err, ErrProjectUndoStale) {
		t.Fatalf("stale label: %v", r.Err)
	}
	steps := historyLen(t, s.db)
	// Undo B (despite external revisions since).
	u1 := ok(t)(s.UndoProjectAction(ctx, "client-a", "u1", moveB.ActionID))
	if m := memberships(t, ctx, s); m[chats[1]] != red || u1.UndoneActionID != moveB.ActionID {
		t.Fatalf("undo B: %v", m[chats[1]])
	}
	// Repeated Undo request replays instead of undoing A.
	if rep, r := s.UndoProjectAction(ctx, "client-a", "u1", moveB.ActionID); r.Err != nil || !rep.Replayed || historyLen(t, s.db) != steps+1 {
		t.Fatalf("repeat undo %+v %v", rep, r.Err)
	}
	// Reopen between Undo steps.
	s.Close()
	st, err := Open(path)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { st.Close() })
	s = st.(*sqliteStore)
	snap, _ = s.ProjectSnapshot(ctx, "client-a")
	if snap.NextUndo.ActionID != moveA.ActionID {
		t.Fatalf("after reopen next undo %+v", snap.NextUndo)
	}
	ok(t)(s.UndoProjectAction(ctx, "client-a", "u2", moveA.ActionID))
	now := memberships(t, ctx, s)
	for _, c := range chats[:30] {
		if now[c] != proposed[c] {
			t.Fatalf("after undo A %s=%s want %s", c, now[c], proposed[c])
		}
	}
	u3 := ok(t)(s.UndoProjectAction(ctx, "client-a", "u3", B.ActionID))
	now = memberships(t, ctx, s)
	for _, c := range chats[:30] {
		if now[c] != original[c] {
			t.Fatalf("after undo batch %s=%q want %q", c, now[c], original[c])
		}
	}
	if now[chats[31]] != green {
		t.Fatal("external member was unfiled")
	}
	if !reflect.DeepEqual(u3.RetainedProjects, sortedIDs(green, blue)) {
		t.Fatalf("retained %v", u3.RetainedProjects)
	}
	snap, _ = s.ProjectSnapshot(ctx, "client-a")
	names := map[string]string{}
	for _, pr := range snap.Projects {
		names[pr.ID] = pr.Name
	}
	if _, ok := names[red]; ok || names[green] != "Green" || names[blue] != "Blue (renamed)" || names[existing] != "Existing" {
		t.Fatalf("projects after undo %v", names)
	}
	if snap.NextUndo != nil {
		t.Fatalf("client-a still has undo %+v", snap.NextUndo)
	}
	if _, r := s.UndoProjectAction(ctx, "client-a", "u4", B.ActionID); !errors.Is(r.Err, ErrProjectNothingToUndo) {
		t.Fatalf("nothing to undo: %v", r.Err)
	}
	if dirs(t, s.db) != dirsBefore {
		t.Fatal("undo changed directories")
	}
}

func sortedIDs(ids ...string) []string {
	out := append([]string(nil), ids...)
	for i := range out {
		for j := i + 1; j < len(out); j++ {
			if out[j] < out[i] {
				out[i], out[j] = out[j], out[i]
			}
		}
	}
	return out
}

// Task 5: unsafe reversals are rejected without consuming the action or
// changing data; delete and rename undo restore exact state.
func TestProjectUndoConflictsAndRestores(t *testing.T) {
	ctx, _, s := openProjectStore(t)
	chats := seedChats(t, ctx, s, 3)
	p := &projectTester{t: t, ctx: ctx, s: s, actor: "client-a"}
	ext := &projectTester{t: t, ctx: ctx, s: s, actor: "client-b"}
	alpha := ok(t)(s.CreateProject(ctx, p.req(), "Alpha", "/synthetic/a")).ProjectID
	ok(t)(s.MoveConversation(ctx, p.req(), chats[0], alpha))
	ok(t)(s.MoveConversation(ctx, p.req(), chats[1], alpha))
	ren := ok(t)(s.RenameProject(ctx, p.req(), alpha, "Alpha 2"))
	// External rename makes the rename Undo unsafe.
	ok(t)(s.RenameProject(ctx, ext.req(), alpha, "Theirs"))
	steps := historyLen(t, s.db)
	_, r := s.UndoProjectAction(ctx, "client-a", "u-ren", ren.ActionID)
	var conflict *ProjectUndoConflict
	if !errors.As(r.Err, &conflict) || r.Evidence() != OutcomeRolledBack || historyLen(t, s.db) != steps {
		t.Fatalf("conflict: %+v", r)
	}
	if snap, _ := s.ProjectSnapshot(ctx, "client-a"); snap.NextUndo.ActionID != ren.ActionID || snap.Projects[0].Name != "Theirs" {
		t.Fatalf("conflict consumed action or changed data: %+v", snap)
	}
	// Restoring the expected state makes it safe again.
	ok(t)(s.RenameProject(ctx, ext.req(), alpha, "Alpha 2"))
	ok(t)(s.UndoProjectAction(ctx, "client-a", "u-ren", ren.ActionID))
	if snap, _ := s.ProjectSnapshot(ctx, ""); snap.Projects[0].Name != "Alpha" {
		t.Fatalf("rename undo: %+v", snap.Projects)
	}
	// Delete + Undo restores the project, its ID, directory and members.
	del := ok(t)(s.DeleteProject(ctx, p.req(), alpha))
	// An external filing of a former member blocks the Undo.
	beta := ok(t)(s.CreateProject(ctx, ext.req(), "Beta", "")).ProjectID
	ok(t)(s.MoveConversation(ctx, ext.req(), chats[0], beta))
	if _, r := s.UndoProjectAction(ctx, "client-a", "u-del", del.ActionID); !errors.As(r.Err, &conflict) {
		t.Fatalf("delete undo over external move: %v", r.Err)
	}
	ok(t)(s.MoveConversation(ctx, ext.req(), chats[0], ""))
	ok(t)(s.UndoProjectAction(ctx, "client-a", "u-del", del.ActionID))
	snap, _ := s.ProjectSnapshot(ctx, "")
	if !reflect.DeepEqual(snap.Memberships, map[string]string{chats[0]: alpha, chats[1]: alpha}) {
		t.Fatalf("delete undo memberships %v", snap.Memberships)
	}
	for _, pr := range snap.Projects {
		if pr.ID == alpha && (pr.Name != "Alpha" || pr.DefaultDir != "/synthetic/a" || pr.Members != 2) {
			t.Fatalf("restored %+v", pr)
		}
	}
	// Moving back into a project another client deleted is unsafe.
	mv := ok(t)(s.MoveConversation(ctx, p.req(), chats[2], alpha))
	ok(t)(s.MoveConversation(ctx, p.req(), chats[2], beta))
	ok(t)(s.DeleteProject(ctx, ext.req(), alpha))
	next, _ := s.ProjectSnapshot(ctx, "client-a")
	if _, r := s.UndoProjectAction(ctx, "client-a", "u-x", next.NextUndo.ActionID); !errors.As(r.Err, &conflict) || !strings.Contains(conflict.Error(), "no longer exists") {
		t.Fatalf("dependent membership: %v", r.Err)
	}
	_ = mv
	// Undoing a create whose project gained external members is refused.
	q := &projectTester{t: t, ctx: ctx, s: s, actor: "client-c"}
	gamma := ok(t)(s.CreateProject(ctx, q.req(), "Gamma", ""))
	ok(t)(s.MoveConversation(ctx, ext.req(), chats[1], gamma.ProjectID))
	if _, r := s.UndoProjectAction(ctx, "client-c", "u-g", gamma.ActionID); !errors.As(r.Err, &conflict) {
		t.Fatalf("create undo with members: %v", r.Err)
	}
}

// Competing writers: two handles on one file with the same expected revision;
// exactly one wins, the other gets a revision conflict and writes nothing.
// Concurrent identical retries of one action apply once.
func TestProjectCompetingWriters(t *testing.T) {
	ctx, path, s := openProjectStore(t)
	chats := seedChats(t, ctx, s, 1)
	other, err := Open(path)
	if err != nil {
		t.Fatal(err)
	}
	defer other.Close()
	o := other.(*sqliteStore)
	stores := []*sqliteStore{s, o}
	var wg sync.WaitGroup
	results := make([]StorageResult, 8)
	for i := range results {
		wg.Add(1)
		go func(i int) {
			defer wg.Done()
			_, results[i] = stores[i%2].CreateProject(ctx, ProjectRequest{Actor: fmt.Sprintf("w%d", i), ActionID: "c", ExpectedRevision: 0}, fmt.Sprintf("P%d", i), "")
		}(i)
	}
	wg.Wait()
	won := 0
	for _, r := range results {
		switch {
		case r.Err == nil:
			won++
		case !errors.Is(r.Err, ErrProjectRevisionConflict):
			t.Fatalf("unexpected: %v", r.Err)
		}
	}
	if won != 1 || historyLen(t, s.db) != 1 {
		t.Fatalf("winners=%d steps=%d", won, historyLen(t, s.db))
	}
	snap, _ := s.ProjectSnapshot(ctx, "")
	same := make([]ProjectActionResult, 6)
	for i := range same {
		wg.Add(1)
		go func(i int) {
			defer wg.Done()
			same[i], results[i] = stores[i%2].MoveConversation(ctx, ProjectRequest{Actor: "a", ActionID: "m", ExpectedRevision: 1}, chats[0], snap.Projects[0].ID)
		}(i)
	}
	wg.Wait()
	for i := range same {
		if results[i].Err != nil || same[i].Seq != same[0].Seq {
			t.Fatalf("identical retry %d: %+v %v", i, same[i], results[i].Err)
		}
	}
	if historyLen(t, s.db) != 2 {
		t.Fatal("retry duplicated")
	}
}

// Coexistence: project actions and Undo require each moved chat's capability.
func TestProjectActionsOwnershipFence(t *testing.T) {
	isolateProjectHome(t)
	ctx, _, s := ownershipFixture(t)
	a := take(t, ctx, s, "a", "A-instance")
	b := take(t, ctx, s, "b", "A-instance")
	mustCoexist(t, s.EnsureConversation(WithOwnership(ctx, a), "a", "/synthetic", ""))
	mustCoexist(t, s.EnsureConversation(WithOwnership(ctx, b), "b", "/synthetic", ""))
	pr := ok(t)(s.CreateProject(ctx, ProjectRequest{Actor: "x", ActionID: "1"}, "P", ""))
	if _, r := s.MoveConversation(WithOwnership(ctx, a), ProjectRequest{Actor: "x", ActionID: "2", ExpectedRevision: 1}, "b", pr.ProjectID); r.Err == nil {
		t.Fatal("moved chat without capability")
	}
	batch := ProjectBatch{Moves: []ProjectMove{{ConversationID: "a", ProjectID: pr.ProjectID}, {ConversationID: "b", ProjectID: pr.ProjectID}}}
	if _, r := s.ApplyProjectBatch(WithOwnership(ctx, a), ProjectRequest{Actor: "x", ActionID: "3", ExpectedRevision: 1}, batch); r.Err == nil {
		t.Fatal("batch without every capability")
	}
	bt := ok(t)(s.ApplyProjectBatch(WithOwnership(ctx, a, b), ProjectRequest{Actor: "x", ActionID: "3", ExpectedRevision: 1}, batch))
	if _, r := s.UndoProjectAction(WithOwnership(ctx, a), "x", "u", bt.ActionID); r.Err == nil {
		t.Fatal("undo without every capability")
	}
	ok(t)(s.UndoProjectAction(WithOwnership(ctx, a, b), "x", "u", bt.ActionID))
	if snap, _ := s.ProjectSnapshot(ctx, "x"); len(snap.Memberships) != 0 || snap.NextUndo.ActionID != "1" {
		t.Fatalf("after undo %+v", snap)
	}
}
