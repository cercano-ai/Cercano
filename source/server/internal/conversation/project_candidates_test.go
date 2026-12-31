package conversation

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"strings"
	"sync/atomic"
	"testing"
)

// Organizer snapshot tests use a synthetic HOME (via openProjectStore) and a
// temp store seeded with synthetic chats only.

const (
	orgSecretTurn  = "SYNTHETIC-TRANSCRIPT-SECRET"
	orgSecretRoot  = "/Users/synthetic-person/private"
	orgSecretRecap = "SYNTHETIC-SAVED-RECAP"
)

type orgFixture struct {
	ctx      context.Context
	s        *sqliteStore
	unfiled  []string // eligible, not archived
	archived []string // unfiled and archived
	filed    []string // filed in project A
	projA    string
	projB    string // empty project
	excluded []string
}

func seedOrganizer(t *testing.T, unfiled int) *orgFixture {
	t.Helper()
	ctx, _, s := openProjectStore(t)
	f := &orgFixture{ctx: ctx, s: s}
	add := func(id, dir string) {
		t.Helper()
		if err := s.EnsureConversation(ctx, id, dir, "synthetic-model"); err != nil {
			t.Fatal(err)
		}
		if err := s.Append(ctx, Turn{ConversationID: id, Role: "user", Content: orgSecretTurn + " " + id}); err != nil {
			t.Fatal(err)
		}
		// Stored titles are permitted metadata; replace the prompt-derived
		// default so the transcript marker appears only in turns.
		if err := s.Rename(ctx, id, "Synthetic title "+strings.TrimPrefix(id, "org-")[:3]); err != nil {
			t.Fatal(err)
		}
	}
	for i := 0; i < unfiled; i++ {
		id := fmt.Sprintf("org-unfiled-%03d", i)
		add(id, fmt.Sprintf("%s/repo-%d", orgSecretRoot, i%4))
		f.unfiled = append(f.unfiled, id)
	}
	for i := 0; i < 3; i++ {
		id := fmt.Sprintf("org-archived-%d", i)
		add(id, orgSecretRoot+"/old-repo")
		if err := s.SetConversationArchived(ctx, id, true); err != nil {
			t.Fatal(err)
		}
		f.archived = append(f.archived, id)
	}
	for i := 0; i < 4; i++ {
		id := fmt.Sprintf("org-filed-%d", i)
		dir := orgSecretRoot + "/alpha"
		if i == 3 {
			dir = orgSecretRoot + "/alpha-worktree"
		}
		add(id, dir)
		f.filed = append(f.filed, id)
	}
	// Archived filed chat: counts toward associations only with archive opt-in.
	add("org-filed-archived", orgSecretRoot+"/alpha-legacy")
	if err := s.SetConversationArchived(ctx, "org-filed-archived", true); err != nil {
		t.Fatal(err)
	}
	// Ineligible: no turns, and a subagent loop.
	if err := s.EnsureConversation(ctx, "org-empty", orgSecretRoot+"/empty", "m"); err != nil {
		t.Fatal(err)
	}
	if err := s.EnsureSubagentConversation(ctx, "org-sub", f.unfiled[0], orgSecretRoot+"/sub", "m", nil); err != nil {
		t.Fatal(err)
	}
	if err := s.Append(ctx, Turn{ConversationID: "org-sub", Role: "user", Content: orgSecretTurn}); err != nil {
		t.Fatal(err)
	}
	f.excluded = []string{"org-empty", "org-sub"}

	p := &projectTester{t: t, ctx: ctx, s: s, actor: "org-test"}
	f.projA = ok(t)(s.CreateProject(ctx, p.req(), "Alpha", orgSecretRoot+"/alpha")).ProjectID
	f.projB = ok(t)(s.CreateProject(ctx, p.req(), "Beta (empty)", "")).ProjectID
	for _, id := range append(append([]string{}, f.filed...), "org-filed-archived") {
		ok(t)(s.MoveConversation(ctx, p.req(), id, f.projA))
	}
	return f
}

func candidateIDs(t *testing.T, snap OrganizerSnapshot, refs *OrganizerReferences) map[string]OrganizerCandidate {
	t.Helper()
	out := map[string]OrganizerCandidate{}
	for _, c := range snap.Candidates {
		id, found := refs.Conversation(c.Ref)
		if !found {
			t.Fatalf("candidate ref %q has no mapping", c.Ref)
		}
		if _, dup := out[id]; dup {
			t.Fatalf("duplicate candidate %q", id)
		}
		out[id] = c
	}
	if n, _ := refs.Len(); n != len(snap.Candidates) {
		t.Fatalf("refs %d != candidates %d", n, len(snap.Candidates))
	}
	return out
}

