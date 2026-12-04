// Package desktop is the practical computer-use adapter: one long-lived,
// session-scoped connection to the pinned Cua driver, exposed as a small set
// of Cercano-neutral actions.
//
// Callers never see Cua tool names, argument shapes or element-token syntax:
// they observe a window, get numbered rows, and act on a row number. The
// adapter keeps the latest snapshot per window and translates.
//
// Scope (deliberately, per the 2026-12-03 plan): no local auth, no broker
// process, no grants. Approval of individual actions is the caller's job
// (Cercano's agent loop asks before every non-read action). macOS only.
package desktop

import (
	"context"
	"encoding/base64"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"regexp"
	"sort"
	"strconv"
	"strings"
	"sync"
	"syscall"
	"time"

	"github.com/modelcontextprotocol/go-sdk/mcp"
)

// PinnedDriverVersion must match release/cua/cua-driver.lock.json.
const PinnedDriverVersion = "0.73.0"

// driverEnv disables the driver's own telemetry and update checks.
var driverEnv = []string{
	"CUA_DRIVER_RS_TELEMETRY_ENABLED=false",
	"DO_NOT_TRACK=1",
	"CUA_DRIVER_RS_UPDATE_CHECK=false",
}

const sessionLabel = "cercano"

// DefaultImageMaxDimension caps the screenshot's long edge. Click coordinates
// are in the pixel space of the returned screenshot.
const DefaultImageMaxDimension = 1280

// ResolveDriver finds the pinned driver: $CERCANO_CUA_DRIVER, then the
// pilot's install location (~/.cercano-pilot/deps/cua-driver/<version>).
func ResolveDriver() (string, error) {
	if p := os.Getenv("CERCANO_CUA_DRIVER"); p != "" {
		return p, nil
	}
	home, err := os.UserHomeDir()
	if err != nil {
		return "", err
	}
	p := filepath.Join(home, ".cercano-pilot", "deps", "cua-driver", PinnedDriverVersion, "cua-driver")
	if _, err := os.Stat(p); err != nil {
		return "", fmt.Errorf("computer use: pinned cua-driver %s not installed (run source/computeruse/pilot/pilot.sh fetch, or set CERCANO_CUA_DRIVER)", PinnedDriverVersion)
	}
	return p, nil
}

// Result is what one action produced. Text is the driver's human-readable
// summary (including refusals, which are not Go errors: they tell the model
// what to do next). Image is a PNG when the action observed a window.
type Result struct {
	Text      string
	Image     []byte
	ImageType string // "image/png" or "image/jpeg" when Image is set
	Refused   bool
	Snapshot  string // observation only
}

// Session owns a private driver daemon and one MCP connection to it.
// It is safe for concurrent use; calls are serialized.
type Session struct {
	driver string

	mu        sync.Mutex
	runDir    string
	daemon    *exec.Cmd
	lifetime  io.WriteCloser
	conn      *mcp.ClientSession
	snapshots map[[2]int64]string // (pid, window) -> latest snapshot id
	frames    map[[2]int64][2]int // (pid, window) -> latest screenshot size in pixels
	allowed   map[string]bool     // lower-case app names; nil = any app

	// callHook replaces the driver in unit tests.
	callHook func(tool string, args map[string]any) (*mcp.CallToolResult, error)
}

// RestrictToApps limits observation and every action to processes of the
// named apps (e.g. "Calculator", "TextEdit"); launch_app is limited the same
// way. This is a hard boundary enforced here, whatever the model asks.
// Listing apps/windows stays available so the model can find its targets.
func (s *Session) RestrictToApps(names []string) {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.allowed = nil
	for _, n := range names {
		if n = strings.ToLower(strings.TrimSpace(strings.TrimSuffix(n, ".app"))); n != "" {
			if s.allowed == nil {
				s.allowed = map[string]bool{}
			}
			s.allowed[n] = true
		}
	}
}

