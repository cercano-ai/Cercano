package builtins

import (
	"context"
	"encoding/json"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"

	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/capabilities"
	"cercano/source/server/internal/capabilities/agentadapter"
)

const planSetStatusSample = `# Demo Effort

## Phase 1
Objective: test semantic status updates.

- [ ] First task
- [ ] Shared title
- [ ] Parent task
  - [ ] Nested child

## Phase 2
Objective: test structural targeting.

- [ ] Shared title
- [ ] Other task
`

func writePlanSetStatusSample(t *testing.T) (dir, rel string) {
	t.Helper()
	dir = t.TempDir()
	rel = filepath.Join("efforts", "demo", "plan.md")
	abs := filepath.Join(dir, rel)
	if err := os.MkdirAll(filepath.Dir(abs), 0o755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(abs, []byte(planSetStatusSample), 0o644); err != nil {
		t.Fatal(err)
	}
	return dir, rel
}

func TestPlanSetStatus_Meta(t *testing.T) {
	c := PlanSetStatus()
	if c.Name() != "plan_set_status" {
		t.Errorf("Name() = %q", c.Name())
	}
	if c.Tier() != capabilities.TierW {
		t.Errorf("Tier() = %q, want TierW", c.Tier())
	}
	if !c.Surfaces().Has(capabilities.SurfaceAgent) {
		t.Error("missing SurfaceAgent")
	}
	if c.Surfaces().Has(capabilities.SurfaceMCP) {
		t.Error("plan_set_status is execution-session-only and should not be exposed over MCP")
	}
}

func TestPlanSetStatus_Execute_ByBareUniqueTitleWritesThrough(t *testing.T) {
	dir, rel := writePlanSetStatusSample(t)
	args, _ := json.Marshal(map[string]any{
		"execution_workspace": dir,
		"plan_path":           rel,
		"task_title":          "First task",
		"status":              "in_progress",
	})
	res, err := PlanSetStatus().Execute(context.Background(), &capabilities.Call{Args: args, WorkDir: dir})
	if err != nil {
		t.Fatalf("Execute: %v", err)
	}
	if !strings.Contains(res.Text, "First task") || !strings.Contains(res.Text, "in_progress") {
		t.Fatalf("unexpected result: %q", res.Text)
	}
	raw := readPlanSetStatusFile(t, dir, rel)
	if !strings.Contains(raw, "- [~] First task") {
		t.Fatalf("plan.md did not get the in-progress glyph:\n%s", raw)
	}
}

func TestPlanSetStatus_Execute_EmitsTaskChangeProgress(t *testing.T) {
	dir, rel := writePlanSetStatusSample(t)
	args, _ := json.Marshal(map[string]any{
		"execution_workspace": dir,
		"plan_path":           rel,
		"task_title":          "First task",
		"status":              "in_progress",
	})
	var events []agenttools.ProgressEvent
	_, err := PlanSetStatus().Execute(context.Background(), &capabilities.Call{
		Args:    args,
		WorkDir: dir,
		EmitProgress: func(ev agenttools.ProgressEvent) {
			events = append(events, ev)
		},
	})
	if err != nil {
		t.Fatalf("Execute: %v", err)
	}
	if len(events) != 2 {
		t.Fatalf("expected hydration plus one task-change progress event, got %d", len(events))
	}
	if events[0].TaskChangeKind != "updated" || events[0].TaskSnapshot.Title != "Demo Effort" {
		t.Fatalf("unexpected hydration event: %+v", events[0])
	}
	if len(events[0].TaskSnapshot.Children) != 2 {
		t.Fatalf("hydration should include the full plan tree, got %+v", events[0].TaskSnapshot)
	}
	if events[1].TaskChangeKind != "updated" {
		t.Fatalf("TaskChangeKind = %q, want updated", events[1].TaskChangeKind)
	}
	if events[1].TaskSnapshot.Title != "First task" || events[1].TaskSnapshot.Status != "in_progress" {
		t.Fatalf("unexpected task snapshot: %+v", events[1].TaskSnapshot)
	}
}

func TestPlanSetStatus_Execute_PhaseTitleDisambiguatesTaskTitle(t *testing.T) {
	dir, rel := writePlanSetStatusSample(t)
	args, _ := json.Marshal(map[string]any{
		"execution_workspace": dir,
		"plan_path":           rel,
		"phase_title":         "Phase 2",
		"task_title":          "Shared title",
		"status":              "done",
	})
	_, err := PlanSetStatus().Execute(context.Background(), &capabilities.Call{Args: args, WorkDir: dir})
	if err != nil {
		t.Fatalf("Execute: %v", err)
	}
	raw := readPlanSetStatusFile(t, dir, rel)
	if strings.Count(raw, "- [x] Shared title") != 1 {
		t.Fatalf("expected exactly one Shared title done, got:\n%s", raw)
	}
	phase2 := raw[strings.Index(raw, "## Phase 2"):]
	if !strings.Contains(phase2, "- [x] Shared title") {
		t.Fatalf("Phase 2 Shared title was not the one updated:\n%s", raw)
	}
}

func TestPlanSetStatus_Execute_TaskPathTargetsNestedTask(t *testing.T) {
	dir, rel := writePlanSetStatusSample(t)
	args, _ := json.Marshal(map[string]any{
		"execution_workspace": dir,
		"plan_path":           rel,
		"phase_title":         "Phase 1",
		"task_path":           []string{"Parent task", "Nested child"},
		"status":              "blocked",
	})
	_, err := PlanSetStatus().Execute(context.Background(), &capabilities.Call{Args: args, WorkDir: dir})
	if err != nil {
		t.Fatalf("Execute: %v", err)
	}
	raw := readPlanSetStatusFile(t, dir, rel)
	if !strings.Contains(raw, "  - [-] Nested child") {
		t.Fatalf("nested task did not get blocked glyph:\n%s", raw)
	}
}

func TestPlanSetStatus_Execute_DuplicateBareTitleRequiresContext(t *testing.T) {
	dir, rel := writePlanSetStatusSample(t)
	args, _ := json.Marshal(map[string]any{
		"execution_workspace": dir,
		"plan_path":           rel,
		"task_title":          "Shared title",
		"status":              "done",
	})
	_, err := PlanSetStatus().Execute(context.Background(), &capabilities.Call{Args: args, WorkDir: dir})
	if err == nil || !strings.Contains(err.Error(), "provide phase_title or task_path") {
		t.Fatalf("expected context-required ambiguity error, got %v", err)
	}
}

func TestPlanSetStatus_Execute_ValidatesStatusAndPath(t *testing.T) {
	_, err := PlanSetStatus().Execute(context.Background(), &capabilities.Call{Args: json.RawMessage(`{"plan_path":"p.md","task_title":"x","status":"bogus"}`)})
	if err == nil || !strings.Contains(err.Error(), "invalid status") {
		t.Fatalf("expected invalid-status error, got %v", err)
	}
	_, err = PlanSetStatus().Execute(context.Background(), &capabilities.Call{Args: json.RawMessage(`{"status":"done"}`)})
	if err == nil || !strings.Contains(err.Error(), "plan_path is required") {
		t.Fatalf("expected missing-path error, got %v", err)
	}
}

func readPlanSetStatusFile(t *testing.T, dir, rel string) string {
	t.Helper()
	raw, err := os.ReadFile(filepath.Join(dir, rel))
	if err != nil {
		t.Fatal(err)
	}
	return string(raw)
}

func TestPlanSetStatus_RequiresExecutionWorkspace(t *testing.T) {
	dir, rel := writePlanSetStatusSample(t)
	for _, workspace := range []any{nil, "", "  "} {
		args := map[string]any{"plan_path": rel, "task_title": "First task", "status": "done"}
		if workspace != nil {
			args["execution_workspace"] = workspace
		}
		raw, _ := json.Marshal(args)
		_, err := PlanSetStatus().Execute(context.Background(), &capabilities.Call{Args: raw, WorkDir: dir})
		if err == nil || !strings.Contains(err.Error(), "execution_workspace is required") {
			t.Errorf("workspace %v: expected required workspace error, got %v", workspace, err)
		}
	}
	if got := readPlanSetStatusFile(t, dir, rel); got != planSetStatusSample {
		t.Fatal("missing workspace mutated conversation plan")
	}
}

func TestPlanSetStatus_RoutesToSelectedWorkspace(t *testing.T) {
	main, rel := writePlanSetStatusSample(t)
	feature, _ := writePlanSetStatusSample(t)
	raw, _ := json.Marshal(map[string]any{"execution_workspace": feature, "plan_path": rel, "task_title": "First task", "status": "done"})
	_, err := PlanSetStatus().Execute(context.Background(), &capabilities.Call{Args: raw, WorkDir: main})
	if err != nil {
		t.Fatal(err)
	}
	if got := readPlanSetStatusFile(t, main, rel); got != planSetStatusSample {
		t.Error("conversation workspace was mutated")
	}
	if got := readPlanSetStatusFile(t, feature, rel); !strings.Contains(got, "- [x] First task") {
		t.Error("selected workspace was not mutated")
	}
}

func TestPlanSetStatus_RejectsWorkspaceEscapes(t *testing.T) {
	workspace, rel := writePlanSetStatusSample(t)
	outside, _ := writePlanSetStatusSample(t)
	outsidePlan := filepath.Join(outside, rel)
	relativeEscape, err := filepath.Rel(workspace, outsidePlan)
	if err != nil {
		t.Fatal(err)
	}
	dirLink := filepath.Join(workspace, "escape-dir")
	fileLink := filepath.Join(workspace, "escape.md")
	if err := os.Symlink(outside, dirLink); err != nil {
		t.Fatal(err)
	}
	if err := os.Symlink(outsidePlan, fileLink); err != nil {
		t.Fatal(err)
	}
	for _, path := range []string{outsidePlan, filepath.Join(outside, "missing.md"), relativeEscape, filepath.Join("escape-dir", rel), fileLink} {
		t.Run(path, func(t *testing.T) {
			raw, _ := json.Marshal(map[string]any{"execution_workspace": workspace, "plan_path": path, "task_title": "First task", "status": "done"})
			_, err := PlanSetStatus().Execute(context.Background(), &capabilities.Call{Args: raw, WorkDir: outside})
			if err == nil || !strings.Contains(err.Error(), "outside execution_workspace") || !strings.Contains(err.Error(), "explicitly select") {
				t.Fatalf("expected actionable containment error, got %v", err)
			}
		})
	}
	if got := readPlanSetStatusFile(t, outside, rel); got != planSetStatusSample {
		t.Fatal("outside plan mutated")
	}
	if got := readPlanSetStatusFile(t, workspace, rel); got != planSetStatusSample {
		t.Fatal("workspace plan mutated")
	}
}

func TestPlanSetStatus_ExplicitWorkspaceKinds(t *testing.T) {
	for _, kind := range []string{"non-git", "current-branch", "relative", "symlink-root", "absolute-plan"} {
		t.Run(kind, func(t *testing.T) {
			dir, rel := writePlanSetStatusSample(t)
			workspace, path := dir, rel
			if kind == "current-branch" {
				if out, err := exec.Command("git", "init", dir).CombinedOutput(); err != nil {
					t.Fatalf("git init: %v: %s", err, out)
				}
			}
			if kind == "relative" {
				workspace = "."
			}
			if kind == "symlink-root" {
				workspace = filepath.Join(t.TempDir(), "linked-workspace")
				if err := os.Symlink(dir, workspace); err != nil {
					t.Fatal(err)
				}
				path = filepath.Join(workspace, rel)
			}
			if kind == "absolute-plan" {
				path = filepath.Join(dir, rel)
			}
			raw, _ := json.Marshal(map[string]any{"execution_workspace": workspace, "plan_path": path, "task_title": "First task", "status": "done"})
			_, err := PlanSetStatus().Execute(context.Background(), &capabilities.Call{Args: raw, WorkDir: dir})
			if err != nil {
				t.Fatal(err)
			}
			if got := readPlanSetStatusFile(t, dir, rel); !strings.Contains(got, "- [x] First task") {
				t.Fatal("plan not updated")
			}
		})
	}
}

func TestPlanSetStatus_WorkspaceSchemaAndGuidance(t *testing.T) {
	var schema struct {
		Required   []string
		Properties map[string]json.RawMessage
	}
	if err := json.Unmarshal(PlanSetStatus().Schema(), &schema); err != nil {
		t.Fatal(err)
	}
	found := false
	for _, name := range schema.Required {
		if name == "execution_workspace" {
			found = true
		}
	}
	if !found || schema.Properties["execution_workspace"] == nil {
		t.Fatal("schema must require execution_workspace")
	}
	for _, phrase := range []string{"before the first mutation", "every call and delegation", "never defaults", "non-Git"} {
		if !strings.Contains(PlanSetStatus().Description(), phrase) {
			t.Errorf("tool description missing %q", phrase)
		}
	}
}

// Exercise the published agent schema and execution adapter, not just Execute.
func TestPlanSetStatus_AgentRegistryWorkspaceIntegration(t *testing.T) {
	main, rel := writePlanSetStatusSample(t)
	feature, _ := writePlanSetStatusSample(t)
	registry := capabilities.NewRegistry(capabilities.Services{})
	Register(registry)
	tools := agentadapter.BuildAgentRegistry(registry, nil, nil)
	tool, ok := tools.Get("plan_set_status")
	if !ok {
		t.Fatal("missing plan_set_status in agent registry")
	}
	if !strings.Contains(string(tool.Schema()), `"execution_workspace"`) {
		t.Fatal("agent schema lost workspace argument")
	}
	ctx := agenttools.WithWorkDir(context.Background(), main)
	args := map[string]any{"execution_workspace": feature, "plan_path": rel, "task_title": "First task", "status": "in_progress"}
	raw, _ := json.Marshal(args)
	if _, err := tool.Execute(ctx, raw); err != nil {
		t.Fatal(err)
	}
	// No sticky workspace after a successful call: each call must name it again.
	delete(args, "execution_workspace")
	args["status"] = "done"
	raw, _ = json.Marshal(args)
	if _, err := tool.Execute(ctx, raw); err == nil || !strings.Contains(err.Error(), "execution_workspace is required") {
		t.Fatalf("workspace omitted after success: %v", err)
	}
	if got := readPlanSetStatusFile(t, main, rel); got != planSetStatusSample {
		t.Fatal("adapter mutated conversation plan")
	}
	if got := readPlanSetStatusFile(t, feature, rel); !strings.Contains(got, "- [~] First task") {
		t.Fatal("adapter did not route status to selected workspace")
	}
}