func TestOrganizerSnapshotPagesAllEligibleChats(t *testing.T) {
	f := seedOrganizer(t, 23)
	snap, refs, err := f.s.BuildOrganizerSnapshot(f.ctx, OrganizerSnapshotOptions{PageSize: 5})
	if err != nil {
		t.Fatal(err)
	}
	got := candidateIDs(t, snap, refs)
	if len(got) != len(f.unfiled) || snap.Truncated {
		t.Fatalf("got %d candidates (truncated=%v), want %d across >2 pages", len(got), snap.Truncated, len(f.unfiled))
	}
	for _, id := range f.unfiled {
		c, found := got[id]
		if !found {
			t.Fatalf("eligible chat %s missing", id)
		}
		if c.Archived || c.Recap != "" || !strings.HasPrefix(c.Folder, "repo-") || c.Title == "" {
			t.Fatalf("unexpected candidate %+v", c)
		}
	}
	for _, id := range append(append(append([]string{}, f.archived...), f.filed...), f.excluded...) {
		if _, found := got[id]; found {
			t.Fatalf("ineligible chat %s included", id)
		}
	}
	// Same result regardless of page size.
	big, _, err := f.s.BuildOrganizerSnapshot(f.ctx, OrganizerSnapshotOptions{PageSize: 1000})
	if err != nil || len(big.Candidates) != len(snap.Candidates) {
		t.Fatalf("page size changed result: %d vs %d (%v)", len(big.Candidates), len(snap.Candidates), err)
	}
}

func TestOrganizerSnapshotArchivedOptIn(t *testing.T) {
	f := seedOrganizer(t, 6)
	off, _, err := f.s.BuildOrganizerSnapshot(f.ctx, OrganizerSnapshotOptions{PageSize: 2})
	if err != nil {
		t.Fatal(err)
	}
	if len(off.Candidates) != 6 || off.IncludeArchived {
		t.Fatalf("archived off: %d candidates", len(off.Candidates))
	}
	if off.Projects[0].Members != 4 {
		t.Fatalf("archived member counted without opt-in: %+v", off.Projects[0])
	}
	on, refs, err := f.s.BuildOrganizerSnapshot(f.ctx, OrganizerSnapshotOptions{PageSize: 2, IncludeArchived: true})
	if err != nil {
		t.Fatal(err)
	}
	got := candidateIDs(t, on, refs)
	if len(got) != 9 || !on.IncludeArchived {
		t.Fatalf("archived on: %d candidates", len(got))
	}
	for _, id := range f.archived {
		if c, found := got[id]; !found || !c.Archived {
			t.Fatalf("archived chat %s missing or unmarked: %+v", id, c)
		}
	}
	for _, id := range f.filed {
		if _, found := got[id]; found {
			t.Fatalf("filed chat %s included", id)
		}
	}
	if on.Projects[0].Members != 5 {
		t.Fatalf("archived member not counted with opt-in: %+v", on.Projects[0])
	}
	// Archiving after a snapshot removes the chat from the next default one.
	if err := f.s.SetConversationArchived(f.ctx, f.unfiled[0], true); err != nil {
		t.Fatal(err)
	}
	again, refs2, err := f.s.BuildOrganizerSnapshot(f.ctx, OrganizerSnapshotOptions{})
	if err != nil {
		t.Fatal(err)
	}
	if _, found := candidateIDs(t, again, refs2)[f.unfiled[0]]; found || len(again.Candidates) != 5 {
		t.Fatalf("newly archived chat still eligible")
	}
}

