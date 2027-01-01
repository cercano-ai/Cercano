package gitflow

import (
	"context"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"
)

func managedRepo(t *testing.T) (*Repo, string) {
	t.Helper()
	base, err := filepath.EvalSymlinks(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	t.Setenv("HOME", base)
	t.Setenv("GIT_CONFIG_GLOBAL", os.DevNull)
	t.Setenv("GIT_CONFIG_NOSYSTEM", "1")
	r := &Repo{Dir: filepath.Join(base, "repo")}
	if out, err := exec.Command("git", "init", "-b", "main", r.Dir).CombinedOutput(); err != nil {
		t.Fatalf("%v %s", err, out)
	}
	ctx := context.Background()
	if _, err := r.run(ctx, "-c", "user.name=T", "-c", "user.email=t@example.com", "commit", "--allow-empty", "-m", "base"); err != nil {
		t.Fatal(err)
	}
	head, err := r.RevParse(ctx, "HEAD")
	if err != nil {
		t.Fatal(err)
	}
	return r, head
}

func TestInGitProjectNeedsPositiveEvidence(t *testing.T) {
	r, _ := managedRepo(t)
	ctx := context.Background()
	if in, err := InGitProject(ctx, r.Dir); err != nil || !in {
		t.Fatalf("repository: %v %v", in, err)
	}
	if in, err := InGitProject(ctx, filepath.Dir(r.Dir)); err != nil || in {
		t.Fatalf("plain folder: %v %v", in, err)
	}
	if err := os.Remove(filepath.Join(r.Dir, ".git", "HEAD")); err != nil {
		t.Fatal(err)
	}
	if _, err := InGitProject(ctx, r.Dir); err == nil {
		t.Fatal("damaged repository reported as a plain folder")
	}
	t.Setenv("PATH", t.TempDir())
	if _, err := InGitProject(ctx, filepath.Dir(r.Dir)); err == nil {
		t.Fatal("missing Git reported as a plain folder")
	}
}

func TestManagedWorktreeLifecycle(t *testing.T) {
	r, head := managedRepo(t)
	ctx := context.Background()
	w, err := r.PlanManagedWorktree(ctx, head, "x")
	if err != nil {
		t.Fatal(err)
	}
	if kept, err := r.CreateManagedWorktree(ctx, w); err != nil || kept != "" {
		t.Fatalf("%q %v", kept, err)
	}
	next, err := r.PlanManagedWorktree(ctx, head, "x")
	if err != nil || next.Branch != "feat/x-2" || next.Root == w.Root {
		t.Fatalf("%+v %v", next, err)
	}
	if err := os.WriteFile(filepath.Join(w.Root, "work"), nil, 0o644); err != nil {
		t.Fatal(err)
	}
	if kept := r.RemoveManagedWorktree(ctx, w); kept != w.Root {
		t.Fatalf("folder with work was not kept: %q", kept)
	}
	if _, err := os.Stat(filepath.Join(w.Root, "work")); err != nil {
		t.Fatal(err)
	}
	if err := os.Remove(filepath.Join(w.Root, "work")); err != nil {
		t.Fatal(err)
	}
	if kept := r.RemoveManagedWorktree(ctx, w); kept != "" {
		t.Fatalf("kept %q", kept)
	}
	if again, err := r.PlanManagedWorktree(ctx, head, "x"); err != nil || again != w {
		t.Fatalf("not fully removed: %+v %v", again, err)
	}
}

func TestCreateManagedWorktreeNeverReusesABranch(t *testing.T) {
	r, head := managedRepo(t)
	ctx := context.Background()
	w := ManagedWorktree{Root: r.Dir + "-x", Branch: "feat/x", Commit: head}
	if _, err := r.run(ctx, "branch", w.Branch); err != nil {
		t.Fatal(err)
	}
	if kept, err := r.CreateManagedWorktree(ctx, w); err == nil || kept != "" {
		t.Fatalf("%q %v", kept, err)
	}
	if _, err := os.Stat(w.Root); !os.IsNotExist(err) {
		t.Fatal("folder left behind")
	}
	if out, _ := r.run(ctx, "branch", "--list", w.Branch); !strings.Contains(out, w.Branch) {
		t.Fatal("existing branch deleted")
	}
}
