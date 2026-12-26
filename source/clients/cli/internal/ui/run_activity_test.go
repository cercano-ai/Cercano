package ui

import (
	"testing"
)

func TestRunCallDescription_RecognizedFamilies(t *testing.T) {
	cases := []struct {
		cmd  []string
		want string
	}{
		{[]string{"git", "status", "--porcelain"}, "Checking worktree cleanliness"},
		{[]string{"git", "rev-parse", "HEAD", "main"}, "Comparing branch pointers with main"},
		{[]string{"git", "rev-parse", "HEAD"}, "Checking current commit"},
		{[]string{"git", "rev-list", "--left-right", "HEAD...main"}, "Listing divergent commits from main"},
		{[]string{"git", "merge-base", "main", "HEAD"}, "Finding common ancestor with main"},
		{[]string{"git", "log", "--oneline"}, "Reviewing recent commit history"},
		{[]string{"go", "test", "./internal/ui/..."}, "Running Go tests"},
		{[]string{"grep", "-rn", "groupActivityPhrase", "ui"}, "Searching files for “groupActivityPhrase”"},
		{[]string{"cat", "x/banner.go"}, "Reading x/banner.go"},
		{[]string{"ls", "source/clients/cli"}, "Listing source/clients/cli"},
		{[]string{"sleep", "30"}, "Waiting"},
	}
	for _, c := range cases {
		if got := runCallDescription(c.cmd); got != c.want {
			t.Errorf("runCallDescription(%q) = %q, want %q", c.cmd, got, c.want)
		}
	}
}

// Safe fallback: unknown scripts and unrecognized shapes are never
// paraphrased — the caller keeps the exact original command line.
func TestRunCallDescription_UnknownFallsBackToEmpty(t *testing.T) {
	cases := [][]string{
		{"./deploy.sh", "--prod"},
		{"npm", "install"},
		{"curl", "https://example.com"},
		{"git", "bisect", "start"},
		{"go", "build", "./..."},
		{},
	}
	for _, cmd := range cases {
		if got := runCallDescription(cmd); got != "" {
			t.Errorf("runCallDescription(%q) = %q, want empty (no paraphrase of unknown scripts)", cmd, got)
		}
	}
}

func TestRunCmdFamily_MapsRecognizedShapes(t *testing.T) {
	cases := map[string]string{
		"git-status":    famGitState,
		"git-rev-parse": famGitState,
		"git-log":       famGitState,
		"git-add":       famEditFiles,
		"go-test":       famGoTest,
		"grep":          famSearch,
		"rg":            famSearch,
		"cat":           famRead,
		"ls":            famList,
		"sleep":         famWait,
	}
	argvFor := map[string][]string{
		"git-status":    {"git", "status"},
		"git-rev-parse": {"git", "rev-parse", "HEAD"},
		"git-log":       {"git", "log"},
		"git-add":       {"git", "add", "."},
		"go-test":       {"go", "test", "./..."},
		"grep":          {"grep", "-rn", "x", "dir"},
		"rg":            {"rg", "x"},
		"cat":           {"cat", "a.go"},
		"ls":            {"ls"},
		"sleep":         {"sleep", "30"},
	}
	for name, fam := range cases {
		cmd := argvFor[name]
		if got := runCmdFamily(cmd); got != fam {
			t.Errorf("runCmdFamily(%q) = %q, want %q", cmd, got, fam)
		}
	}
}

// A heterogeneous run has no single honest activity phrase: the collapsed
// summary keeps the numeric breakdown fallback rather than inventing one.
func TestGroupActivityPhrase_MixedOrUnknownFallsBack(t *testing.T) {
	mixed := []ToolEntry{
		{ToolName: "RunCommand", ArgsSummary: "git status --porcelain", Folded: true},
		{ToolName: "Read", ArgsSummary: "a.go", Folded: true},
	}
	if got := groupActivityPhrase(mixed); got != "" {
		t.Errorf("groupActivityPhrase(mixed) = %q, want empty (numeric breakdown fallback)", got)
	}
	unknown := []ToolEntry{
		{ToolName: "RunCommand", ArgsSummary: "./deploy.sh --prod", Folded: true},
	}
	if got := groupActivityPhrase(unknown); got != "" {
		t.Errorf("groupActivityPhrase(unknown script) = %q, want empty (no paraphrase)", got)
	}
	uniform := []ToolEntry{
		{ToolName: "RunCommand", ArgsSummary: "git status --porcelain", Folded: true},
		{ToolName: "RunCommand", ArgsSummary: "git log --oneline", Folded: true},
	}
	if got := groupActivityPhrase(uniform); got != "Checking Git branch state and history" {
		t.Errorf("groupActivityPhrase(uniform git probes) = %q, want %q", got, "Checking Git branch state and history")
	}
}

// Uniform non-run groups read as activities too: Go tests, file search,
// waits, delegation — not bare noun counts.
func TestGroupActivityPhrase_NonRunFamilies(t *testing.T) {
	goTests := []ToolEntry{{ToolName: "plan_experiment", Folded: true}, {ToolName: "plan_experiment", Folded: true}}
	if got := groupActivityPhrase(goTests); got != "Running Go tests" {
		t.Errorf("groupActivityPhrase(go tests) = %q, want %q", got, "Running Go tests")
	}
	search := []ToolEntry{{ToolName: "Grep", Folded: true}, {ToolName: "Grep", Folded: true}, {ToolName: "Grep", Folded: true}}
	if got := groupActivityPhrase(search); got != "Searching files" {
		t.Errorf("groupActivityPhrase(search) = %q, want %q", got, "Searching files")
	}
	waits := []ToolEntry{{ToolName: "task_wait", Folded: true}, {ToolName: "task_wait", Folded: true}}
	if got := groupActivityPhrase(waits); got != "Waiting on delegated tasks" {
		t.Errorf("groupActivityPhrase(waits) = %q, want %q", got, "Waiting on delegated tasks")
	}
	delegation := []ToolEntry{{ToolName: "dispatch", Folded: true}}
	if got := groupActivityPhrase(delegation); got != "Delegating work" {
		t.Errorf("groupActivityPhrase(delegation) = %q, want %q", got, "Delegating work")
	}
}
