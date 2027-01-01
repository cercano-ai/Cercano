package gitflow

import (
	"context"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"time"

	"cercano/source/server/internal/procx"
)

// managedCleanupTimeout bounds cleanup, which must run even after the
// operation that needed it was canceled.
const managedCleanupTimeout = 2 * time.Minute

// InGitProject reports whether dir belongs to a Git work tree. Only positive
// evidence yields false: Git itself says there is no repository AND no .git
// entry exists in dir or any parent. Everything else (Git missing, a damaged
// repository, an ownership refusal, a bare repository) is an error, so callers
// cannot mistake a Git failure for a project without Git.
func InGitProject(ctx context.Context, dir string) (bool, error) {
	real, err := filepath.EvalSymlinks(dir)
	if err != nil {
		return false, err
	}
	res, err := procx.Run(ctx, procx.Options{
		Args:    []string{"git", "rev-parse", "--is-inside-work-tree"},
		Dir:     real,
		Env:     append(os.Environ(), "LC_ALL=C"),
		Timeout: gitQueryTimeout,
	})
	if err != nil {
		return false, fmt.Errorf("gitflow: inspect %s: %w", dir, err)
	}
	if res.ExitCode == 0 {
		if strings.TrimSpace(string(res.Stdout)) == "true" {
			return true, nil
		}
		return false, fmt.Errorf("gitflow: %s is inside a Git repository but not a work tree", dir)
	}
	detail := strings.TrimSpace(string(res.Stderr))
	if !strings.Contains(detail, "not a git repository") {
		return false, fmt.Errorf("gitflow: inspect %s: exit status %d: %s", dir, res.ExitCode, detail)
	}
	for cur := real; ; cur = filepath.Dir(cur) {
		if _, err := os.Lstat(filepath.Join(cur, ".git")); err == nil {
			return false, fmt.Errorf("gitflow: %s has unusable Git metadata: %s", cur, detail)
		} else if !errors.Is(err, os.ErrNotExist) {
			return false, err
		}
		if cur == filepath.Dir(cur) {
			return false, nil
		}
	}
}

// WorktreePrefix returns r.Dir relative to its worktree root ("" at the root).
func (r *Repo) WorktreePrefix(ctx context.Context) (string, error) {
	out, err := r.queryStdout(ctx, "rev-parse", "--show-prefix")
	return strings.TrimSuffix(strings.TrimSuffix(out, "\n"), "/"), err
}

// IsDirAt reports whether path names a directory in commit.
func (r *Repo) IsDirAt(ctx context.Context, commit, path string) bool {
	out, err := r.queryStdout(ctx, "cat-file", "-t", commit+":"+path)
	return err == nil && strings.TrimSpace(out) == "tree"
}

// FilesMatchCommit reports whether every path is a file in commit and its
// working copy still has that content. r must be anchored at a worktree root.
func (r *Repo) FilesMatchCommit(ctx context.Context, commit string, paths []string) (bool, error) {
	for _, p := range paths {
		out, err := r.queryStdout(ctx, "cat-file", "-t", commit+":"+p)
		if err != nil {
			return false, err
		}
		if strings.TrimSpace(out) != "blob" {
			return false, nil
		}
	}
	args := append([]string{"git", "--literal-pathspecs", "diff", "--quiet", commit, "--"}, paths...)
	res, err := procx.Run(ctx, procx.Options{Args: args, Dir: r.Dir, Timeout: gitQueryTimeout})
	if err != nil {
		return false, err
	}
	if res.ExitCode > 1 {
		return false, fmt.Errorf("git diff: exit status %d: %s", res.ExitCode, strings.TrimSpace(string(res.Combined())))
	}
	return res.ExitCode == 0, nil
}

// ManagedWorktree is a branch and linked worktree created together at one
// exact commit, and removable only while still untouched.
type ManagedWorktree struct {
	Root   string // absolute folder
	Branch string
	Commit string // full object ID
}

// PlanManagedWorktree picks a free branch and sibling folder for slug without
// creating either. Creation still fails if one is taken in the meantime.
func (r *Repo) PlanManagedWorktree(ctx context.Context, commit, slug string) (ManagedWorktree, error) {
	for n := 1; n <= 99; n++ {
		name := slug
		if n > 1 {
			name = fmt.Sprintf("%s-%d", slug, n)
		}
		w := ManagedWorktree{Root: r.Dir + "-" + name, Branch: "feat/" + name, Commit: commit}
		if _, err := os.Lstat(w.Root); err == nil {
			continue
		} else if !errors.Is(err, os.ErrNotExist) {
			return ManagedWorktree{}, err
		}
		out, err := r.queryStdout(ctx, "for-each-ref", "--format=%(refname)", "refs/heads/"+w.Branch)
		if err != nil {
			return ManagedWorktree{}, err
		}
		if strings.TrimSpace(out) == "" {
			return w, nil
		}
	}
	return ManagedWorktree{}, fmt.Errorf("gitflow: no free worktree name for %q", slug)
}

// CreateManagedWorktree creates exactly w. The folder and the branch are each
// claimed with a create-only operation, so existing work is never reused. On
// failure it undoes what it created; retained is the folder when that could
// not be done without risking files, and is empty otherwise.
func (r *Repo) CreateManagedWorktree(ctx context.Context, w ManagedWorktree) (retained string, err error) {
	if err := os.Mkdir(w.Root, 0o755); err != nil {
		return "", fmt.Errorf("gitflow: claim worktree folder: %w", err)
	}
	if _, err := r.run(ctx, "update-ref", "refs/heads/"+w.Branch, w.Commit, ""); err != nil {
		if rmErr := os.Remove(w.Root); rmErr != nil {
			retained = w.Root
		}
		return retained, fmt.Errorf("gitflow: claim branch: %w", err)
	}
	if _, err = r.runFor(ctx, gitWriteTimeout, "worktree", "add", w.Root, w.Branch); err == nil {
		err = w.verify(ctx)
	}
	if err != nil {
		return r.RemoveManagedWorktree(ctx, w), fmt.Errorf("gitflow: create managed worktree: %w", err)
	}
	return "", nil
}

func (w ManagedWorktree) verify(ctx context.Context) error {
	created := &Repo{Dir: w.Root}
	head, err := created.RevParse(ctx, "HEAD")
	if err != nil {
		return err
	}
	branch, err := created.CurrentBranch(ctx)
	if err != nil {
		return err
	}
	if head != w.Commit || branch != w.Branch {
		return fmt.Errorf("new worktree is at %s on %q, want %s on %q", head, branch, w.Commit, w.Branch)
	}
	return nil
}

// RemoveManagedWorktree undoes a creation. It never forces: a folder holding
// any changed or untracked file is kept, with its branch, and returned. The
// branch is deleted only while it still points at the original commit.
func (r *Repo) RemoveManagedWorktree(ctx context.Context, w ManagedWorktree) (retained string) {
	ctx, cancel := context.WithTimeout(context.WithoutCancel(ctx), managedCleanupTimeout)
	defer cancel()
	// A failed add may have left only the empty folder, which Git does not
	// know about. os.Remove cannot delete a folder with contents.
	if _, err := r.runFor(ctx, managedCleanupTimeout, "worktree", "remove", w.Root); err != nil {
		if rmErr := os.Remove(w.Root); rmErr != nil && !errors.Is(rmErr, os.ErrNotExist) {
			return w.Root
		}
	}
	_, _ = r.run(ctx, "update-ref", "-d", "refs/heads/"+w.Branch, w.Commit)
	return ""
}