func TestOrganizerSnapshotRecapsOnlyWhenRequestedAndNeverGenerated(t *testing.T) {
	f := seedOrganizer(t, 4)
	if err := f.s.UpdateRecap(f.ctx, f.unfiled[1], orgSecretRecap+" about the alpha work"); err != nil {
		t.Fatal(err)
	}
	if err := f.s.UpdateRecap(f.ctx, f.filed[0], "FILED-RECAP-MUST-NOT-APPEAR"); err != nil {
		t.Fatal(err)
	}
	before := dumpNonProjectTables(t, f.s.db)
	rev, _ := f.s.ProjectRevision(f.ctx)
	history := historyLen(t, f.s.db)

	off, _, err := f.s.BuildOrganizerSnapshot(f.ctx, OrganizerSnapshotOptions{})
	if err != nil {
		t.Fatal(err)
	}
	raw, _ := json.Marshal(off)
	if strings.Contains(string(raw), orgSecretRecap) || strings.Contains(string(raw), "Recap\"") {
		t.Fatalf("recap present without opt-in: %s", raw)
	}

	on, refs, err := f.s.BuildOrganizerSnapshot(f.ctx, OrganizerSnapshotOptions{IncludeRecaps: true})
	if err != nil {
		t.Fatal(err)
	}
	got := candidateIDs(t, on, refs)
	if !strings.HasPrefix(got[f.unfiled[1]].Recap, orgSecretRecap) {
		t.Fatalf("saved recap missing with opt-in: %+v", got[f.unfiled[1]])
	}
	for _, id := range []string{f.unfiled[0], f.unfiled[2], f.unfiled[3]} {
		if got[id].Recap != "" {
			t.Fatalf("recap invented for %s: %q", id, got[id].Recap)
		}
	}
	raw, _ = json.Marshal(on)
	if strings.Contains(string(raw), "FILED-RECAP") {
		t.Fatalf("filed chat recap leaked into associations: %s", raw)
	}
	// Read-only: no table or revision changed, no recap generated.
	if after := dumpNonProjectTables(t, f.s.db); fmt.Sprint(after) != fmt.Sprint(before) {
		t.Fatal("snapshot modified conversation data")
	}
	if rev2, _ := f.s.ProjectRevision(f.ctx); rev2 != rev {
		t.Fatalf("snapshot advanced project revision %d -> %d", rev, rev2)
	}
	if n := historyLen(t, f.s.db); n != history {
		t.Fatalf("snapshot added project history: %d", n)
	}
}

func TestOrganizerSnapshotExcludesTranscriptPathsAndRealIDs(t *testing.T) {
	f := seedOrganizer(t, 5)
	if err := f.s.Rename(f.ctx, f.unfiled[2], "Fix\x00 build\nin "+orgSecretRoot+"/repo-2/src\u202e now"); err != nil {
		t.Fatal(err)
	}
	if err := f.s.UpdateRecap(f.ctx, f.unfiled[3], "Touched "+orgSecretRoot+"/repo-3/main.go today"); err != nil {
		t.Fatal(err)
	}
	snap, refs, err := f.s.BuildOrganizerSnapshot(f.ctx, OrganizerSnapshotOptions{IncludeArchived: true, IncludeRecaps: true, PageSize: 2})
	if err != nil {
		t.Fatal(err)
	}
	raw, err := json.Marshal(snap)
	if err != nil {
		t.Fatal(err)
	}
	text := string(raw)
	forbidden := []string{orgSecretTurn, orgSecretRoot, "/Users", "synthetic-person", f.projA, f.projB, `"Revision"`}
	forbidden = append(forbidden, f.unfiled...)
	forbidden = append(forbidden, f.archived...)
	forbidden = append(forbidden, f.filed...)
	for _, s := range forbidden {
		if strings.Contains(text, s) {
			t.Fatalf("snapshot leaks %q: %s", s, text)
		}
	}
	got := candidateIDs(t, snap, refs)
	if title := got[f.unfiled[2]].Title; title != "Fix build in src now" {
		t.Fatalf("title not sanitized: %q", title)
	}
	if recap := got[f.unfiled[3]].Recap; recap != "Touched main.go today" {
		t.Fatalf("recap path not reduced: %q", recap)
	}
	// The real-ID mapping cannot be serialized or printed.
	if _, err := json.Marshal(refs); err == nil {
		t.Fatal("references serialized")
	}
	if _, err := json.Marshal(struct{ R *OrganizerReferences }{refs}); err == nil {
		t.Fatal("embedded references serialized")
	}
	for _, s := range []string{fmt.Sprint(refs), fmt.Sprintf("%+v", refs), fmt.Sprintf("%#v", refs)} {
		if strings.Contains(s, "org-") || strings.Contains(s, f.projA) {
			t.Fatalf("references printed IDs: %s", s)
		}
	}
	if _, found := refs.Conversation("p1"); found {
		t.Fatal("project ref resolved as conversation")
	}
	if id, found := refs.Project("p1"); !found || id != f.projA {
		t.Fatalf("project ref p1 = %q", id)
	}
}

