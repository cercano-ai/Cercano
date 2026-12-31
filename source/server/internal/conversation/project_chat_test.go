package conversation

import (
	"database/sql"
	"errors"
	"fmt"
	"sync"
	"testing"
)

func acceptDir(dir string) func(string) (string, error) {
	return func(def string) (string, error) {
		if dir != "" {
			return dir, nil
		}
		if def == "" {
			return "", invalid("no directory")
		}
		return def, nil
	}
}

func projectChatSetup(t *testing.T) (*projectTester, string) {
	t.Helper()
	ctx, _, s := openProjectStore(t)
	p := &projectTester{t: t, ctx: ctx, s: s, actor: "synthetic-actor"}
	res, r := s.CreateProject(ctx, p.req(), "Work", "/synthetic/default")
	if r.Err != nil {
		t.Fatal(r.Err)
	}
	return p, res.ProjectID
}

func chatExists(t *testing.T, p *projectTester, id string) bool {
	t.Helper()
	_, err := p.s.Get(p.ctx, id)
	if err != nil && !errors.Is(err, sql.ErrNoRows) {
		t.Fatal(err)
	}
	return err == nil
}

// Every failure rolls back the row, filing, revision and history together.
func TestCreateProjectConversationRollsBackAtomically(t *testing.T) {
	p, pid := projectChatSetup(t)
	rev, _ := p.s.ProjectRevision(p.ctx)
	fail := func(name string, r StorageResult) {
		t.Helper()
		if r.Err == nil {
			t.Fatalf("%s succeeded", name)
		}
		if after, _ := p.s.ProjectRevision(p.ctx); after != rev || chatExists(t, p, "c1") {
			t.Fatalf("%s left state: rev %d->%d", name, rev, after)
		}
	}
	_, r := p.s.CreateProjectConversation(p.ctx, ProjectRequest{p.actor, "bad-dir", rev}, "c1", pid, "", func(string) (string, error) { return "", errors.New("synthetic directory refused") })
	fail("directory refusal", r)
	_, r = p.s.CreateProjectConversation(p.ctx, ProjectRequest{p.actor, "no-project", rev}, "c1", "missing", "", acceptDir(""))
	fail("unknown project", r)
	if !errors.Is(r.Err, ErrProjectNotFound) {
		t.Fatalf("unknown project: %v", r.Err)
	}
	// A failure after the chat row is inserted (history write) also rolls back.
	if _, err := p.s.db.Exec(`CREATE TRIGGER reject_chat_action BEFORE INSERT ON project_actions WHEN NEW.action_id='late' BEGIN SELECT RAISE(ABORT,'synthetic late failure'); END`); err != nil {
		t.Fatal(err)
	}
	_, r = p.s.CreateProjectConversation(p.ctx, ProjectRequest{p.actor, "late", rev}, "c1", pid, "", acceptDir(""))
	fail("late failure", r)
	if r.Evidence() != OutcomeRolledBack {
		t.Fatalf("late failure evidence = %v", r.Evidence())
	}
	if _, err := p.s.db.Exec(`DROP TRIGGER reject_chat_action`); err != nil {
		t.Fatal(err)
	}
	// Stale revision: nothing written.
	_, r = p.s.CreateProjectConversation(p.ctx, ProjectRequest{p.actor, "stale", rev - 1}, "c1", pid, "", acceptDir(""))
	fail("stale", r)
	if !errors.Is(r.Err, ErrProjectRevisionConflict) {
		t.Fatalf("stale: %v", r.Err)
	}
}

