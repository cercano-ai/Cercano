package builtins

import (
	"context"
	"database/sql"
	"encoding/json"
	"errors"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"

	"cercano/source/server/internal/capabilities"
	"cercano/source/server/internal/conversation"
)

// A parent can remain in the approval checkout after choosing an execution
// workspace. Status updates must not resolve against that parent's cwd.
func TestPlanOwnershipWrongCheckoutRegression(t *testing.T) {
	main, rel := writePlanSetStatusSample(t)
	workspace, _ := writePlanSetStatusSample(t)
	args, _ := json.Marshal(map[string]any{"plan_path": rel, "execution_workspace": workspace, "task_title": "First task", "status": "in_progress"})
	_, err := PlanSetStatus().Execute(context.Background(), &capabilities.Call{WorkDir: main, Args: args})
	if err != nil {
		t.Fatal(err)
	}
	if got := readPlanSetStatusFile(t, main, rel); got != planSetStatusSample {
		t.Fatalf("approval checkout was mutated instead of execution workspace:\n%s", got)
	}
	if got := readPlanSetStatusFile(t, workspace, rel); !strings.Contains(got, "[~] First task") {
		t.Fatalf("execution plan not updated: %s", got)
	}
}

func ownershipCall(t *testing.T, root, id string, svc capabilities.Services, args map[string]any) *capabilities.Call {
	t.Helper()
	raw, err := json.Marshal(args)
	if err != nil {
		t.Fatal(err)
	}
	return &capabilities.Call{WorkDir: root, ConversationID: id, Svc: svc, Args: raw}
}

func approveOwnership(t *testing.T, root, id string, svc capabilities.Services) {
	t.Helper()
	if err := os.WriteFile(filepath.Join(root, "efforts/demo/spec.md"), []byte("# Approved spec\n"), 0600); err != nil {
		t.Fatal(err)
	}
	_, err := RequestPlanApproval().Execute(context.Background(), ownershipCall(t, root, id, svc, map[string]any{"effort": "demo"}))
	if err != nil {
		t.Fatal(err)
	}
}

