package builtins

import (
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/taskrun"
	"context"
	"encoding/json"
	"net/url"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"cercano/source/server/internal/capabilities"
	"cercano/source/server/internal/dispatch"
)

// TestGitLand_Meta checks name, tier, and surfaces.
func TestGitLand_Meta(t *testing.T) {
	cap := GitLand()
	if cap.Name() != "git_land" {
		t.Fatalf("name: %q", cap.Name())
	}
	if cap.Tier() != capabilities.TierX {
		t.Fatalf("tier: %q", cap.Tier())
	}
	if cap.Surfaces() != (capabilities.SurfaceAgent | capabilities.SurfaceMCP) {
		t.Fatalf("surfaces: %v", cap.Surfaces())
	}
}

// TestGitLandCleanFinalizes is the canonical plan test (verbatim from plan.md):
// a clean rebase land with test_command:"true", no conflicts, asserts name/tier (git_land/TierX),
// that the injected Svc.Dispatch stub is NOT called (clean land skips review),
// and the result says "ready to push", and main contains feature afterward.
func TestGitLandCleanFinalizes(t *testing.T) {
	cap := GitLand()
	if cap.Name() != "git_land" || cap.Tier() != capabilities.TierX {
		t.Fatalf("name/tier: %q %q", cap.Name(), cap.Tier())
	}

	dir := tempGitRepo(t)
	sh := func(args ...string) {
		c := exec.Command("git", append([]string{"-C", dir}, args...)...)
		if out, err := c.CombinedOutput(); err != nil {
			t.Fatalf("%v: %s", args, out)
		}
	}

	// Create feature branch with a commit.
	sh("checkout", "-b", "feature")
	if err := os.WriteFile(filepath.Join(dir, "f.txt"), []byte("f"), 0o644); err != nil {
		t.Fatal(err)
	}
	sh("add", "-A")
	sh("commit", "-m", "feat: f")

	// Advance main independently — commit .cercano/gitflow.yaml there too.
	sh("checkout", "main")
	if err := os.MkdirAll(filepath.Join(dir, ".cercano"), 0o755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(
		filepath.Join(dir, ".cercano", "gitflow.yaml"),
		[]byte("trunk: main\ntest_command: \"true\"\n"),
		0o644,
	); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(dir, "m.txt"), []byte("m"), 0o644); err != nil {
		t.Fatal(err)
	}
	sh("add", "-A")
	sh("commit", "-m", "chore: m")

	dispatchCalled := false
	svc := capabilities.Services{
		Dispatch: func(_ context.Context, spec dispatch.Spec) (dispatch.Result, error) {
			dispatchCalled = true
			return dispatch.Result{}, nil
		},
	}

	args, _ := json.Marshal(map[string]any{"feature": "feature", "cwd": dir})
	res, err := cap.Execute(context.Background(), &capabilities.Call{
		Args:    args,
		WorkDir: dir,
		Svc:     svc,
	})
	if err != nil {
		t.Fatal(err)
	}

	// Clean land must NOT invoke the review dispatch.
	if dispatchCalled {
		t.Fatal("clean land must not invoke the review dispatch")
	}

	// Result must mention ready-to-push.
	if !strings.Contains(res.Text, "ready to push") {
		t.Fatalf("expected ready-to-push, got %q", res.Text)
	}

	// main must now contain feature (merge-base --is-ancestor exits 0).
	cmd := exec.Command("git", "-C", dir, "merge-base", "--is-ancestor", "feature", "main")
	if out, err := cmd.CombinedOutput(); err != nil {
		t.Fatalf("feature not ancestor of main after land: %v\n%s", err, out)
	}
}