// appNameFromPath returns the outermost .app bundle name in an executable
// path ("/System/Applications/Calculator.app/Contents/MacOS/Calculator" ->
// "Calculator"), or the executable's base name when it is not in a bundle.
func appNameFromPath(path string) string {
	for _, part := range strings.Split(path, "/") {
		if strings.HasSuffix(part, ".app") {
			return strings.TrimSuffix(part, ".app")
		}
	}
	return filepath.Base(path)
}

// appOf names the app owning pid, from the OS process table (not the model).
func appOf(pid int64) (string, error) {
	out, err := exec.Command("/bin/ps", "-o", "comm=", "-p", strconv.FormatInt(pid, 10)).Output()
	if err != nil {
		return "", fmt.Errorf("no such process %d", pid)
	}
	return appNameFromPath(strings.TrimSpace(string(out))), nil
}

// checkPID enforces RestrictToApps; the returned Result is a refusal.
func (s *Session) checkPID(pid int64) (Result, bool) {
	if s.allowed == nil {
		return Result{}, true
	}
	app, err := appOf(pid)
	if err != nil {
		return Result{Refused: true, Text: err.Error()}, false
	}
	if !s.allowed[strings.ToLower(app)] {
		return Result{Refused: true, Text: fmt.Sprintf("app %q (pid %d) is not allowed for computer use in this session; allowed: %s", app, pid, s.allowedList())}, false
	}
	return Result{}, true
}

func (s *Session) allowedList() string {
	var names []string
	for n := range s.allowed {
		names = append(names, n)
	}
	sort.Strings(names)
	return strings.Join(names, ", ")
}

// NewSession prepares a session; the driver starts on first use.
func NewSession(driver string) *Session {
	return &Session{driver: driver, snapshots: map[[2]int64]string{}, frames: map[[2]int64][2]int{}}
}

func (s *Session) ensure(ctx context.Context) error {
	if s.conn != nil {
		return nil
	}
	s.shutdownLocked()
	dir, err := os.MkdirTemp("/tmp", "cercano-cu-") // short: socket path limit
	if err != nil {
		return err
	}
	if err := os.Chmod(dir, 0o700); err != nil {
		os.RemoveAll(dir)
		return err
	}
	s.runDir = dir
	sock := filepath.Join(dir, "cua.sock")

	daemon := exec.Command(s.driver, "serve", "--embedded", "--parent-liveness-stdio",
		"--socket", sock, "--pid-file", filepath.Join(dir, "cua.pid"))
	daemon.Env = append(os.Environ(), driverEnv...)
	daemon.SysProcAttr = &syscall.SysProcAttr{Setpgid: true}
	lifetime, err := daemon.StdinPipe() // closing it (or our exit) stops the daemon
	if err != nil {
		return err
	}
	if err := daemon.Start(); err != nil {
		return fmt.Errorf("computer use: start driver: %w", err)
	}
	s.daemon, s.lifetime = daemon, lifetime
	exited := make(chan struct{})
	go func() { daemon.Wait(); close(exited) }()

	deadline := time.Now().Add(15 * time.Second)
	for {
		if _, err := os.Stat(sock); err == nil {
			break
		}
		select {
		case <-exited:
			s.shutdownLocked()
			return errors.New("computer use: driver exited during startup")
		case <-ctx.Done():
			s.shutdownLocked()
			return ctx.Err()
		case <-time.After(100 * time.Millisecond):
		}
		if time.Now().After(deadline) {
			s.shutdownLocked()
			return errors.New("computer use: driver did not start")
		}
	}

	cmd := exec.Command(s.driver, "mcp", "--embedded", "--socket", sock)
	cmd.Env = append([]string{}, driverEnv...)
	client := mcp.NewClient(&mcp.Implementation{Name: "cercano", Version: "dev"}, nil)
	conn, err := client.Connect(ctx, &mcp.CommandTransport{Command: cmd}, nil)
	if err != nil {
		s.shutdownLocked()
		return fmt.Errorf("computer use: connect driver: %w", err)
	}
	s.conn = conn
	s.snapshots = map[[2]int64]string{}
	s.frames = map[[2]int64][2]int{}
	return nil
}