func TestPlanOwnershipGitHandoffPersistenceAndDelegation(t *testing.T) {
	ctx := context.Background()
	root := tempGitRepo(t)
	rel := "efforts/demo/plan.md"
	if err := os.MkdirAll(filepath.Dir(filepath.Join(root, rel)), 0755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(root, rel), []byte(planSetStatusSample), 0600); err != nil {
		t.Fatal(err)
	}
	db := filepath.Join(t.TempDir(), "conversation.db")
	store, err := conversation.Open(db)
	if err != nil {
		t.Fatal(err)
	}
	defer func() { _ = store.Close() }()
	if err := store.EnsureConversation(ctx, "parent", root, "model"); err != nil {
		t.Fatal(err)
	}
	svc := capabilities.Services{Autonomy: store, EnterProfile: func(string, string) error { return nil }}
	approveOwnership(t, root, "parent", svc)
	p, err := store.(conversation.PlanOwnershipStore).GetPlanOwnership(ctx, "parent", rel)
	if err != nil || p.PlanHash == "" || p.SpecHash == "" || p.SourceRoot != root || p.ExecutionPlan != "" {
		t.Fatalf("approval record: %+v %v", p, err)
	}
	// No implicit workspace selection, even though the approval checkout exists.
	args := map[string]any{"plan_path": rel, "task_title": "First task", "status": "in_progress"}
	if _, err := PlanSetStatus().Execute(ctx, ownershipCall(t, root, "parent", svc, args)); err == nil || !strings.Contains(err.Error(), "not bound") {
		t.Fatalf("unbound: %v", err)
	}
	workspace := filepath.Join(t.TempDir(), "execution")
	if _, err := GitWorktree().Execute(ctx, ownershipCall(t, root, "parent", svc, map[string]any{"path": workspace, "branch": "execute-demo", "trunk": "main"})); err != nil {
		t.Fatal(err)
	}
	args["execution_workspace"] = workspace
	if _, err := PlanSetStatus().Execute(ctx, ownershipCall(t, root, "parent", svc, args)); err != nil {
		t.Fatal(err)
	}
	delete(args, "execution_workspace")
	if err := store.EnsureSubagentConversation(ctx, "child", "parent", workspace, "model", nil); err != nil {
		t.Fatal(err)
	}
	if err := store.EnsureConversation(ctx, "unrelated", root, "model"); err != nil {
		t.Fatal(err)
	}
	// A genuinely reopened SQLite connection proves resume uses durable ownership.
	if err := store.Close(); err != nil {
		t.Fatal(err)
	}
	store, err = conversation.Open(db)
	if err != nil {
		t.Fatal(err)
	}
	svc.Autonomy = store
	args["status"] = "done"
	if _, err := PlanSetStatus().Execute(ctx, ownershipCall(t, root, "child", svc, args)); err != nil {
		t.Fatal(err)
	}
	// Delegates may explicitly reassert the inherited workspace, not rebind it.
	args["execution_workspace"] = workspace
	if _, err := PlanSetStatus().Execute(ctx, ownershipCall(t, root, "child", svc, args)); err != nil {
		t.Fatal(err)
	}
	delete(args, "execution_workspace")
	if got := readPlanSetStatusFile(t, root, rel); got != planSetStatusSample {
		t.Fatalf("approval checkout changed: %s", got)
	}
	if got := readPlanSetStatusFile(t, workspace, rel); !strings.Contains(got, "[x] First task") {
		t.Fatalf("execution plan not done: %s", got)
	}
	out, err := exec.Command("git", "-C", root, "status", "--porcelain").CombinedOutput()
	if err != nil || len(out) != 0 {
		t.Fatalf("parent dirty: %s %v", out, err)
	}
	args["plan_path"] = filepath.Join(root, rel)
	if _, err := PlanSetStatus().Execute(ctx, ownershipCall(t, root, "parent", svc, args)); err == nil || !strings.Contains(err.Error(), filepath.Join(workspace, rel)) {
		t.Fatalf("wrong absolute path: %v", err)
	}
	args["plan_path"] = rel
	if _, err := PlanSetStatus().Execute(ctx, ownershipCall(t, root, "unrelated", svc, args)); err == nil || !strings.Contains(err.Error(), "no execution ownership") {
		t.Fatalf("unrelated conversation leaked: %v", err)
	}
	args["execution_workspace"] = root
	if _, err := PlanSetStatus().Execute(ctx, ownershipCall(t, root, "child", svc, args)); err == nil || !strings.Contains(err.Error(), "parent conversation") {
		t.Fatalf("child rebound parent: %v", err)
	}
	if _, err := store.(conversation.PlanOwnershipStore).GetPlanOwnership(ctx, "unrelated", rel); !errors.Is(err, sql.ErrNoRows) {
		t.Fatalf("unrelated lookup: %v", err)
	}
}

