package builtins

import (
	"bufio"
	"context"
	"errors"
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strconv"
	"strings"

	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/capabilities"
)

// grepCap searches across a directory for a pattern. Prefers ripgrep (rg)
// for speed; falls back to POSIX grep -REn (extended regex — the portable
// common subset both backends share). Output is structured rows of
// {path, line, content} — the model gets parsed matches rather than the
// raw stdout of either backend.
type grepCap struct{}

// Grep constructs the grep capability.
func Grep() capabilities.Capability { return grepCap{} }

func (grepCap) Name() string            { return "grep" }
func (grepCap) Tier() capabilities.Tier { return capabilities.TierR }
func (grepCap) Surfaces() capabilities.Surface {
	return capabilities.SurfaceAgent | capabilities.SurfaceMCP
}
func (grepCap) Description() string {
	return "Search files under a directory for a pattern. Returns rows of {path, line, content}. Prefers ripgrep when present; falls back to grep. Args: {pattern: string, path?: string, case_insensitive?: bool, glob?: string}."
}
func (grepCap) Schema() capabilities.Schema {
	return capabilities.Schema(`{
	"type": "object",
	"additionalProperties": false,
	"required": [
		"pattern"
	],
	"properties": {
		"pattern": {
			"type": "string",
			"description": "Regex pattern in the portable common subset supported by both ripgrep and grep -E: literals, character classes, alternation (|), grouping (()), and repetition (* + ? {m,n}). Escaped metacharacters stay literal. Avoid backreferences and look-around — they are not portable across the two backends."
		},
		"path": {
			"type": "string",
			"description": "Directory or file to search. Defaults to cwd."
		},
		"case_insensitive": {
			"type": "boolean",
			"default": false
		},
		"glob": {
			"type": "string",
			"description": "Glob filter (rg --glob, grep --include). Optional."
		}
	}
}`)
}

type grepArgs struct {
	Pattern         string `json:"pattern"`
	Path            string `json:"path"`
	CaseInsensitive bool   `json:"case_insensitive"`
	Glob            string `json:"glob"`
}

// grepMaxRawBytes bounds how much backend stdout is parsed into rows. A
// recursive grep over a tree containing large data fixtures can emit hundreds
// of MB of matches in a single call (observed production failure: ~127 MB
// from a pattern that matched inside big conversation-dump fixtures). The
// shared row policy keeps at most 200 rows x 2 KiB anyway, so 1 MiB of raw
// matches is far more than a result can carry; overflow is announced in Note
// so the model can narrow the search (path, glob) instead of paging.
const grepMaxRawBytes = 1 << 20

// grepMaxErrBytes bounds how much raw backend text may be quoted inside an
// error string. Error strings bypass the rows/text result constructors, so an
// unbounded quote re-introduces exactly the flood those caps exist to prevent.
const grepMaxErrBytes = 2048

// rgBinaryName is the ripgrep executable name on the host platform.
func rgBinaryName() string {
	if runtime.GOOS == "windows" {
		return "rg.exe"
	}
	return "rg"
}

// rgExecutable resolves the ripgrep binary the Grep capability will run:
// a vendored copy placed beside the Cercano server binary first (fetch via
// `make rg` / scripts/fetch-rg.sh — the pinned release the build was tested
// against), then any ripgrep on PATH. Empty string means absent: the caller
// falls back to POSIX grep. A non-executable or missing candidate is skipped,
// never an error — the grep fallback keeps Grep functional either way.
func rgExecutable() string {
	name := rgBinaryName()
	if exe, err := os.Executable(); err == nil {
		candidate := filepath.Join(filepath.Dir(exe), name)
		if info, err := os.Stat(candidate); err == nil && !info.IsDir() && info.Mode()&0o111 != 0 {
			return candidate
		}
	}
	if path, err := exec.LookPath(name); err == nil {
		return path
	}
	return ""
}

func (grepCap) Execute(ctx context.Context, call *capabilities.Call) (*capabilities.Result, error) {
	var a grepArgs
	if err := decodeDeclaredArguments(call.Args, grepCap{}, &a); err != nil {
		return nil, err
	}
	if a.Pattern == "" {
		return nil, errors.New("grep: pattern is required")
	}
	if a.Path == "" {
		a.Path = "."
	}
	a.Path = resolvePath(call.WorkDir, a.Path)

	if rg := rgExecutable(); rg != "" {
		return grepRunRipgrep(ctx, a, rg)
	}
	return grepRunGrep(ctx, a)
}

// grepBoundedStdout returns at most grepMaxRawBytes of raw backend output for
// parsing, plus whether more existed. The full output is captured first (a
// discarding writer as cmd.Stdout silently SIGPIPEs the backend on some
// platforms — the pipe drains, the write end reports EPIPE nondeterministically
// — so the backend is always drained to completion and only the parsed
// prefix is bounded).
func grepBoundedStdout(out []byte) (string, bool) {
	if len(out) <= grepMaxRawBytes {
		return string(out), false
	}
	return string(out[:grepMaxRawBytes]), true
}

// grepStderrOf extracts the backend's own complaint from the exec error.
// cmd.Output() captures stderr into ExitError.Stderr when Stderr is nil, so
// the reason for a bad exit (grep writes pattern errors to stderr, not
// stdout) survives. The old code quoted stdout and produced errors like
// "grep: exit status 2: " with the reason missing entirely.
func grepStderrOf(err error) string {
	var ee *exec.ExitError
	if errors.As(err, &ee) {
		return string(ee.Stderr)
	}
	return ""
}

