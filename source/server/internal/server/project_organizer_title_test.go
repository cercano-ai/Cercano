package server

import (
	"fmt"
	"testing"

	"cercano/source/server/internal/conversation"
	"cercano/source/server/pkg/proto"
)

// A skipped or explicitly uncertain chat whose title names one project is
// suggested for it, respects the chosen suggestion kinds, and is filed only
// by Apply.
func TestOrganizerTitleMatchSuggestsWithoutWriting(t *testing.T) {
	replies := map[string]func(ref string) string{
		"omitted": func(string) string { return "" },
		"review":  func(ref string) string { return fmt.Sprintf(`{"chat":%q,"review":true}`, ref) },
	}
	for name, reply := range replies {
		t.Run(name, func(t *testing.T) {
			r := newOrgRPCRig(t)
			r.model.reply = func(_ []string, ref, _ string) string { return reply(ref) }
			snap, err := r.ps.ProjectSnapshot(r.ctx, projectActor)
			if err != nil {
				t.Fatal(err)
			}
			made, sr := r.ps.CreateProject(r.ctx, conversation.ProjectRequest{Actor: projectActor, ActionID: "seed-zephyrix", ExpectedRevision: snap.Revision}, "Zephyrix", "")
			if sr.Err != nil {
				t.Fatal(sr.Err)
			}
			r.chat(t, "z1", "Zephyrix login bug", false)
			rev0, _ := r.ps.ProjectRevision(r.ctx)

			newOnly := r.analyze(t, &proto.AnalyzeProjectOrganizationRequest{SuggestNewProjects: true})
			if len(newOnly.ExistingGroups) != 0 || len(newOnly.NeedsReview) != 1 {
				t.Fatalf("new-only existing=%+v review=%v", newOnly.ExistingGroups, newOnly.NeedsReview)
			}
			rv := r.analyze(t, both())
			if len(rv.ExistingGroups) != 1 || len(rv.NewGroups) != 0 || len(rv.NeedsReview) != 0 {
				t.Fatalf("existing=%+v new=%+v review=%v", rv.ExistingGroups, rv.NewGroups, rv.NeedsReview)
			}
			if rev, _ := r.ps.ProjectRevision(r.ctx); rev != rev0 || r.memberships(t)["z1"] != "" {
				t.Fatal("analysis wrote")
			}
			g := rv.ExistingGroups[0]
			if _, err := r.s.ApplyOrganizerReview(r.ctx, &proto.ApplyOrganizerReviewRequest{ReviewId: rv.ReviewId, ActionId: "apply-title",
				Assignments: []*proto.OrganizerAssignment{{ChatRef: g.ChatRefs[0], ProjectRef: g.ProjectRef}}}); err != nil {
				t.Fatal(err)
			}
			if got := r.memberships(t)["z1"]; got != made.ProjectID {
				t.Fatalf("filed in %q, want %q", got, made.ProjectID)
			}
		})
	}
}