func TestPlanOwnershipDivergenceRequiresExplicitReconciliation(t *testing.T) {
	ctx := context.Background()
	root, rel := writePlanSetStatusSample(t)
	workspace, _ := writePlanSetStatusSample(t)
	store, err := conversation.Open(":memory:")
	if err != nil {
		t.Fatal(err)
	}
	defer store.Close()
	if err := store.EnsureConversation(ctx, "parent", root, "model"); err != nil {
		t.Fatal(err)
	}
	svc := capabilities.Services{Autonomy: store, EnterProfile: func(string, string) error { return nil }}
	approveOwnership(t, root, "parent", svc)
	spec := filepath.Join(workspace, "efforts/demo/spec.md")
	if err := os.WriteFile(spec, []byte("# Wrong spec\n"), 0600); err != nil {
		t.Fatal(err)
	}
	args := map[string]any{"plan_path": rel, "execution_workspace": workspace, "task_title": "First task", "status": "in_progress"}
	if _, err := PlanSetStatus().Execute(ctx, ownershipCall(t, root, "parent", svc, args)); err == nil || !strings.Contains(err.Error(), "spec diverges") {
		t.Fatalf("spec divergence: %v", err)
	}
	if err := os.WriteFile(spec, []byte("# Approved spec\n"), 0600); err != nil {
		t.Fatal(err)
	}
	divergent := planSetStatusSample + "\nReconciled workspace-specific implementation notes.\n"
	if err := os.WriteFile(filepath.Join(workspace, rel), []byte(divergent), 0600); err != nil {
		t.Fatal(err)
	}
	if _, err := PlanSetStatus().Execute(ctx, ownershipCall(t, root, "parent", svc, args)); err == nil || !strings.Contains(err.Error(), "reconciled_plan_hash") {
		t.Fatalf("plan divergence: %v", err)
	}
	if got := readPlanSetStatusFile(t, workspace, rel); got != divergent {
		t.Fatal("divergent plan overwritten")
	}
	args["reconciled_plan_hash"] = "stale"
	args["reconciliation_note"] = "Read both copies and preserved workspace notes."
	if _, err := PlanSetStatus().Execute(ctx, ownershipCall(t, root, "parent", svc, args)); err == nil {
		t.Fatal("stale digest accepted")
	}
	hash, err := planDigest(filepath.Join(workspace, rel))
	if err != nil {
		t.Fatal(err)
	}
	args["reconciled_plan_hash"] = hash
	if _, err := PlanSetStatus().Execute(ctx, ownershipCall(t, root, "parent", svc, args)); err != nil {
		t.Fatal(err)
	}
	if got := readPlanSetStatusFile(t, workspace, rel); !strings.Contains(got, "workspace-specific") {
		t.Fatal("reconciled notes lost")
	}
	p, err := store.(conversation.PlanOwnershipStore).GetPlanOwnership(ctx, "parent", rel)
	if err != nil || p.ReconciledPlanHash != hash || p.ReconciliationNote != args["reconciliation_note"] {
		t.Fatalf("reconciliation evidence not persisted: %+v %v", p, err)
	}
	// Reasserting this binding permits normal progress, not another reconciliation.
	delete(args, "reconciled_plan_hash")
	delete(args, "reconciliation_note")
	args["status"] = "done"
	if _, err := PlanSetStatus().Execute(ctx, ownershipCall(t, root, "parent", svc, args)); err != nil {
		t.Fatal(err)
	}
}

func TestPlanOwnershipExplicitCurrentWorkspace(t *testing.T) {
	for _, git := range []bool{false, true} {
		t.Run(map[bool]string{false: "non-git", true: "current-branch"}[git], func(t *testing.T) {
			root, rel := writePlanSetStatusSample(t)
			if git {
				root = tempGitRepo(t)
				if err := os.MkdirAll(filepath.Dir(filepath.Join(root, rel)), 0755); err != nil {
					t.Fatal(err)
				}
				if err := os.WriteFile(filepath.Join(root, rel), []byte(planSetStatusSample), 0600); err != nil {
					t.Fatal(err)
				}
			}
			store, err := conversation.Open(":memory:")
			if err != nil {
				t.Fatal(err)
			}
			defer store.Close()
			ctx := context.Background()
			if err := store.EnsureConversation(ctx, "current", root, "model"); err != nil {
				t.Fatal(err)
			}
			svc := capabilities.Services{Autonomy: store, EnterProfile: func(string, string) error { return nil }}
			approveOwnership(t, root, "current", svc)
			args := map[string]any{"plan_path": rel, "execution_workspace": root, "task_title": "First task", "status": "done"}
			if _, err := PlanSetStatus().Execute(ctx, ownershipCall(t, root, "current", svc, args)); err != nil {
				t.Fatal(err)
			}
			delete(args, "execution_workspace")
			args["task_title"] = "Other task"
			if _, err := PlanSetStatus().Execute(ctx, ownershipCall(t, root, "current", svc, args)); err != nil {
				t.Fatal(err)
			}
			if got := readPlanSetStatusFile(t, root, rel); !strings.Contains(got, "[x] Other task") {
				t.Fatal(got)
			}
		})
	}
}

