package builtins

import (
	"context"
	"encoding/json"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"

	"cercano/source/server/internal/capabilities"
)

// --- git_stash ---

// mustMarshal is a small helper for building Call.Args in tests.
func mustMarshal(t *testing.T, v any) json.RawMessage {
	t.Helper()
	b, err := json.Marshal(v)
	if err != nil {
		t.Fatal(err)
	}
	return b
}

func TestGitStashCap_Meta(t *testing.T) {
	cap := GitStash()
	if cap.Name() != "git_stash" {
		t.Fatalf("name wrong: %q", cap.Name())
	}
	// X-tier is load-bearing: Permissive mode only prompts for X-tier
	// tools, so a W-tier stash would run silently. The confirm gate must
	// fire for every stash action in every permission mode.
	if cap.Tier() != capabilities.TierX {
		t.Fatalf("tier wrong: %v", cap.Tier())
	}
	want := capabilities.SurfaceAgent | capabilities.SurfaceMCP
	if cap.Surfaces() != want {
		t.Fatalf("surfaces wrong: %v", cap.Surfaces())
	}
}

// stashStatus runs git in dir and returns trimmed combined output.
func stashStatus(t *testing.T, dir string, args ...string) string {
	t.Helper()
	cmd := exec.Command("git", args...)
	cmd.Dir = dir
	out, _ := cmd.CombinedOutput()
	return strings.TrimSpace(string(out))
}

func TestGitStashCap_PushListPopRoundTrip(t *testing.T) {
	dir := initWriteTestRepo(t)
	cap := GitStash()

	// Dirty the tracked file.
	if err := os.WriteFile(filepath.Join(dir, "hello.txt"), []byte("changed\n"), 0o644); err != nil {
		t.Fatal(err)
	}

	args, _ := json.Marshal(map[string]any{
		"action":  "push",
		"message": "test stash message",
		"cwd":     dir,
	})
	res, err := cap.Execute(context.Background(), &capabilities.Call{Args: args})
	if err != nil {
		t.Fatalf("push failed: %v", err)
	}
	if !strings.Contains(res.Detail, "pushed") {
		t.Fatalf("detail wrong: %q", res.Detail)
	}

	// Working tree must be clean again.
	if got := stashStatus(t, dir, "status", "--porcelain"); got != "" {
		t.Fatalf("working tree not clean after push: %s", got)
	}

	// List must show the stash with its message.
	res, err = cap.Execute(context.Background(), &capabilities.Call{
		Args: mustMarshal(t, map[string]any{"action": "list", "cwd": dir}),
	})
	if err != nil {
		t.Fatalf("list failed: %v", err)
	}
	if !strings.Contains(res.Text, "test stash message") {
		t.Fatalf("list missing stash message: %q", res.Text)
	}

	// Pop restores the change.
	res, err = cap.Execute(context.Background(), &capabilities.Call{
		Args: mustMarshal(t, map[string]any{"action": "pop", "index": 0, "cwd": dir}),
	})
	if err != nil {
		t.Fatalf("pop failed: %v", err)
	}
	data, err := os.ReadFile(filepath.Join(dir, "hello.txt"))
	if err != nil || string(data) != "changed\n" {
		t.Fatalf("pop did not restore change: %q (%v)", string(data), err)
	}
	if got := stashStatus(t, dir, "stash", "list"); got != "" {
		t.Fatalf("stash stack not empty after pop: %s", got)
	}
}

func TestGitStashCap_PushIncludeUntrackedAndPathspec(t *testing.T) {
	dir := initWriteTestRepo(t)
	cap := GitStash()

	if err := os.WriteFile(filepath.Join(dir, "extra.txt"), []byte("extra\n"), 0o644); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(dir, "keep.txt"), []byte("keep\n"), 0o644); err != nil {
		t.Fatal(err)
	}

	args, _ := json.Marshal(map[string]any{
		"action":            "push",
		"include_untracked": true,
		"paths":             []string{"extra.txt"},
		"cwd":               dir,
	})
	if _, err := cap.Execute(context.Background(), &capabilities.Call{Args: args}); err != nil {
		t.Fatalf("push failed: %v", err)
	}

	if _, err := os.Stat(filepath.Join(dir, "extra.txt")); !os.IsNotExist(err) {
		t.Fatal("untracked file not stashed")
	}
	if _, err := os.Stat(filepath.Join(dir, "keep.txt")); err != nil {
		t.Fatalf("pathspec-external file should remain: %v", err)
	}
}

func TestGitStashCap_ApplyAndDropWithStringRef(t *testing.T) {
	dir := initWriteTestRepo(t)
	cap := GitStash()

	if err := os.WriteFile(filepath.Join(dir, "hello.txt"), []byte("v2\n"), 0o644); err != nil {
		t.Fatal(err)
	}
	if _, err := cap.Execute(context.Background(), &capabilities.Call{
		Args: mustMarshal(t, map[string]any{"action": "push", "cwd": dir}),
	}); err != nil {
		t.Fatalf("push failed: %v", err)
	}

	// Apply keeps the entry on the stack.
	if _, err := cap.Execute(context.Background(), &capabilities.Call{
		Args: mustMarshal(t, map[string]any{"action": "apply", "index": "stash@{0}", "cwd": dir}),
	}); err != nil {
		t.Fatalf("apply failed: %v", err)
	}
	if got := stashStatus(t, dir, "stash", "list"); !strings.Contains(got, "stash@{0}") {
		t.Fatalf("apply should keep entry: %s", got)
	}

	// Drop removes it.
	if _, err := cap.Execute(context.Background(), &capabilities.Call{
		Args: mustMarshal(t, map[string]any{"action": "drop", "index": "0", "cwd": dir}),
	}); err != nil {
		t.Fatalf("drop failed: %v", err)
	}
	if got := stashStatus(t, dir, "stash", "list"); got != "" {
		t.Fatalf("stash stack not empty after drop: %s", got)
	}
}

func TestGitStashCap_RejectsUnsafeIndex(t *testing.T) {
	cap := GitStash()
	_, err := cap.Execute(context.Background(), &capabilities.Call{
		Args: mustMarshal(t, map[string]any{"action": "pop", "index": "--all"}),
	})
	if err == nil || !strings.Contains(err.Error(), "git_stash:") {
		t.Fatalf("expected refusal for flag-like index, got: %v", err)
	}
}

func TestGitStashCap_RejectsUnknownAction(t *testing.T) {
	cap := GitStash()
	_, err := cap.Execute(context.Background(), &capabilities.Call{
		Args: mustMarshal(t, map[string]any{"action": "show"}),
	})
	if err == nil || !strings.Contains(err.Error(), "action") {
		t.Fatalf("expected error for unknown action, got: %v", err)
	}
}
