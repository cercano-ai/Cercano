package taskrun

import (
	"bufio"
	"context"
	"errors"
	"fmt"
	"net/url"
	"os"
	"os/exec"
	"path/filepath"
	"regexp"
	"strings"
	"time"
	"unicode"

	"cercano/source/server/internal/filelock"
	"cercano/source/server/internal/procx"
)

// A repository ref pins the newest requested commit across linked worktrees.
// Admission and execution use separate locks: landing never waits for a suite.
const latestLanding = "refs/cercano/local-land/latest"

var commitID = regexp.MustCompile(`^([0-9a-f]{40}|[0-9a-f]{64})$`)

type landing struct{ common, sha, trunk, project string }

func gitOutput(ctx context.Context, args ...string) (string, error) {
	out, err := exec.CommandContext(ctx, "git", args...).CombinedOutput()
	if err != nil {
		return "", fmt.Errorf("git %s: %w: %s", strings.Join(args, " "), err, out)
	}
	return strings.TrimSpace(string(out)), nil
}
func registerLanding(ctx context.Context, repo, sha, trunk string) (landing, error) {
	l := landing{sha: sha, trunk: trunk, project: filepath.Base(filepath.Clean(repo))}
	if !commitID.MatchString(sha) {
		return l, errors.New("full commit ID required")
	}
	common, err := gitOutput(ctx, "-C", repo, "rev-parse", "--path-format=absolute", "--git-common-dir")
	if err != nil {
		return l, err
	}
	l.common = common
	// The common directory identifies the repository even from a feature worktree.
	if filepath.Base(common) == ".git" {
		l.project = filepath.Base(filepath.Dir(common))
	} else {
		l.project = strings.TrimSuffix(filepath.Base(common), ".git")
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
		return "", l.setupFailure("Could not acquire the verification lock", err)
	}
	defer release()
	current, err := l.git(ctx, "rev-parse", latestLanding)
	if err != nil {
		return "", l.setupFailure("Could not resolve the registered landing", err)
	}
	if current != l.sha {
		return "Superseded by " + current, nil
	}
	return l.verify(ctx)
}
func (l landing) verify(ctx context.Context) (string, error) {
	log, err := os.CreateTemp(l.path(""), l.sha+"-*.log")
	if err != nil {
		return "", l.setupFailure("Could not create the verification log", err)
	}
	defer log.Close()
	setup := func(detail string, err error) (string, error) {
		fmt.Fprintln(log, err)
		return "", &suiteFailure{landing: l, outcome: suiteSetup, detail: detail, log: log.Name()}
	}
	tmp, err := os.MkdirTemp("", "cercano-suite-")
	if err != nil {
		return setup("Could not create a temporary directory", err)
	}
	defer os.RemoveAll(tmp)
	dir := filepath.Join(tmp, "checkout")
	if _, err = l.git(ctx, "worktree", "add", "--detach", dir, l.sha); err != nil {
		return setup("Could not check out the landed commit", err)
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
		return setup("Python was not found on PATH", err)
	}
	if _, err := os.Stat(filepath.Join(dir, "scripts", "local-land.py")); err != nil {
		return setup("Could not access scripts/local-land.py", err)
	}
	res, err := procx.Run(ctx, procx.Options{Args: []string{py, "scripts/local-land.py"}, Dir: dir, Timeout: procx.NoTimeout, OutputFile: log})
	if err != nil {
		if res.Canceled || res.TimedOut {
			fmt.Fprintln(log, err)
			return "", &suiteFailure{landing: l, detail: "Verification was interrupted", log: log.Name()}
		}
		return setup("Could not run scripts/local-land.py", err)
	}
	if res.ExitCode != 0 {
		detail := fmt.Sprintf("Verification command exited with status %d", res.ExitCode)
		fmt.Fprintln(log, detail)
		outcome, detail := suiteDiagnostic(log, detail)
		return "", &suiteFailure{landing: l, outcome: outcome, detail: detail, log: log.Name()}
	}
	return "Passed at " + l.sha + "; log: " + log.Name(), nil
}

type suiteOutcome string

