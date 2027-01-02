package builtins

import (
	"context"
	"encoding/json"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"cercano/source/server/internal/capabilities"
)

// writePlanDocs creates efforts/e1/{spec,plan}.md under dir.
func writePlanDocs(t *testing.T, dir string) {
	t.Helper()
	if err := os.MkdirAll(filepath.Join(dir, "efforts", "e1"), 0o755); err != nil {
		t.Fatal(err)
	}
	for _, n := range []string{"spec.md", "plan.md"} {
		if err := os.WriteFile(filepath.Join(dir, "efforts", "e1", n), []byte("# "+n+"\n"), 0o644); err != nil {
			t.Fatal(err)
		}
	}
}

// parentWithNestedGit returns a non-Git conversation root holding a Git project
// in app/ whose planning docs live in app/efforts/e1.
func parentWithNestedGit(t *testing.T) (parent, app string) {
	t.Helper()
	app = tempGitRepo(t)
	parent = t.TempDir()
	dst := filepath.Join(parent, "app")
	if err := os.Rename(app, dst); err != nil {
		t.Fatal(err)
	}
	writePlanDocs(t, dst)
	return parent, dst
}

func approve(t *testing.T, workDir string, args map[string]any) (*capabilities.Result, string, error) {
	t.Helper()
	svc, entered := spyProfiles()
	raw, _ := json.Marshal(args)
	res, err := RequestPlanApproval().Execute(context.Background(), &capabilities.Call{Args: raw, WorkDir: workDir, Svc: svc})
	return res, *entered, err
}

// Without project_root the nested Git project is never guessed: approval fails
// and stays in planning mode instead of leaving it with no verified record.
func TestRequestPlanApproval_ParentFolderDoesNotGuessNestedProject(t *testing.T) {
	parent, app := parentWithNestedGit(t)
	head := gitOut(t, app, "rev-parse", "HEAD")
	_, entered, err := approve(t, parent, map[string]any{"effort": "e1", "summary": "s"})
	if err == nil {
		t.Fatal("approval without a verifiable record must fail")
	}
	if entered != "" {
		t.Fatalf("left planning mode: %q", entered)
	}
	for _, want := range []string{"project_root", "stays in planning mode"} {
		if !strings.Contains(err.Error(), want) {
			t.Fatalf("error %q missing %q", err, want)
		}
	}
	if gitOut(t, app, "rev-parse", "HEAD") != head {
		t.Fatal("committed in a guessed project")
	}
}

func TestRequestPlanApproval_ExplicitProjectRootCommitsNestedGit(t *testing.T) {
	parent, app := parentWithNestedGit(t)
	args := map[string]any{"effort": "e1", "summary": "s", "project_root": "./app/"}
	res, entered, err := approve(t, parent, args)
	if err != nil {
		t.Fatal(err)
	}
	if entered != "default" {
		t.Fatalf("entered %q", entered)
	}
	files := gitOut(t, app, "show", "--name-only", "--format=", "HEAD")
	if files != "efforts/e1/plan.md\nefforts/e1/spec.md" {
		t.Fatalf("committed %q", files)
	}
	raw, _ := json.Marshal(args)
	plan, ok := ParseApprovedPlan(raw, res.Text)
	if !ok || plan.ProjectRoot != "app" || plan.Commit != gitOut(t, app, "rev-parse", "HEAD") || plan.Digest != "" {
		t.Fatalf("record %+v ok=%v\n%s", plan, ok, res.Text)
	}
	// The record must not be satisfiable with a different root in the args.
	other, _ := json.Marshal(map[string]any{"effort": "e1", "summary": "s"})
	if _, ok := ParseApprovedPlan(other, res.Text); ok {
		t.Fatal("record accepted with a different project root")
	}
}