// landConflictRepo builds a repo where landing `feature` onto `main` conflicts
// in shared.txt, writes the given gitflow.yaml on main, then runs git_land
// (continue=false) to pause mid-rebase. shared.txt is left with conflict markers;
// callers resolve it and re-invoke with continue=true. Returns the repo dir.
func landConflictRepo(t *testing.T, gitflowYAML string) string {
	t.Helper()
	dir := tempGitRepo(t)
	sh := func(args ...string) {
		c := exec.Command("git", append([]string{"-C", dir}, args...)...)
		if out, err := c.CombinedOutput(); err != nil {
			t.Fatalf("%v: %s", args, out)
		}
	}
	write := func(name, content string) {
		if err := os.WriteFile(filepath.Join(dir, name), []byte(content), 0o644); err != nil {
			t.Fatal(err)
		}
	}
	write("shared.txt", "base")
	sh("add", "-A")
	sh("commit", "-m", "chore: base")
	if err := os.MkdirAll(filepath.Join(dir, ".cercano"), 0o755); err != nil {
		t.Fatal(err)
	}
	write(".cercano/gitflow.yaml", gitflowYAML)
	sh("add", "-A")
	sh("commit", "-m", "chore: cfg")
	sh("checkout", "-b", "feature")
	write("shared.txt", "feature-change")
	sh("add", "-A")
	sh("commit", "-m", "feat: f")
	sh("checkout", "main")
	write("shared.txt", "main-change")
	sh("add", "-A")
	sh("commit", "-m", "chore: m")

	args, _ := json.Marshal(map[string]any{"feature": "feature", "cwd": dir})
	res, err := GitLand().Execute(context.Background(), &capabilities.Call{Args: args, WorkDir: dir})
	if err != nil {
		t.Fatal(err)
	}
	if !strings.Contains(res.Text, "Conflicted files") {
		t.Fatalf("expected a conflict pause, got %q", res.Text)
	}
	return dir
}

func mainContainsFeature(dir string) bool {
	return exec.Command("git", "-C", dir, "merge-base", "--is-ancestor", "feature", "main").Run() == nil
}

// TestGitLandFloorRequiresHumanReview: a conflict in a sensitive path must trip
// the deterministic floor — human review required, NOT finalized, and the model
// review dispatch is NOT even consulted (floor is checked first).
func TestGitLandFloorRequiresHumanReview(t *testing.T) {
	dir := landConflictRepo(t, "trunk: main\ntest_command: \"true\"\nsensitive_paths:\n  - \"shared.txt\"\n")
	if err := os.WriteFile(filepath.Join(dir, "shared.txt"), []byte("resolved"), 0o644); err != nil {
		t.Fatal(err)
	}
	dispatchCalled := false
	svc := capabilities.Services{
		Dispatch: func(_ context.Context, _ dispatch.Spec) (dispatch.Result, error) {
			dispatchCalled = true
			return dispatch.Result{}, nil
		},
	}
	args, _ := json.Marshal(map[string]any{"feature": "feature", "continue": true, "cwd": dir})
	res, err := GitLand().Execute(context.Background(), &capabilities.Call{Args: args, WorkDir: dir, Svc: svc})
	if err != nil {
		t.Fatal(err)
	}
	if !strings.Contains(res.Text, "human review required") {
		t.Fatalf("expected floor to require human review, got %q", res.Text)
	}
	if dispatchCalled {
		t.Fatal("deterministic floor must trip BEFORE the model review dispatch")
	}
	if mainContainsFeature(dir) {
		t.Fatal("must NOT finalize to trunk when the floor requires human review")
	}
}

// TestGitLandRiskyVerdictStops: a RISKY review verdict must stop the land —
// not finalized to trunk.
func TestGitLandRiskyVerdictStops(t *testing.T) {
	dir := landConflictRepo(t, "trunk: main\ntest_command: \"true\"\n")
	if err := os.WriteFile(filepath.Join(dir, "shared.txt"), []byte("resolved"), 0o644); err != nil {
		t.Fatal(err)
	}
	var gotPrompt string
	svc := capabilities.Services{
		Dispatch: func(_ context.Context, spec dispatch.Spec) (dispatch.Result, error) {
			gotPrompt = spec.Prompt
			return dispatch.Result{Text: "VERDICT: RISKY\nREASONING: dropped a guard clause"}, nil
		},
	}
	args, _ := json.Marshal(map[string]any{"feature": "feature", "continue": true, "cwd": dir})
	res, err := GitLand().Execute(context.Background(), &capabilities.Call{Args: args, WorkDir: dir, Svc: svc})
	if err != nil {
		t.Fatal(err)
	}
	if !strings.Contains(res.Text, "review flagged risk") {
		t.Fatalf("expected risk stop, got %q", res.Text)
	}
	// The review must see the ACTUAL resolution, not an empty diff: the prompt
	// should embed the resolved content.
	if !strings.Contains(gotPrompt, "resolved") {
		t.Fatalf("review prompt should contain the resolution diff (the resolved content), got: %q", gotPrompt)
	}
	if mainContainsFeature(dir) {
		t.Fatal("must NOT finalize to trunk when review flags risk")
	}
}