// grepQuoteBounded quotes raw backend text inside an error message, capped at
// grepMaxErrBytes so the error string stays a diagnostic, not a flood.
func grepQuoteBounded(s string) string {
	s = strings.TrimSpace(s)
	if len(s) <= grepMaxErrBytes {
		return s
	}
	return agenttools.TruncateUTF8(s, grepMaxErrBytes) + "… (truncated)"
}

// grepRowsResult builds the shared rows result for both backends, with the
// backend provenance note and an explicit overflow announcement when the raw
// output exceeded the parse cap.
func grepRowsResult(backend string, rows []map[string]any, overflow bool) *capabilities.Result {
	r := capabilities.NewRowsResult(rows)
	r.Detail = countLabel(len(rows), "match", "matches")
	if r.Note == "" {
		r.Note = backend
	} else {
		r.Note += "; " + backend
	}
	if overflow {
		r.Truncated = true
		r.Note += "; raw output over 1 MiB — only the first 1 MiB was parsed; narrow the search (path, glob) to see more matches"
	}
	return r
}

func grepRunRipgrep(ctx context.Context, a grepArgs, rg string) (*capabilities.Result, error) {
	args := []string{"--vimgrep", "--no-heading", "--color", "never"}
	if a.CaseInsensitive {
		args = append(args, "-i")
	}
	if a.Glob != "" {
		args = append(args, "--glob", a.Glob)
	}
	args = append(args, "--", a.Pattern, a.Path)

	out, runErr := exec.CommandContext(ctx, rg, args...).Output()
	raw, overflow := grepBoundedStdout(out)
	rows := grepParseVimgrep(raw)
	if runErr != nil {
		// rg returns exit code 1 when there are zero matches. That's not an
		// error condition for our purposes — treat as empty result.
		var ee *exec.ExitError
		if errors.As(runErr, &ee) && ee.ExitCode() == 1 {
			res := capabilities.NewRowsResult(nil)
			res.Detail = "0 matches"
			return res, nil
		}
		// Other non-zero exits can still have produced matches (an unreadable
		// file mid-tree). Rows beat discarding them; the bounded quote keeps
		// the backend complaint visible.
		if len(rows) > 0 {
			r := grepRowsResult("via rg", rows, overflow)
			r.Note += "; partial: " + grepQuoteBounded(grepStderrOf(runErr))
			return r, nil
		}
		return nil, fmt.Errorf("grep (rg): %w: %s", runErr, grepQuoteBounded(grepStderrOf(runErr)))
	}
	return grepRowsResult("via rg", rows, overflow), nil
}

func grepRunGrep(ctx context.Context, a grepArgs) (*capabilities.Result, error) {
	// -E selects POSIX extended regex so the fallback speaks the same portable
	// common subset the rg backend (and the schema docs) promise: alternation,
	// grouping, and repetition instead of basic-regex literals. Without it a
	// pattern like "alpha|beta" silently matches nothing under grep.
	args := []string{"-R", "-I", "-n", "-H", "-E"}
	if a.CaseInsensitive {
		args = append(args, "-i")
	}
	if a.Glob != "" {
		args = append(args, "--include", a.Glob)
	}
	args = append(args, "-e", a.Pattern, a.Path)

	out, runErr := exec.CommandContext(ctx, "grep", args...).Output()
	raw, overflow := grepBoundedStdout(out)
	rows := grepParseGrepNH(raw)
	if runErr != nil {
		var ee *exec.ExitError
		if errors.As(runErr, &ee) && ee.ExitCode() == 1 {
			res := capabilities.NewRowsResult(nil)
			res.Detail = "0 matches"
			return res, nil
		}
		// Exit 2+ means "an error occurred" (unreadable file, bad pattern) but
		// matches may still have been printed. Salvage them as rows rather
		// than burying them in an error, and quote only a bounded excerpt.
		if len(rows) > 0 {
			r := grepRowsResult("via grep (rg not found)", rows, overflow)
			r.Note += "; partial: " + grepQuoteBounded(grepStderrOf(runErr))
			return r, nil
		}
		return nil, fmt.Errorf("grep: %w: %s", runErr, grepQuoteBounded(grepStderrOf(runErr)))
	}
	return grepRowsResult("via grep (rg not found)", rows, overflow), nil
}

// grepParseVimgrep parses rg --vimgrep output: path:line:col:content.
func grepParseVimgrep(text string) []map[string]any {
	var rows []map[string]any
	scanner := bufio.NewScanner(strings.NewReader(text))
	scanner.Buffer(make([]byte, 64*1024), 1024*1024)
	for scanner.Scan() {
		line := scanner.Text()
		// path:line:col:content
		parts := strings.SplitN(line, ":", 4)
		if len(parts) < 4 {
			continue
		}
		row := map[string]any{
			"path":    parts[0],
			"content": parts[3],
		}
		if n, err := strconv.Atoi(parts[1]); err == nil {
			row["line"] = n
		}
		if n, err := strconv.Atoi(parts[2]); err == nil {
			row["col"] = n
		}
		rows = append(rows, row)
	}
	return rows
}

// grepParseGrepNH parses grep -nH output: path:line:content.
func grepParseGrepNH(text string) []map[string]any {
	var rows []map[string]any
	scanner := bufio.NewScanner(strings.NewReader(text))
	scanner.Buffer(make([]byte, 64*1024), 1024*1024)
	for scanner.Scan() {
		line := scanner.Text()
		parts := strings.SplitN(line, ":", 3)
		if len(parts) < 3 {
			continue
		}
		row := map[string]any{
			"path":    parts[0],
			"content": parts[2],
		}
		if n, err := strconv.Atoi(parts[1]); err == nil {
			row["line"] = n
		}
		rows = append(rows, row)
	}
	return rows
}