// Absolute paths in a new workspace must still identify the already approved
// relative effort, including inherited ownership and its approval metadata.
func TestPlanOwnershipThirdWorkspaceAbsolutePath(t *testing.T) {
	for _, scenario := range []string{"child-rebind", "parent-spec-divergence", "parent-plan-divergence", "parent-metadata"} {
		t.Run(scenario, func(t *testing.T) {
			ctx := context.Background()
			root, rel := writePlanSetStatusSample(t)
			execution, _ := writePlanSetStatusSample(t)
			third, _ := writePlanSetStatusSample(t)
			store, err := conversation.Open(":memory:")
			if err != nil {
				t.Fatal(err)
			}
			defer store.Close()
			if err := store.EnsureConversation(ctx, "parent", root, "model"); err != nil {
				t.Fatal(err)
			}
			svc := capabilities.Services{Autonomy: store, EnterProfile: func(string, string) error { return nil }}
			approveOwnership(t, root, "parent", svc)
			for _, workspace := range []string{execution, third} {
				if err := os.WriteFile(filepath.Join(workspace, "efforts/demo/spec.md"), []byte("# Approved spec\n"), 0600); err != nil {
					t.Fatal(err)
				}
			}
			args := map[string]any{"plan_path": rel, "execution_workspace": execution, "task_title": "First task", "status": "in_progress"}
			if _, err := PlanSetStatus().Execute(ctx, ownershipCall(t, root, "parent", svc, args)); err != nil {
				t.Fatal(err)
			}
			ownership := store.(conversation.PlanOwnershipStore)
			before, err := ownership.GetPlanOwnership(ctx, "parent", rel)
			if err != nil {
				t.Fatal(err)
			}
			id, wantErr := "parent", ""
			switch scenario {
			case "child-rebind":
				id, wantErr = "child", "parent conversation"
				if err := store.EnsureSubagentConversation(ctx, id, "parent", execution, "model", nil); err != nil {
					t.Fatal(err)
				}
			case "parent-spec-divergence":
				wantErr = "spec diverges"
				if err := os.WriteFile(filepath.Join(third, "efforts/demo/spec.md"), []byte("# Changed spec\n"), 0600); err != nil {
					t.Fatal(err)
				}
			case "parent-plan-divergence":
				wantErr = "reconciled_plan_hash"
				if err := os.WriteFile(filepath.Join(third, rel), []byte(planSetStatusSample+"\nDifferent implementation.\n"), 0600); err != nil {
					t.Fatal(err)
				}
			}
			unchanged := readPlanSetStatusFile(t, third, rel)
			args["plan_path"], args["execution_workspace"] = filepath.Join(third, rel), third
			_, err = PlanSetStatus().Execute(ctx, ownershipCall(t, root, id, svc, args))
			if wantErr != "" {
				if err == nil || !strings.Contains(err.Error(), wantErr) {
					t.Errorf("expected %q rejection, got %v", wantErr, err)
				}
				if got := readPlanSetStatusFile(t, third, rel); got != unchanged {
					t.Error("rejected binding mutated third workspace")
				}
			} else if err != nil {
				t.Fatal(err)
			}
			after, err := ownership.GetPlanOwnership(ctx, id, rel)
			if err != nil {
				t.Fatal(err)
			}
			if after.ConversationID != before.ConversationID || after.SourceRoot != before.SourceRoot || after.PlanHash != before.PlanHash || after.SpecPath != before.SpecPath || after.SpecHash != before.SpecHash {
				t.Errorf("approval metadata replaced: before=%+v after=%+v", before, after)
			}
			if wantErr != "" && after != before {
				t.Error("rejected binding changed ownership")
			}
			if wantErr == "" && after.ExecutionPlan != filepath.Join(third, rel) {
				t.Error("parent rebind not persisted")
			}
		})
	}
}
