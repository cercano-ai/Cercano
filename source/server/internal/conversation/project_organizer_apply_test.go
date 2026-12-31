package conversation

import (
	"errors"
	"testing"
)

// Store-level guard for organizer Apply: every reviewed chat must still be an
// eligible unfiled chat inside the same transaction, or nothing is written.
func TestApplyOrganizerBatchGuard(t *testing.T) {
	ctx, _, s := openProjectStore(t)
	ids := seedChats(t, ctx, s, 3)
	rev := func() int64 { r, _ := s.ProjectRevision(ctx); return r }
	req := func(action string) ProjectRequest {
		return ProjectRequest{Actor: "cercano-agent", ActionID: action, ExpectedRevision: rev()}
	}
	created, sr := s.CreateProject(ctx, req("p"), "Alpha", "")
	if sr.Err != nil {
		t.Fatal(sr.Err)
	}
	guard := OrganizerApplyGuard{ReviewID: "or_1"}
	batch := func(convs ...string) ProjectBatch {
		b := ProjectBatch{NewProjects: []NewProject{{Key: "k", Name: "New"}}}
		for _, c := range convs {
			b.Moves = append(b.Moves, ProjectMove{ConversationID: c, NewProjectKey: "k"})
		}
		return b
	}
	unchanged := func(name string, wantRev int64) {
		t.Helper()
		snap, err := s.ProjectSnapshot(ctx, "cercano-agent")
		if err != nil {
			t.Fatal(err)
		}
		if snap.Revision != wantRev || len(snap.Projects) != 1 || snap.NextUndo == nil || snap.NextUndo.ActionID != "setup" && snap.NextUndo.ActionID != "p" {
			t.Fatalf("%s wrote: %+v", name, snap)
		}
	}

	// Archived without opt-in.
	if err := s.SetConversationArchived(ctx, ids[1], true); err != nil {
		t.Fatal(err)
	}
	r0 := rev()
	if _, sr := s.ApplyOrganizerBatch(ctx, req("a1"), batch(ids[0], ids[1]), guard); !errors.Is(sr.Err, ErrOrganizerCandidateChanged) {
		t.Fatalf("archived: %v", sr.Err)
	}
	unchanged("archived", r0)
	// Filed elsewhere.
	if _, sr := s.MoveConversation(ctx, req("setup"), ids[2], created.ProjectID); sr.Err != nil {
		t.Fatal(sr.Err)
	}
	r0 = rev()
	if _, sr := s.ApplyOrganizerBatch(ctx, req("a2"), batch(ids[0], ids[2]), guard); !errors.Is(sr.Err, ErrOrganizerCandidateChanged) {
		t.Fatalf("filed: %v", sr.Err)
	}
	unchanged("filed", r0)
	// Unknown chat.
	if _, sr := s.ApplyOrganizerBatch(ctx, req("a3"), batch(ids[0], "missing"), guard); sr.Err == nil {
		t.Fatal("unknown chat accepted")
	}
	unchanged("unknown", r0)
	// Unfile-style moves are not organizer actions.
	if _, sr := s.ApplyOrganizerBatch(ctx, req("a4"), ProjectBatch{Moves: []ProjectMove{{ConversationID: ids[0]}}}, guard); !errors.Is(sr.Err, ErrProjectInvalid) {
		t.Fatalf("unfile move: %v", sr.Err)
	}

	// Archived with opt-in succeeds as one action; retry replays.
	g := OrganizerApplyGuard{ReviewID: "or_1", IncludeArchived: true}
	r1 := req("ok")
	res, sr := s.ApplyOrganizerBatch(ctx, r1, batch(ids[0], ids[1]), g)
	if sr.Err != nil {
		t.Fatal(sr.Err)
	}
	again, sr := s.ApplyOrganizerBatch(ctx, r1, batch(ids[0], ids[1]), g)
	if sr.Err != nil || !again.Replayed || again.CreatedProjects["k"] != res.CreatedProjects["k"] {
		t.Fatalf("replay=%+v err=%v", again, sr.Err)
	}
	// The same action id under another review is a different request.
	if _, sr := s.ApplyOrganizerBatch(ctx, r1, batch(ids[0], ids[1]), OrganizerApplyGuard{ReviewID: "or_2", IncludeArchived: true}); !errors.Is(sr.Err, ErrProjectActionReused) {
		t.Fatalf("cross-review reuse: %v", sr.Err)
	}

	c, err := s.OrganizerCounts(ctx)
	if err != nil {
		t.Fatal(err)
	}
	if c.Unfiled != 0 || c.ArchivedUnfiled != 0 || c.Projects != 2 {
		t.Fatalf("counts=%+v", c)
	}
}
