package taskrun

import (
	"bufio"
	"context"
	"errors"
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"regexp"
	"strings"
	"time"

	"cercano/source/server/internal/filelock"
	"cercano/source/server/internal/procx"
)

// A repository ref pins the newest requested commit across linked worktrees.
// Admission and execution use separate locks: landing never waits for a suite.
const latestLanding = "refs/cercano/local-land/latest"

var commitID = regexp.MustCompile(`^([0-9a-f]{40}|[0-9a-f]{64})$`)

type landing struct{ common, sha string }

func gitOutput(ctx context.Context, args ...string) (string, error) {
	out, err := exec.CommandContext(ctx, "git", args...).CombinedOutput()
	if err != nil {
		return "", fmt.Errorf("git %s: %w: %s", strings.Join(args, " "), err, out)
	}
	return strings.TrimSpace(string(out)), nil
}
func registerLanding(ctx context.Context, repo, sha string) (landing, error) {
	if !commitID.MatchString(sha) {
		return landing{}, errors.New("full commit ID required")
	}
	common, err := gitOutput(ctx, "-C", repo, "rev-parse", "--path-format=absolute", "--git-common-dir")
	l := landing{common, sha}
	if err != nil {
		return l, err
	}
	release, err := filelock.Lock(ctx, l.path("admission.lock"))
	if err != nil {
		return l, err
	}
	defer release()
	prev, err := l.git(ctx, "rev-parse", "--verify", latestLanding)
	if err == nil && prev != sha {
		_, err = l.git(ctx, "merge-base", "--is-ancestor", sha, prev)
		if err == nil {
			return l, nil
		}
		var exit *exec.ExitError
		if !errors.As(err, &exit) || exit.ExitCode() != 1 {
			return l, err
		}
	}
	_, err = l.git(ctx, "update-ref", latestLanding, sha)
	return l, err
}
func (l landing) path(name string) string { return filepath.Join(l.common, "local-land", name) }
func (l landing) git(ctx context.Context, args ...string) (string, error) {
	return gitOutput(ctx, append([]string{"--git-dir", l.common}, args...)...)
}
func (l landing) run(ctx context.Context) (string, error) {
	release, err := filelock.Lock(ctx, l.path("suite.lock"))
	if err != nil {
		return "", err
	}
	defer release()
	current, err := l.git(ctx, "rev-parse", latestLanding)
	if err != nil {
		return "", err
	}
	if current != l.sha {
		return "Superseded by " + current, nil
	}
	return l.verify(ctx)
}
func (l landing) verify(ctx context.Context) (string, error) {
	log, err := os.CreateTemp(l.path(""), l.sha+"-*.log")
	if err != nil {
		return "", err
	}
	defer log.Close()
	failure := func(err error) (string, error) {
		fmt.Fprintln(log, err)
		return "", &suiteFailure{l.sha, failureLine(log, err), log.Name()}
	}
	tmp, err := os.MkdirTemp("", "cercano-suite-")
	if err != nil {
		return failure(err)
	}
	defer os.RemoveAll(tmp)
	dir := filepath.Join(tmp, "checkout")
	if _, err = l.git(ctx, "worktree", "add", "--detach", dir, l.sha); err != nil {
		return failure(err)
	}
	defer func() {
		cleanup, cancel := context.WithTimeout(context.Background(), time.Minute)
		defer cancel()
		_, _ = l.git(cleanup, "worktree", "remove", "--force", dir)
	}()
	py, err := exec.LookPath("python3")
	if err != nil {
		py, err = exec.LookPath("python")
	}
	if err != nil {
		return failure(err)
	}
	res, err := procx.Run(ctx, procx.Options{Args: []string{py, "scripts/local-land.py"}, Dir: dir, Timeout: procx.NoTimeout, OutputFile: log})
	if err != nil {
		return failure(err)
	}
	if res.ExitCode != 0 {
		return failure(fmt.Errorf("scripts/local-land.py: exit status %d", res.ExitCode))
	}
	return "Passed at " + l.sha + "; log: " + log.Name(), nil
}
func failureLine(log *os.File, fallback error) string {
	_, _ = log.Seek(0, 0)
	s := bufio.NewScanner(log)
	s.Buffer(make([]byte, 4096), 1024*1024)
	detail := fallback.Error()
	for s.Scan() {
		line := strings.TrimSpace(s.Text())
		if strings.HasPrefix(line, "--- FAIL:") {
			return line
		}
		if strings.HasPrefix(line, "FAIL\t") || strings.HasPrefix(line, "FAIL ") {
			detail = line
		}
	}
	return detail
}

// Setup can fail before the verification command creates its normal log.
type suiteFailure struct{ sha, detail, log string }

func (f *suiteFailure) Error() string {
	return fmt.Sprintf("Full suite failed at %s: %s; log: %s", f.sha, f.detail, f.log)
}

func (l landing) setupFailure(sha string, cause error) error {
	dir := ""
	if l.common != "" {
		dir = l.path("")
	}
	log, err := os.CreateTemp(dir, "suite-setup-*.log")
	if err != nil && dir != "" {
		log, err = os.CreateTemp("", "suite-setup-*.log")
	}
	path := ""
	if err != nil {
		path = "unavailable: " + err.Error()
	} else {
		fmt.Fprintln(log, cause)
		log.Close()
		path = log.Name()
	}
	return &suiteFailure{sha, "scripts/local-land.py setup: " + cause.Error(), path}
}
