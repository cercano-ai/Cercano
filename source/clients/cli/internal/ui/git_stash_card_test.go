package ui

import (
	"strings"
	"testing"
)

// The wrapped bash -lc stash shape that produced the raw approval card:
// cmd=["bash","-lc","cd <dir> && git stash push -m '<msg>'"].
func TestGitStashCommand_UnwrapsBashShell(t *testing.T) {
	p := &pendingToolCall{
		Name: "RunCommand",
		Args: `{"cmd":["bash","-lc","cd /Users/bryancostanich/git_repos/cercano-ai/Cercano && git stash push -m 'temporary: routing-fix test during callout landing'"]}`,
	}
	want := "git stash push -m 'temporary: routing-fix test during callout landing'"
	if got := gitStashCommand(p); got != want {
		t.Fatalf("got %q, want %q", got, want)
	}
	command, dir := stashCommandAndDir(p)
	if command != want {
		t.Fatalf("command got %q, want %q", command, want)
	}
	if dir != "/Users/bryancostanich/git_repos/cercano-ai/Cercano" {
		t.Fatalf("dir got %q", dir)
	}
}

func TestGitStashCommand_UnwrapsBareBashC(t *testing.T) {
	p := &pendingToolCall{
		Name: "Bash",
		Args: `{"cmd":["bash","-c","git stash list"]}`,
	}
	if got := gitStashCommand(p); got != "git stash list" {
		t.Fatalf("got %q", got)
	}
	if _, dir := stashCommandAndDir(p); dir != "" {
		t.Fatalf("dir should be empty, got %q", dir)
	}
}

func TestGitStashCommand_DirectArgvUnchanged(t *testing.T) {
	p := &pendingToolCall{
		Name: "RunCommand",
		Args: `{"cmd":["git","stash","push","-m","msg"]}`,
	}
	if got := gitStashCommand(p); got != "git stash push -m msg" {
		t.Fatalf("got %q", got)
	}
}

// Compound or incidental shell text must never be inferred as stash intent.
func TestGitStashCommand_RefusesCompoundShell(t *testing.T) {
	cases := []string{
		`git stash push -m x && git status`,    // second command
		`git stash push -m x; git status`,      // sequence
		`git stash push -m "$(rm -rf /tmp/x)"`, // substitution
		`echo git stash; git stash push`,       // stash not first
		`git stash push -m 'unterminated`,      // broken quoting
		`git status && git stash push`,         // wrong first command
	}
	for _, script := range cases {
		p := &pendingToolCall{
			Name: "RunCommand",
			Args: `{"cmd":["bash","-lc","` + strings.ReplaceAll(script, `"`, `'`) + `"]}`,
		}
		if got := gitStashCommand(p); got != "" {
			t.Fatalf("compound script %q misdetected as stash: %q", script, got)
		}
	}
}

func TestGitStashCommand_RefusesNonStashTools(t *testing.T) {
	p := &pendingToolCall{
		Name: "Write",
		Args: `{"cmd":["git","stash"]}`,
	}
	if got := gitStashCommand(p); got != "" {
		t.Fatalf("non-shell tool matched: %q", got)
	}
}

// The generic RunCommand card now shows the readable command instead of a
// truncated bracket dump.
func TestToolSpecificConfirmSummary_RunCommandReadable(t *testing.T) {
	p := &pendingToolCall{
		Name: "RunCommand",
		Args: `{"cmd":["bash","-lc","go test ./internal/ui"]}`,
	}
	want := "bash -lc 'go test ./internal/ui'"
	if got := toolSpecificConfirmSummary(p); got != want {
		t.Fatalf("got %q, want %q", got, want)
	}

	// Long commands stay on one line and cap at 120 chars like before.
	long := strings.Repeat("x", 300)
	p2 := &pendingToolCall{
		Name: "run_command",
		Args: `{"cmd":["bash","-lc","` + long + `"]}`,
	}
	got := toolSpecificConfirmSummary(p2)
	if runes := len([]rune(got)); runes > 121 || !strings.HasSuffix(got, "…") {
		t.Fatalf("long command not capped: %d runes, tail %q", runes, got[len(got)-len("…"):])
	}
}

func TestToolSpecificConfirmSummary_GitStash(t *testing.T) {
	p := &pendingToolCall{
		Name: "git_stash",
		Args: `{"action":"push","message":"temporary: stash during landing"}`,
	}
	want := "push changes onto the stash stack: temporary: stash during landing"
	if got := toolSpecificConfirmSummary(p); got != want {
		t.Fatalf("got %q, want %q", got, want)
	}

	p2 := &pendingToolCall{
		Name: "git_stash",
		Args: `{"action":"pop","index":2}`,
	}
	if got := toolSpecificConfirmSummary(p2); got != "pop a stash entry stash@{2}" {
		t.Fatalf("got %q", got)
	}

	p3 := &pendingToolCall{
		Name: "git_stash",
		Args: `{"action":"list"}`,
	}
	if got := toolSpecificConfirmSummary(p3); got != "list stash entries" {
		t.Fatalf("got %q", got)
	}
}

func TestSplitShellWords(t *testing.T) {
	words, ok := splitShellWords(`git stash push -m 'a b' "c d" e\ f`)
	if !ok {
		t.Fatal("expected ok")
	}
	want := []string{"git", "stash", "push", "-m", "a b", "c d", "e f"}
	if len(words) != len(want) {
		t.Fatalf("got %v, want %v", words, want)
	}
	for i := range want {
		if words[i] != want[i] {
			t.Fatalf("word %d: got %q, want %q", i, words[i], want[i])
		}
	}
	if _, ok := splitShellWords("git stash push -m 'unterminated"); ok {
		t.Fatal("unterminated quote should fail")
	}
}