// TestGitLandSafeVerdictLands: a SAFE review verdict must allow the land to finalize —
// main must contain feature afterward.
func TestGitLandSafeVerdictLands(t *testing.T) {
	dir := landConflictRepo(t, "trunk: main\ntest_command: \"true\"\n")
	if err := os.WriteFile(filepath.Join(dir, "shared.txt"), []byte("resolved"), 0o644); err != nil {
		t.Fatal(err)
	}
	svc := capabilities.Services{
		Dispatch: func(_ context.Context, spec dispatch.Spec) (dispatch.Result, error) {
			return dispatch.Result{Text: "VERDICT: SAFE\nREASONING: trivial"}, nil
		},
	}
	args, _ := json.Marshal(map[string]any{"feature": "feature", "continue": true, "cwd": dir})
	res, err := GitLand().Execute(context.Background(), &capabilities.Call{Args: args, WorkDir: dir, Svc: svc})
	if err != nil {
		t.Fatal(err)
	}
	if !strings.Contains(res.Text, "ready to push") {
		t.Fatalf("expected ready-to-push after safe verdict, got %q", res.Text)
	}
	if !mainContainsFeature(dir) {
		t.Fatal("feature must be ancestor of main after safe verdict land")
	}
}

func TestGitLandDescriptionPostLandCleanup(t *testing.T) {
	for _, want := range []string{"After success", "worktree-first protocol", "containment and cleanliness", "by default", "without force or implicit branch deletion", "retained path and reason", "Cleanup is not performed by this tool"} {
		if !strings.Contains(GitLand().Description(), want) {
			t.Errorf("git_land description missing %q", want)
		}
	}
}