func (s *Session) shutdownLocked() {
	if s.conn != nil {
		s.conn.Close()
		s.conn = nil
	}
	if s.lifetime != nil {
		s.lifetime.Close()
		s.lifetime = nil
	}
	if s.daemon != nil && s.daemon.Process != nil {
		p := s.daemon.Process.Pid
		go func() { time.Sleep(2 * time.Second); syscall.Kill(-p, syscall.SIGKILL) }()
		s.daemon = nil
	}
	if s.runDir != "" {
		os.RemoveAll(s.runDir)
		s.runDir = ""
	}
}

// Close stops the driver.
func (s *Session) Close() {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.shutdownLocked()
}

// errTimedOut marks a call that exceeded its own time budget. The connection
// is kept (the driver is told to cancel); the caller reports it to the model.
var errTimedOut = errors.New("timed out")

// call performs one driver tool call on the long-lived connection, bounded by
// timeout. Transport failures drop the connection so the next action starts a
// fresh one (all element numbers then require a new observation); timeouts and
// caller cancellation do not.
func (s *Session) call(ctx context.Context, tool string, args map[string]any, timeout time.Duration) (*mcp.CallToolResult, error) {
	if s.callHook != nil {
		return s.callHook(tool, args)
	}
	if err := s.ensure(ctx); err != nil {
		return nil, err
	}
	cctx, cancel := context.WithTimeout(ctx, timeout)
	defer cancel()
	res, err := s.conn.CallTool(cctx, &mcp.CallToolParams{Name: tool, Arguments: args})
	if err != nil {
		switch {
		case ctx.Err() != nil:
			return nil, ctx.Err()
		case cctx.Err() != nil:
			return nil, errTimedOut
		}
		s.shutdownLocked()
		return nil, fmt.Errorf("computer use: driver call failed (connection reset): %w", err)
	}
	return res, nil
}

func textOf(res *mcp.CallToolResult) string {
	var parts []string
	for _, c := range res.Content {
		if t, ok := c.(*mcp.TextContent); ok && strings.TrimSpace(t.Text) != "" {
			parts = append(parts, strings.TrimSpace(t.Text))
		}
	}
	return strings.Join(parts, "\n")
}

func imageOf(res *mcp.CallToolResult) ([]byte, string) {
	for _, c := range res.Content {
		if im, ok := c.(*mcp.ImageContent); ok && (im.MIMEType == "image/png" || im.MIMEType == "image/jpeg") {
			return im.Data, im.MIMEType
		}
	}
	return nil, ""
}

func structured(res *mcp.CallToolResult) map[string]any {
	m, _ := res.StructuredContent.(map[string]any)
	if m == nil && res.StructuredContent != nil {
		b, _ := json.Marshal(res.StructuredContent)
		json.Unmarshal(b, &m)
	}
	return m
}

func outcome(res *mcp.CallToolResult) Result {
	r := Result{Text: textOf(res), Refused: res.IsError}
	if m := structured(res); m != nil {
		if st, _ := m["status"].(string); st == "refused" {
			r.Refused = true
		}
		switch eff, _ := m["effect"].(string); {
		case eff == "unverifiable":
			// Keys, chords and many clicks can never be read back by the
			// driver, even when they land. Say so plainly: models read the
			// bare word as failure and retry, which double-delivers input.
			r.Text += "\n(delivered; the driver cannot confirm this kind of input, which is normal. Check with a screenshot or verify before retrying, so nothing is sent twice.)"
		case eff != "" && !strings.Contains(r.Text, "effect"):
			r.Text += "\n(driver-reported effect: " + eff + ")"
		}
	}
	return r
}

var snapshotRe = regexp.MustCompile(`snapshot_id=(s[0-9a-f]{8})`)

// EncodePNG is a convenience for callers that need base64 image payloads.
func EncodePNG(b []byte) string { return base64.StdEncoding.EncodeToString(b) }