// Retries replay; reusing the identity for a different folder, target or chat
// is refused; existing chats are never attached.
func TestCreateProjectConversationIdempotency(t *testing.T) {
	p, pid := projectChatSetup(t)
	rev, _ := p.s.ProjectRevision(p.ctx)
	req := ProjectRequest{p.actor, "chat-1", rev}
	first, r := p.s.CreateProjectConversation(p.ctx, req, "c1", pid, "", acceptDir(""))
	if r.Err != nil || first.WorkDir != "/synthetic/default" || first.ConversationID != "c1" || first.Kind != "move" {
		t.Fatalf("create = %+v %v", first, r.Err)
	}
	// Default directory changes; the lost-response retry still replays.
	if _, r := p.s.SetProjectDefaultDir(p.ctx, p.req(), pid, "/synthetic/other"); r.Err != nil {
		t.Fatal(r.Err)
	}
	again, r := p.s.CreateProjectConversation(p.ctx, req, "c1", pid, "", acceptDir(""))
	if r.Err != nil || !again.Replayed || again.Seq != first.Seq || again.WorkDir != first.WorkDir {
		t.Fatalf("replay = %+v %v", again, r.Err)
	}
	for name, args := range map[string][3]string{
		"different folder": {"c1", pid, "/synthetic/override"},
		"different chat":   {"c2", pid, ""},
		"different target": {"c1", "other-project", ""},
	} {
		_, r := p.s.CreateProjectConversation(p.ctx, req, args[0], args[1], args[2], acceptDir(args[2]))
		if !errors.Is(r.Err, ErrProjectActionReused) {
			t.Fatalf("%s: %v", name, r.Err)
		}
	}
	if chatExists(t, p, "c2") {
		t.Fatal("reused identity created a chat")
	}
	// A new action for an existing chat (same directory) is refused.
	if err := p.s.EnsureConversation(p.ctx, "old", "/synthetic/default", "m"); err != nil {
		t.Fatal(err)
	}
	cur, _ := p.s.ProjectRevision(p.ctx)
	for _, id := range []string{"old", "c1"} {
		_, r := p.s.CreateProjectConversation(p.ctx, ProjectRequest{p.actor, "attach-" + id, cur}, id, pid, "", acceptDir(""))
		if !errors.Is(r.Err, ErrProjectConversationExists) {
			t.Fatalf("attach %s: %v", id, r.Err)
		}
	}
	snap, _ := p.s.ProjectSnapshot(p.ctx, p.actor)
	if _, filed := snap.Memberships["old"]; filed || snap.Revision != cur {
		t.Fatalf("existing chat attached: %+v", snap)
	}
}

// Concurrent same-identity retries apply once; concurrent different actions
// for one chat ID create it at most once and never delete it.
func TestCreateProjectConversationConcurrent(t *testing.T) {
	p, pid := projectChatSetup(t)
	rev, _ := p.s.ProjectRevision(p.ctx)
	const n = 8
	run := func(action func(i int) string, conv string) ([]ProjectActionResult, []error) {
		res, errs := make([]ProjectActionResult, n), make([]error, n)
		var wg sync.WaitGroup
		for i := 0; i < n; i++ {
			wg.Add(1)
			go func(i int) {
				defer wg.Done()
				var r StorageResult
				res[i], r = p.s.CreateProjectConversation(p.ctx, ProjectRequest{p.actor, action(i), rev}, conv, pid, "", acceptDir(""))
				errs[i] = r.Err
			}(i)
		}
		wg.Wait()
		return res, errs
	}
	res, errs := run(func(int) string { return "same" }, "dup")
	for i := range res {
		if errs[i] != nil || res[i].Seq != res[0].Seq {
			t.Fatalf("same-identity %d: %+v %v", i, res[i], errs[i])
		}
	}
	rev, _ = p.s.ProjectRevision(p.ctx)
	_, errs = run(func(i int) string { return fmt.Sprintf("race-%d", i) }, "raced")
	ok := 0
	for _, err := range errs {
		if err == nil {
			ok++
		} else if !errors.Is(err, ErrProjectRevisionConflict) {
			t.Fatalf("race: %v", err)
		}
	}
	snap, _ := p.s.ProjectSnapshot(p.ctx, p.actor)
	if ok != 1 || !chatExists(t, p, "raced") || snap.Memberships["raced"] != pid || snap.Memberships["dup"] != pid {
		t.Fatalf("race winners %d, snapshot %+v", ok, snap)
	}
}

// Undo unfiles the new chat and never deletes it.
func TestCreateProjectConversationUndoKeepsChat(t *testing.T) {
	p, pid := projectChatSetup(t)
	res, r := p.s.CreateProjectConversation(p.ctx, p.req(), "c1", pid, "", acceptDir(""))
	if r.Err != nil {
		t.Fatal(r.Err)
	}
	if _, r := p.s.UndoProjectAction(p.ctx, p.actor, "undo-1", res.ActionID); r.Err != nil {
		t.Fatal(r.Err)
	}
	snap, _ := p.s.ProjectSnapshot(p.ctx, p.actor)
	if _, filed := snap.Memberships["c1"]; filed || !chatExists(t, p, "c1") {
		t.Fatalf("undo: %+v", snap)
	}
}