const (
	suiteFailed  suiteOutcome = "Full suite failed"
	suiteSetup   suiteOutcome = "Full suite failed during setup"
	suiteNoTests suiteOutcome = "Full suite did not complete: no tests found"
)

func suiteDiagnostic(log *os.File, fallback string) (suiteOutcome, string) {
	_, _ = log.Seek(0, 0)
	s := bufio.NewScanner(log)
	s.Buffer(make([]byte, 4096), 1024*1024)
	for s.Scan() {
		line := strings.TrimSpace(s.Text())
		switch {
		case strings.HasPrefix(line, "--- FAIL: "):
			return suiteFailed, strings.TrimPrefix(line, "--- FAIL: ")
		case strings.HasPrefix(line, "No Go packages discovered in "):
			return suiteNoTests, line
		case strings.HasPrefix(line, "Missing required race packages:"):
			return suiteSetup, "Required race-test packages are missing"
		case strings.HasPrefix(line, "Suite setup: "):
			return suiteSetup, strings.TrimPrefix(line, "Suite setup: ")
		case strings.HasPrefix(line, "FAIL\t") || strings.HasPrefix(line, "FAIL "):
			fallback = line
		case strings.HasPrefix(line, "Suite check: "):
			if !strings.HasPrefix(fallback, "FAIL") {
				fallback = strings.TrimPrefix(line, "Suite check: ")
			}
		}
	}
	return suiteFailed, fallback
}

// The same Markdown is stored as both the task error and the durable chat turn.
// Use the transcript's normal link rendering and keep a host path for fallback.
type suiteFailure struct {
	landing
	outcome     suiteOutcome
	detail, log string
}

func (f *suiteFailure) Error() string {
	target := "trunk" // Older callers may not send the branch. Never guess its name.
	if f.trunk != "" {
		target = noticeText(f.trunk, 0)
	}
	outcome := f.outcome
	if outcome == "" {
		outcome = suiteFailed
	}
	heading := fmt.Sprintf("**Change landed on %s; %s.**", target, outcome)
	body := fmt.Sprintf("%s (%s): %s", noticeText(f.project, 80), noticeText(f.sha[:min(8, len(f.sha))], 8), noticeText(f.detail, 140))
	if f.log == "" {
		return heading + "\n\n" + body + "\n\nTest log unavailable."
	}
	path := filepath.ToSlash(f.log)
	if !strings.HasPrefix(path, "/") {
		path = "/" + path // Windows drive letters also need a leading slash in file URLs.
	}
	link := (&url.URL{Scheme: "file", Path: path}).String()
	return heading + "\n\n" + body + "\n\n[View test log](<" + link + ">)\n\nHost log: " + escapeNoticeMarkdown(strings.Map(func(r rune) rune {
		if unicode.IsControl(r) {
			return '�'
		}
		return r
	}, f.log))
}

func noticeText(s string, limit int) string {
	s = strings.Join(strings.FieldsFunc(s, func(r rune) bool { return unicode.IsSpace(r) || unicode.IsControl(r) }), " ")
	if chars := []rune(s); limit > 0 && len(chars) > limit {
		s = string(chars[:limit-1]) + "…"
	}
	return escapeNoticeMarkdown(s)
}

var noticeMarkdownEscaper = strings.NewReplacer("\\", "\\\\", "`", "\\`", "*", "\\*", "_", "\\_", "[", "\\[", "]", "\\]", "<", "\\<", ">", "\\>", "~", "\\~", "&", "\\&")

func escapeNoticeMarkdown(s string) string { return noticeMarkdownEscaper.Replace(s) }

// Setup can fail before the verification command creates its normal log.
func (l landing) setupFailure(detail string, cause error) error {
	dir := ""
	if l.common != "" {
		dir = l.path("")
	}
	log, err := os.CreateTemp(dir, "suite-setup-*.log")
	if err != nil && dir != "" {
		log, err = os.CreateTemp("", "suite-setup-*.log")
	}
	path := ""
	if err == nil {
		fmt.Fprintln(log, cause)
		log.Close()
		path = log.Name()
	}
	return &suiteFailure{landing: l, outcome: suiteSetup, detail: detail, log: path}
}
