package conversation

import (
	"context"
	"path/filepath"
	"testing"
)

// Historical owned-v2 stores predate execution_plan_ownership. Owned launch
// initialization must work without creating that removed feature's table.
func TestCoexistenceV2WithoutExecutionPlanOwnership(t *testing.T) {
	for _, d := range []CoexistenceDeclaration{CurrentCoexistenceDeclaration(), DevelopmentCoexistenceDeclaration()} {
		t.Run(d.Contract, func(t *testing.T) { testV2WithoutExecutionPlanOwnership(t, d) })
	}
}

func testV2WithoutExecutionPlanOwnership(t *testing.T, d CoexistenceDeclaration) {
	ctx := context.Background()
	path := filepath.Join(t.TempDir(), "existing-v2.db")
	mustCoexist(t, prepareCoexistence(ctx, path, d))
	db, err := openCoexistenceDB(path, "rw")
	mustCoexist(t, err)
	_, err = db.Exec(`DROP TABLE IF EXISTS execution_plan_ownership`)
	mustCoexist(t, err)
	mustCoexist(t, db.Close())
	if d.SchemaVersion != 2 {
		t.Fatalf("expected historical v2 declaration: %+v", d)
	}
	mustCoexist(t, PreflightCoexistence(ctx, path, d))
	s, err := OpenCoexistence(ctx, path, d)
	mustCoexist(t, err)
	defer s.Close()
	owner, err := AcquireOwnership(ctx, s, "new-conversation", "test-host")
	mustCoexist(t, err)
	defer owner.Close()
	owned := WithOwnership(ctx, owner)
	mustCoexist(t, s.EnsureConversation(owned, "new-conversation", "/synthetic", "fixture"))
	if _, err := s.Get(ctx, "new-conversation"); err != nil {
		t.Fatalf("owned initialization did not persist: %v", err)
	}
	// Retained conversation writes must still require exact ownership.
	if err := s.EnsureConversation(ctx, "unowned-conversation", "/synthetic", "fixture"); err == nil {
		t.Fatal("unowned initialization bypassed fencing")
	}
	db, err = openCoexistenceDB(path, "ro")
	mustCoexist(t, err)
	defer db.Close()
	var count int
	mustCoexist(t, db.QueryRow(`SELECT count(*) FROM sqlite_master WHERE name='execution_plan_ownership'`).Scan(&count))
	if count != 0 {
		t.Fatal("startup created removed feature table")
	}
}
