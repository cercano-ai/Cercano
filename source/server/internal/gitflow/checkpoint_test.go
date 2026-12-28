package gitflow

import (
	"context"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func writeFile(t *testing.T, r *Repo, name, content string) {
	t.Helper()
	if err := os.WriteFile(filepath.Join(r.Dir, name), []byte(content), 0o644); err != nil {
		t.Fatal(err)
	}
}

func TestCheckpointCommitsOnFeatureBranch(t *testing.T) {
	r := newTestRepo(t)
	ctx := context.Background()
	if _, err := r.run(ctx, "checkout", "-b", "feature"); err != nil {
		t.Fatal(err)
	}
	writeFile(t, r, "a.txt", "hello")
	sha, err := r.Checkpoint(ctx, "feat: add a", "Adds the a file.", "main")
	if err != nil {
		t.Fatal(err)
	}
	if sha == "" {
		t.Fatal("expected a commit sha")
	}
	msg, _ := r.run(ctx, "log", "-1", "--pretty=%B")
	if !strings.Contains(msg, "feat: add a") || !strings.Contains(msg, "Adds the a file.") {
		t.Fatalf("message not assembled: %q", msg)
	}
}

func TestCheckpointRejectsClaudeAndTrunkAndEmpty(t *testing.T) {
	r := newTestRepo(t)
	ctx := context.Background()
	writeFile(t, r, "b.txt", "x")
	// On trunk → reject.
	if _, err := r.Checkpoint(ctx, "feat: b", "", "main"); err == nil {
		t.Fatal("expected error committing on trunk")
	}
	// Move to a branch.
	if _, err := r.run(ctx, "checkout", "-b", "feature"); err != nil {
		t.Fatal(err)
	}
	// "claude" anywhere → reject (case-insensitive).
	if _, err := r.Checkpoint(ctx, "feat: b (Claude wrote this)", "", "main"); err == nil {
		t.Fatal("expected error rejecting 'claude' in subject")
	}
	// Empty subject → reject.
	if _, err := r.Checkpoint(ctx, "", "body", "main"); err == nil {
		t.Fatal("expected error on empty subject")
	}
}

func TestCheckpointAllowTrunkRequiresExplicitPaths(t *testing.T) {
	r := newTestRepo(t)
	ctx := context.Background()
	writeFile(t, r, "small.txt", "small")
	if _, err := r.CheckpointWithOptions(ctx, "fix: small", "", "main", CheckpointOptions{AllowTrunk: true}); err == nil {
		t.Fatal("expected allow_trunk without paths to fail")
	}
}

func TestCheckpointExplicitPathsCommitOnlyThoseFilesOnTrunk(t *testing.T) {
	r := newTestRepo(t)
	ctx := context.Background()
	writeFile(t, r, "intended.txt", "yes")
	writeFile(t, r, "unrelated.txt", "no")

	sha, err := r.CheckpointWithOptions(ctx, "fix: intended", "", "main", CheckpointOptions{
		AllowTrunk: true,
		Paths:      []string{"intended.txt"},
	})
	if err != nil {
		t.Fatal(err)
	}
	if sha == "" {
		t.Fatal("expected a commit sha")
	}
	committed, err := r.run(ctx, "show", "--name-only", "--pretty=format:", "HEAD")
	if err != nil {
		t.Fatal(err)
	}
	if strings.Contains(committed, "unrelated.txt") || !strings.Contains(committed, "intended.txt") {
		t.Fatalf("explicit path commit included wrong files: %q", committed)
	}
	status, err := r.run(ctx, "status", "--porcelain")
	if err != nil {
		t.Fatal(err)
	}
	if !strings.Contains(status, "?? unrelated.txt") {
		t.Fatalf("unrelated file should be left untouched, status: %q", status)
	}
}

func TestCheckpointExplicitPathsRejectAlreadyStagedUnrelatedFile(t *testing.T) {
	r := newTestRepo(t)
	ctx := context.Background()
	writeFile(t, r, "intended.txt", "yes")
	writeFile(t, r, "staged.txt", "no")
	if _, err := r.run(ctx, "add", "staged.txt"); err != nil {
		t.Fatal(err)
	}
	_, err := r.CheckpointWithOptions(ctx, "fix: intended", "", "main", CheckpointOptions{
		AllowTrunk: true,
		Paths:      []string{"intended.txt"},
	})
	if err == nil || !strings.Contains(err.Error(), "unrelated") {
		t.Fatalf("expected unrelated staged path error, got %v", err)
	}
}

func TestCheckpointPathsFromNestedWorktree(t *testing.T) {
	ctx := context.Background()
	main := newTestRepo(t)
	root := filepath.Join(t.TempDir(), "linked")
	if _, err := main.run(ctx, "worktree", "add", "-b", "feature", root); err != nil {
		t.Fatal(err)
	}
	nested := filepath.Join(root, "nested")
	for _, p := range []string{"docs/file.txt", "nested/docs/file.txt", "docs-other/file.txt"} {
		full := filepath.Join(root, p)
		if err := os.MkdirAll(filepath.Dir(full), 0o755); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(full, []byte(p), 0o644); err != nil {
			t.Fatal(err)
		}
	}
	r, err := Open(nested)
	if err != nil {
		t.Fatal(err)
	}
	head, err := main.RevParse(ctx, "HEAD")
	if err != nil {
		t.Fatal(err)
	}
	// A pre-staged sibling must block the checkpoint before the selected directory is staged.
	rootRepo := &Repo{Dir: root}
	if _, err := rootRepo.run(ctx, "add", "--", "docs-other"); err != nil {
		t.Fatal(err)
	}
	opts := CheckpointOptions{Paths: []string{"docs/"}}
	if _, err := r.CheckpointWithOptions(ctx, "docs: checkpoint", "", "main", opts); err == nil || !strings.Contains(err.Error(), "docs-other/file.txt") {
		t.Fatalf("expected staged sibling rejection, got %v", err)
	}
	if staged, err := rootRepo.run(ctx, "diff", "--cached", "--name-only"); err != nil || staged != "docs-other/file.txt" {
		t.Fatalf("staged = %q, %v", staged, err)
	}
	if _, err := rootRepo.run(ctx, "restore", "--staged", "--", "docs-other"); err != nil {
		t.Fatal(err)
	}
	if _, err := r.CheckpointWithOptions(ctx, "docs: checkpoint", "", "main", opts); err != nil {
		t.Fatal(err)
	}
	if files, err := rootRepo.run(ctx, "show", "--name-only", "--format=", "HEAD"); err != nil || files != "docs/file.txt" {
		t.Fatalf("committed files = %q, %v", files, err)
	}
	if status, err := rootRepo.run(ctx, "status", "--porcelain", "--untracked-files=all"); err != nil || status != "?? docs-other/file.txt\n?? nested/docs/file.txt" {
		t.Fatalf("remaining status = %q, %v", status, err)
	}
	if got, err := main.RevParse(ctx, "HEAD"); err != nil || got != head {
		t.Fatalf("main worktree HEAD changed: %q, %v", got, err)
	}
}

func TestCheckpointExplicitPathBoundaries(t *testing.T) {
	ctx := context.Background()
	r := newTestRepo(t)
	outside := t.TempDir()
	if err := os.WriteFile(filepath.Join(outside, "file.txt"), []byte("outside"), 0o644); err != nil {
		t.Fatal(err)
	}
	if err := os.Symlink(outside, filepath.Join(r.Dir, "link")); err != nil {
		t.Fatal(err)
	}
	for _, name := range []string{"choice[1].txt", "choice1.txt"} {
		if err := os.WriteFile(filepath.Join(r.Dir, name), []byte(name), 0o644); err != nil {
			t.Fatal(err)
		}
	}
	for _, tc := range []struct{ name, path string }{
		{"absolute", filepath.Join(r.Dir, "choice1.txt")},
		{"escape", "../choice1.txt"},
		{"whole-worktree", "."},
		{"symlink-traversal", "link/file.txt"},
		{"pathspec-magic", ":(glob)*"},
	} {
		t.Run(tc.name, func(t *testing.T) {
			if _, err := r.CheckpointWithOptions(ctx, "docs: checkpoint", "", "main", CheckpointOptions{AllowTrunk: true, Paths: []string{tc.path}}); err == nil {
				t.Fatalf("checkpoint accepted %q", tc.path)
			}
			if staged, err := r.stagedFiles(ctx); err != nil || len(staged) != 0 {
				t.Fatalf("staged = %v, %v", staged, err)
			}
		})
	}
	if _, err := r.CheckpointWithOptions(ctx, "docs: checkpoint", "", "main", CheckpointOptions{AllowTrunk: true, Paths: []string{"./choice[1].txt"}}); err != nil {
		t.Fatal(err)
	}
	if files, err := r.run(ctx, "show", "--name-only", "--format=", "HEAD"); err != nil || files != "choice[1].txt" {
		t.Fatalf("committed files = %q, %v", files, err)
	}
}