func TestOrganizerSnapshotProjectsAndAggregateAssociations(t *testing.T) {
	f := seedOrganizer(t, 3)
	snap, _, err := f.s.BuildOrganizerSnapshot(f.ctx, OrganizerSnapshotOptions{})
	if err != nil {
		t.Fatal(err)
	}
	if len(snap.Projects) != 2 {
		t.Fatalf("want 2 projects incl. empty, got %+v", snap.Projects)
	}
	a, b := snap.Projects[0], snap.Projects[1]
	if a.Name != "Alpha" || a.DefaultFolder != "alpha" || a.Members != 4 {
		t.Fatalf("alpha: %+v", a)
	}
	want := []OrganizerFolderCount{{"alpha", 3}, {"alpha-worktree", 1}}
	if fmt.Sprint(a.Folders) != fmt.Sprint(want) {
		t.Fatalf("alpha folders %+v want %+v", a.Folders, want)
	}
	if b.Name != "Beta (empty)" || b.Members != 0 || len(b.Folders) != 0 || b.DefaultFolder != "" {
		t.Fatalf("empty project: %+v", b)
	}
	raw, _ := json.Marshal(snap)
	if strings.Contains(string(raw), "Title\":\"") && strings.Contains(string(raw), "org-filed") {
		t.Fatalf("member chat details leaked: %s", raw)
	}
}

func TestOrganizerSnapshotBoundsCandidates(t *testing.T) {
	f := seedOrganizer(t, 12)
	snap, refs, err := f.s.BuildOrganizerSnapshot(f.ctx, OrganizerSnapshotOptions{PageSize: 3, MaxCandidates: 7})
	if err != nil {
		t.Fatal(err)
	}
	if len(snap.Candidates) != 7 || !snap.Truncated || len(candidateIDs(t, snap, refs)) != 7 {
		t.Fatalf("bound not applied: %d truncated=%v", len(snap.Candidates), snap.Truncated)
	}
	long := strings.Repeat("é", organizerMaxTitleRunes+50)
	if got := boundLabel(long, organizerMaxTitleRunes); len([]rune(got)) != organizerMaxTitleRunes {
		t.Fatalf("title not bounded: %d", len([]rune(got)))
	}
	if got := boundLabel("bad\xffutf8", 40); got != "bad utf8" {
		t.Fatalf("invalid utf8: %q", got)
	}
	for in, want := range map[string]string{
		`C:\work\repo`: "repo", "/": "", "": "", "~": "", "/a/b/": "b", `\\server\share\x`: "x", "plain": "plain",
	} {
		if got := folderBase(in); got != want {
			t.Fatalf("folderBase(%q)=%q want %q", in, got, want)
		}
	}
}

// cancelAfter reports cancellation once Err has been consulted n times, so a
// snapshot is interrupted between bounded page reads.
type cancelAfter struct {
	context.Context
	n     int32
	calls atomic.Int32
}

func (c *cancelAfter) Err() error {
	if c.calls.Add(1) > c.n {
		return context.Canceled
	}
	return nil
}

func TestOrganizerSnapshotCancellation(t *testing.T) {
	f := seedOrganizer(t, 20)
	before := dumpNonProjectTables(t, f.s.db)

	ctx, cancel := context.WithCancel(f.ctx)
	cancel()
	snap, refs, err := f.s.BuildOrganizerSnapshot(ctx, OrganizerSnapshotOptions{PageSize: 3})
	if !errors.Is(err, context.Canceled) || refs != nil || len(snap.Candidates) != 0 {
		t.Fatalf("pre-cancelled: err=%v refs=%v n=%d", err, refs, len(snap.Candidates))
	}

	// Cancel after the revision, projects and first two pages.
	mid := &cancelAfter{Context: f.ctx, n: 4}
	snap, refs, err = f.s.BuildOrganizerSnapshot(mid, OrganizerSnapshotOptions{PageSize: 3})
	if !errors.Is(err, context.Canceled) || refs != nil || len(snap.Candidates) != 0 {
		t.Fatalf("mid-paging: err=%v refs=%v n=%d", err, refs, len(snap.Candidates))
	}
	if mid.calls.Load() < 5 {
		t.Fatalf("cancellation not reached mid-paging: %d checks", mid.calls.Load())
	}
	if after := dumpNonProjectTables(t, f.s.db); fmt.Sprint(after) != fmt.Sprint(before) {
		t.Fatal("cancelled snapshot modified data")
	}
	// The store remains usable afterwards.
	if _, _, err := f.s.BuildOrganizerSnapshot(f.ctx, OrganizerSnapshotOptions{}); err != nil {
		t.Fatal(err)
	}
}

func TestOrganizerSnapshotUsesIsolatedHome(t *testing.T) {
	f := seedOrganizer(t, 1)
	_ = f
	home, _ := os.UserHomeDir()
	if !strings.Contains(home, os.TempDir()) && !strings.Contains(home, "Test") {
		t.Fatalf("HOME not isolated: %s", home)
	}
}
