package conversation

import (
	"context"
	"path/filepath"
	"testing"

	"cercano/source/server/internal/chatroute"
)

func TestCreateExecutionChatKeepsProjectAndModelAtomically(t *testing.T) {
	ctx := context.Background()
	opened, err := Open(filepath.Join(t.TempDir(), "c.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer opened.Close()
	s := opened.(*sqliteStore)
	if err := s.EnsureConversation(ctx, "src", "/project", "m"); err != nil {
		t.Fatal(err)
	}
	if err := s.SetChatRoute(ctx, "src", &chatroute.Route{Profile: "p", Model: "exact"}); err != nil {
		t.Fatal(err)
	}
	if _, err := s.db.Exec(`INSERT INTO projects(id,name) VALUES('named','N'); INSERT INTO project_memberships VALUES('src','named')`); err != nil {
		t.Fatal(err)
	}
	before, _ := s.ProjectRevision(ctx)
	c := ExecutionChat{ID: "new", SourceID: "src", Title: "Effort", ProjectDir: "/unused", WorkDir: "/tree", Run: AutonomyRun{State: "running", BriefJSON: "{}"}}
	if err := s.CreateExecutionChat(ctx, c); err != nil {
		t.Fatal(err)
	}
	info, err := s.Get(ctx, "new")
	if err != nil || info.ProjectDir != "/project" || info.DevWorkDir != "/tree" || info.TitleSource != "user" || info.PrecursorID != "src" {
		t.Fatalf("%+v %v", info, err)
	}
	route, err := s.ChatRoute(ctx, "new")
	if err != nil || route == nil || route.Model != "exact" {
		t.Fatalf("%+v %v", route, err)
	}
	var project string
	if err := s.db.QueryRow(`SELECT project_id FROM project_memberships WHERE conversation_id='new'`).Scan(&project); err != nil || project != "named" {
		t.Fatalf("%q %v", project, err)
	}
	if after, _ := s.ProjectRevision(ctx); after != before+1 {
		t.Fatalf("revision %d -> %d", before, after)
	}
	if run, err := s.GetActiveAutonomyRun(ctx, "new"); err != nil || run.State != "running" {
		t.Fatalf("%+v %v", run, err)
	}
	if err := s.CreateExecutionChat(ctx, c); err == nil {
		t.Fatal("duplicate accepted")
	}
	c.ID, c.SourceID = "orphan", "missing"
	if err := s.CreateExecutionChat(ctx, c); err == nil {
		t.Fatal("missing source accepted")
	}
	if _, err := s.Get(ctx, "orphan"); err == nil {
		t.Fatal("failed creation left a chat")
	}
}
