package builtins

import (
	"errors"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"

	"cercano/source/server/internal/agenttools"
)

// The regression these tests guard: a recursive grep over a tree containing
// large data fixtures once returned the FULL raw match dump — either as an
// unbounded rows slice or, worse, embedded verbatim inside an error string
// (~127 MB observed in production), killing the calling sub-agent's context
// preflight. The parsed output must be bounded, the error quote must be
// bounded, and matches produced before a backend error must be salvaged as
// rows instead of being buried in the error.

// TestGrepFallback_MatchHeavySweepIsBounded writes a file whose matches far
// exceed the parse cap and asserts the result is bounded and announces the
// truncation.
func TestGrepFallback_MatchHeavySweepIsBounded(t *testing.T) {
	dir := t.TempDir()
	// ~24k lines x ~64 B ≈ 1.5 MB of matches — past the 1 MiB parse cap.
	var b strings.Builder
	for i := 0; i < 24000; i++ {
		b.WriteString("needle in a haystack line padded to a realistic match length\n")
	}
	if err := os.WriteFile(filepath.Join(dir, "big.txt"), []byte(b.String()), 0o644); err != nil {
		t.Fatal(err)
	}
	res, err := grepRunGrep(t.Context(), grepArgs{Pattern: "needle", Path: dir})
	if err != nil {
		t.Fatalf("match-heavy sweep must succeed, got error: %v", err)
	}
	if len(res.Rows) > agenttools.MaxRows {
		t.Fatalf("rows = %d, want <= %d (row policy)", len(res.Rows), agenttools.MaxRows)
	}
	if !res.Truncated {
		t.Error("a capped sweep must announce truncation (Truncated=true)")
	}
	if !strings.Contains(res.Note, "only the first 1 MiB was parsed") {
		t.Errorf("note must announce the parse cap, got %q", res.Note)
	}
}

// TestGrepFallback_ErrorQuoteIsBounded asserts the error path quotes only a
// bounded excerpt of the backend's stderr — never the full raw output, never
// matched file content. The old code quoted stdout, so pattern errors
// surfaced as the uninformative "grep: exit status 2: " with the reason
// missing entirely.
func TestGrepFallback_ErrorQuoteIsBounded(t *testing.T) {
	dir := grepFallbackFixture(t)
	_, err := grepRunGrep(t.Context(), grepArgs{Pattern: "foo(", Path: dir})
	if err == nil {
		t.Fatal("malformed pattern must return an error")
	}
	if len(err.Error()) > grepMaxErrBytes+256 {
		t.Fatalf("error string = %d bytes, want <= ~%d (bounded quote)", len(err.Error()), grepMaxErrBytes)
	}
	if strings.Contains(err.Error(), "alpha") {
		t.Error("error quote must not embed matched file content (the old flood path)")
	}
	if !strings.Contains(err.Error(), "exit status") {
		t.Errorf("error must name the exit status, got %q", err.Error())
	}
}

// TestGrepFallback_PartialSalvageOnBackendError forces grep to exit 2 (an
// unreadable file mid-tree) while still producing matches, and asserts the
// matches come back as a rows result with the partial error announced —
// not as an error that discards them.
func TestGrepFallback_PartialSalvageOnBackendError(t *testing.T) {
	if os.Geteuid() == 0 {
		t.Skip("running as root: chmod 000 does not block reads, cannot force a backend error")
	}
	dir := t.TempDir()
	if err := os.WriteFile(filepath.Join(dir, "match.txt"), []byte("alpha visible\n"), 0o644); err != nil {
		t.Fatal(err)
	}
	blocked := filepath.Join(dir, "blocked.txt")
	if err := os.WriteFile(blocked, []byte("alpha hidden\n"), 0o644); err != nil {
		t.Fatal(err)
	}
	if err := os.Chmod(blocked, 0o000); err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = os.Chmod(blocked, 0o644) })

	res, err := grepRunGrep(t.Context(), grepArgs{Pattern: "alpha", Path: dir})
	if err != nil {
		t.Fatalf("a backend error with matches must salvage rows, got error: %v", err)
	}
	if !strings.Contains(rowContent(res), "alpha visible") {
		t.Errorf("salvaged rows must include the readable match, got rows: %v", res.Rows)
	}
	if !strings.Contains(res.Note, "partial") {
		t.Errorf("note must announce the partial backend error, got %q", res.Note)
	}
}

// TestGrepQuoteBounded guards the error-quote helper's cap.
func TestGrepQuoteBounded(t *testing.T) {
	huge := strings.Repeat("x", grepMaxErrBytes*10)
	got := grepQuoteBounded(huge)
	if len(got) > grepMaxErrBytes+64 {
		t.Fatalf("quote = %d bytes, want <= ~%d", len(got), grepMaxErrBytes)
	}
	if !strings.Contains(got, "(truncated)") {
		t.Error("a capped quote must carry the truncation marker")
	}
	if got := grepQuoteBounded("  short  "); got != "short" {
		t.Errorf("short quotes pass through trimmed, got %q", got)
	}
}

// TestGrepBoundedStdout guards the parse cap: only the first grepMaxRawBytes
// enter row parsing, and overflow is reported.
func TestGrepBoundedStdout(t *testing.T) {
	small := []byte("short output")
	if got, over := grepBoundedStdout(small); got != string(small) || over {
		t.Fatalf("small output must pass through, got %q over=%v", got, over)
	}
	huge := strings.Repeat("y", grepMaxRawBytes+12345)
	got, over := grepBoundedStdout([]byte(huge))
	if !over {
		t.Fatal("output past the cap must report overflow")
	}
	if len(got) != grepMaxRawBytes {
		t.Fatalf("bounded output = %d bytes, want exactly the %d-byte cap", len(got), grepMaxRawBytes)
	}
}

// TestGrepStderrOf guards stderr extraction from the exec error: the backend's
// own complaint (stderr) is what error paths quote — never stdout.
func TestGrepStderrOf(t *testing.T) {
	if got := grepStderrOf(errors.New("plain error")); got != "" {
		t.Fatalf("non-ExitError must yield empty stderr, got %q", got)
	}
	// Shape a real ExitError: grep on a missing file writes its complaint to
	// stderr and cmd.Output() captures it into ExitError.Stderr.
	out, err := exec.Command("grep", "pattern", "/definitely/not/a/real/path").Output()
	_ = out
	if err == nil {
		t.Skip("could not force an ExitError")
	}
	got := grepStderrOf(err)
	if got == "" {
		t.Fatal("the backend's stderr complaint must be extracted from the exec error")
	}
	if !strings.Contains(got, "grep") {
		t.Errorf("stderr should contain grep's own complaint, got %q", got)
	}
}