func TestRequestPlanApproval_ExplicitProjectRootWithoutGitRecordsDigest(t *testing.T) {
	parent := t.TempDir()
	writePlanDocs(t, filepath.Join(parent, "docs"))
	args := map[string]any{"effort": "e1", "summary": "s", "project_root": "docs"}
	res, entered, err := approve(t, parent, args)
	if err != nil || entered != "default" {
		t.Fatalf("%v %q", err, entered)
	}
	raw, _ := json.Marshal(args)
	plan, ok := ParseApprovedPlan(raw, res.Text)
	want, _ := PlanDigest(filepath.Join(parent, "docs"), "efforts/e1/spec.md", "efforts/e1/plan.md")
	if !ok || plan.ProjectRoot != "docs" || plan.Digest != want || plan.Commit != "" {
		t.Fatalf("record %+v ok=%v", plan, ok)
	}
}

// Outside Git, approval must still verify the docs before leaving planning.
func TestRequestPlanApproval_NonGitWithoutDocsKeepsPlanning(t *testing.T) {
	_, entered, err := approve(t, t.TempDir(), map[string]any{"effort": "e1", "summary": "s"})
	if err == nil || entered != "" || !strings.Contains(err.Error(), "stays in planning mode") {
		t.Fatalf("err=%v entered=%q", err, entered)
	}
}

func TestRequestPlanApproval_RejectsUnsafeProjectRoot(t *testing.T) {
	parent, _ := parentWithNestedGit(t)
	if err := os.Symlink(filepath.Join(parent, "app"), filepath.Join(parent, "link")); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(parent, "file"), nil, 0o644); err != nil {
		t.Fatal(err)
	}
	for _, root := range []string{"/abs", "~/x", "..", "../app", "app/../..", "link", "link/efforts", "missing", "file"} {
		t.Run(root, func(t *testing.T) {
			_, entered, err := approve(t, parent, map[string]any{"effort": "e1", "summary": "s", "project_root": root})
			if err == nil || entered != "" || !strings.Contains(err.Error(), "project_root") {
				t.Fatalf("err=%v entered=%q", err, entered)
			}
		})
	}
}

func TestRequestPlanApproval_MessageExplainsNewChatWithoutFallback(t *testing.T) {
	dir := tempGitRepo(t)
	writePlanDocs(t, dir)
	res, _, err := approve(t, dir, map[string]any{"effort": "e1", "summary": "s"})
	if err != nil {
		t.Fatal(err)
	}
	for _, want := range []string{"request_autonomous_execution", "destination: new_chat", "no fallback", "Approved project root: ."} {
		if !strings.Contains(res.Text, want) {
			t.Fatalf("result lacks %q:\n%s", want, res.Text)
		}
	}
}

// Records written before project_root existed still parse, rooted at the
// conversation folder.
func TestParseApprovedPlan_LegacyRecords(t *testing.T) {
	const legacy = "Plan approved. Left planning mode; normal implementation tools are available. Before beginning implementation, call request_autonomous_execution with a concise autonomous run brief from the approved spec.md/plan.md. That single follow-up asks: \"Plan approved. Execute it autonomously with this run brief?\" If the user says yes, autonomous mode starts from that approval; if no, proceed step-by-step under the executing-plans protocol."
	args := json.RawMessage(`{"effort":"e1","summary":"s"}`)
	commit := strings.Repeat("a", 40)
	plan, ok := ParseApprovedPlan(args, legacy+"\nApproved plan commit: "+commit+"\nPlanning docs committed.")
	if !ok || plan.ProjectRoot != "." || plan.Commit != commit || plan.PlanPath != "efforts/e1/plan.md" {
		t.Fatalf("%+v %v", plan, ok)
	}
	digest := strings.Repeat("b", 64)
	if plan, ok := ParseApprovedPlan(args, legacy+"\nApproved plan sha256: "+digest); !ok || plan.Digest != digest || plan.ProjectRoot != "." {
		t.Fatalf("%+v %v", plan, ok)
	}
	// A legacy record cannot claim a non-default root.
	if _, ok := ParseApprovedPlan(json.RawMessage(`{"effort":"e1","project_root":"app"}`), legacy+"\nApproved plan commit: "+commit); ok {
		t.Fatal("legacy record accepted with a project root")
	}
	// A new record must carry its root line.
	if _, ok := ParseApprovedPlan(args, planApprovedMessage+"\nApproved plan commit: "+commit+"\nSummary: x"); ok {
		t.Fatal("new record without a root line accepted")
	}
}