// Exercise the production landing capability, durable native task and isolated suite.
func TestGitLandFullSuiteQueue(t *testing.T) {
	ctx := context.Background()
	store, err := conversation.Open(filepath.Join(t.TempDir(), "suite.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer store.Close()
	manager, err := taskrun.New(store.(conversation.TaskStore), func(context.Context, dispatch.Spec) (dispatch.Result, error) { panic("unexpected inference dispatch") }, nil)
	if err != nil {
		t.Fatal(err)
	}
	defer manager.Close(ctx)
	parent := "A"
	dir := tempGitRepo(t)
	write := func(name, text string) {
		t.Helper()
		path := filepath.Join(dir, name)
		if err := os.MkdirAll(filepath.Dir(path), 0755); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(path, []byte(text), 0644); err != nil {
			t.Fatal(err)
		}
	}
	git := func(args ...string) string {
		t.Helper()
		out, err := exec.Command("git", append([]string{"-C", dir}, args...)...).CombinedOutput()
		if err != nil {
			t.Fatalf("%v: %s", args, out)
		}
		return strings.TrimSpace(string(out))
	}
	git("branch", "-m", "release")
	write(".cercano/gitflow.yaml", "trunk: release\nfocused_command: test -n \"$CERCANO_LAND_BASE\" && test ! -f reject\nmanaged_suite: true\n")
	signals := t.TempDir()
	t.Setenv("LAND_SIGNALS", signals)
	write("scripts/local-land.py", `import os, subprocess, sys, time
from pathlib import Path
s = Path(os.environ['LAND_SIGNALS'])
label = Path('label').read_text()
sha = subprocess.check_output(['git','rev-parse','HEAD'],text=True).strip()
assert subprocess.run(['git','symbolic-ref','-q','HEAD']).returncode == 1
(s / label).write_text(sha)
if label == 'A':
    for n in range(600):
        if (s / 'release').exists(): break
        time.sleep(.05)
    else: sys.exit(9)
assert Path('label').read_text() == label
if label == 'C': print('--- FAIL: TestFixture (0.01s)')
sys.exit(7 if label == 'C' else 0)
`)
	git("add", ".")
	git("commit", "-m", "config")
	base := git("rev-parse", "release")
	git("checkout", "-b", "topic")
	write("reject", "x")
	git("add", ".")
	git("commit", "-m", "reject")
	args, _ := json.Marshal(map[string]string{"feature": "topic", "cwd": dir})
	land := func() string {
		t.Helper()
		if err := store.EnsureConversation(ctx, parent, dir, ""); err != nil {
			t.Fatal(err)
		}
		res, err := GitLand().Execute(context.Background(), &capabilities.Call{Args: args, WorkDir: dir, ConversationID: parent, Svc: capabilities.Services{Tasks: manager}})
		if err != nil {
			t.Fatal(err)
		}
		return res.Text
	}
	if msg := land(); !strings.Contains(msg, "not landing") || git("rev-parse", "release") != base {
		t.Fatal(msg)
	}
	git("rm", "reject")
	wait := func(check func() bool) {
		t.Helper()
		until := time.Now().Add(15 * time.Second)
		for time.Now().Before(until) {
			if check() {
				return
			}
			time.Sleep(50 * time.Millisecond)
		}
		t.Fatal("timed out")
	}
	shas := map[string]string{}
	for _, label := range []string{"A", "B", "C"} {
		parent = label
		git("checkout", "topic")
		write("label", label)
		git("add", ".")
		git("commit", "-m", label)
		shas[label] = git("rev-parse", "HEAD")
		if msg := land(); !strings.Contains(msg, "ready to push") || git("rev-parse", "release") != shas[label] {
			t.Fatal(msg)
		}
		if label == "A" {
			wait(func() bool { b, _ := os.ReadFile(filepath.Join(signals, label)); return string(b) == shas[label] })
		}
	}
	if err := os.WriteFile(filepath.Join(signals, "release"), nil, 0644); err != nil {
		t.Fatal(err)
	}
	for _, label := range []string{"A", "B", "C"} {
		tasks, err := manager.List(ctx, label, 10)
		if err != nil || len(tasks) != 1 {
			t.Fatalf("%s tasks: %v %v", label, tasks, err)
		}
		task, err := manager.Wait(ctx, label, tasks[0].ID)
		if err != nil {
			t.Fatal(err)
		}
		turns, err := store.GetTurns(ctx, label)
		if err != nil {
			t.Fatal(err)
		}
		if label == "C" {
			if task.Status != "failed" || len(turns) != 1 || turns[0].Content != task.Error || !strings.Contains(task.Error, "TestFixture") || !strings.Contains(task.Error, shas[label][:8]) || !strings.HasPrefix(task.Error, "**Change landed on release; Full suite failed.**") {
				t.Fatalf("bad report: %+v %+v", task, turns)
			}
			heading, _, _ := strings.Cut(task.Error, "\n\n")
			if strings.Contains(heading, dir) || !strings.Contains(task.Error, "[View test log](<file:") {
				t.Fatalf("bad notice: %s", task.Error)
			}
			_, target, _ := strings.Cut(task.Error, "[View test log](<")
			target, _, _ = strings.Cut(target, ">)")
			u, err := url.Parse(target)
			if err != nil || u.Scheme != "file" {
				t.Fatalf("bad log URL: %q (%v)", target, err)
			}
			path := u.Path
			if _, err := os.Stat(path); err != nil {
				t.Fatal(err)
			}
		} else if task.Status != "completed" || len(turns) != 0 {
			t.Fatalf("unexpected outcome %v %v", task, turns)
		}
	}
	if _, err := os.Stat(filepath.Join(signals, "B")); !os.IsNotExist(err) {
		t.Fatal("superseded B ran")
	}
	b, err := os.ReadFile(filepath.Join(signals, "C"))
	if err != nil || string(b) != shas["C"] {
		t.Fatal("C did not run on landed SHA")
	}
}
