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
	Text     string
	Image    []byte
	Refused  bool
	Snapshot string // observation only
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
	allowed   map[string]bool     // lower-case app names; nil = any app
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
	return &Session{driver: driver, snapshots: map[[2]int64]string{}}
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

// call performs one driver tool call on the long-lived connection. Transport
// failures drop the connection so the next action starts a fresh one (all
// element numbers then require a new observation).
func (s *Session) call(ctx context.Context, tool string, args map[string]any) (*mcp.CallToolResult, error) {
	if err := s.ensure(ctx); err != nil {
		return nil, err
	}
	res, err := s.conn.CallTool(ctx, &mcp.CallToolParams{Name: tool, Arguments: args})
	if err != nil {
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

func imageOf(res *mcp.CallToolResult) []byte {
	for _, c := range res.Content {
		if im, ok := c.(*mcp.ImageContent); ok && im.MIMEType == "image/png" {
			return im.Data
		}
	}
	return nil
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
		if eff, _ := m["effect"].(string); eff != "" && !strings.Contains(r.Text, "effect") {
			r.Text += "\n(driver-reported effect: " + eff + ")"
		}
	}
	return r
}

// ListWindows lists top-level windows, optionally filtered by app name or bundle id.
func (s *Session) ListWindows(ctx context.Context, app string) (Result, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	args := map[string]any{}
	if app != "" {
		args["app"] = app
	}
	res, err := s.call(ctx, "list_windows", args)
	if err != nil {
		return Result{}, err
	}
	return outcome(res), nil
}

// ListApps lists running and installed apps.
func (s *Session) ListApps(ctx context.Context) (Result, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	res, err := s.call(ctx, "list_apps", map[string]any{})
	if err != nil {
		return Result{}, err
	}
	return outcome(res), nil
}

var snapshotRe = regexp.MustCompile(`snapshot_id=(s[0-9a-f]{8})`)

// Observe snapshots one window: screenshot plus numbered accessibility rows.
// Row numbers stay valid for actions on that window until the next Observe.
func (s *Session) Observe(ctx context.Context, pid, window int64, maxDim int) (Result, error) {
	if pid <= 0 || window <= 0 {
		return Result{}, errors.New("pid and window_id are required")
	}
	if maxDim <= 0 {
		maxDim = DefaultImageMaxDimension
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	if refusal, ok := s.checkPID(pid); !ok {
		return refusal, nil
	}
	res, err := s.call(ctx, "get_window_state", map[string]any{
		"pid": pid, "window_id": window, "session": sessionLabel,
		"max_image_dimension": maxDim, "max_elements": 400, "timeout_ms": 5000,
	})
	if err != nil {
		return Result{}, err
	}
	r := outcome(res)
	r.Image = imageOf(res)
	snap := ""
	if m := structured(res); m != nil {
		snap, _ = m["snapshot_id"].(string)
	}
	if snap == "" {
		if mm := snapshotRe.FindStringSubmatch(r.Text); mm != nil {
			snap = mm[1]
		}
	}
	if snap != "" {
		s.snapshots[[2]int64{pid, window}] = snap
		r.Snapshot = snap
	}
	return r, nil
}

// Target addresses an action: a window, plus either an element row from the
// latest observation of that window or screenshot pixel coordinates.
type Target struct {
	PID, WindowID int64
	Element       *int     // row [N] from Observe
	X, Y          *float64 // pixels in the latest screenshot of the window
}

func (s *Session) targetArgs(t Target, needPoint bool) (map[string]any, error) {
	if t.PID <= 0 {
		return nil, errors.New("pid is required")
	}
	args := map[string]any{"pid": t.PID, "session": sessionLabel}
	if t.WindowID > 0 {
		args["window_id"] = t.WindowID
	}
	switch {
	case t.Element != nil:
		snap, ok := s.snapshots[[2]int64{t.PID, t.WindowID}]
		if !ok {
			return nil, errors.New("no observation of this window yet: take a screenshot first, then use its element numbers")
		}
		args["element_token"] = fmt.Sprintf("%s:%d", snap, *t.Element)
	case t.X != nil && t.Y != nil:
		if t.WindowID <= 0 {
			return nil, errors.New("window_id is required with x/y")
		}
		args["x"], args["y"] = *t.X, *t.Y
	case needPoint:
		return nil, errors.New("give either element (row number from the screenshot) or x and y")
	}
	return args, nil
}

func (s *Session) act(ctx context.Context, tool string, t Target, needPoint bool, extra map[string]any) (Result, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if refusal, ok := s.checkPID(t.PID); !ok {
		return refusal, nil
	}
	args, err := s.targetArgs(t, needPoint)
	if err != nil {
		return Result{}, err
	}
	for k, v := range extra {
		args[k] = v
	}
	res, err := s.call(ctx, tool, args)
	if err != nil {
		return Result{}, err
	}
	return outcome(res), nil
}

// Click presses an element (accessibility, background, no cursor movement) or
// clicks pixel coordinates. button: "left" (default) or "right".
func (s *Session) Click(ctx context.Context, t Target, button string, double bool) (Result, error) {
	extra := map[string]any{}
	if button == "right" {
		extra["button"] = "right"
	}
	tool := "click"
	if double {
		tool = "double_click"
	}
	return s.act(ctx, tool, t, true, extra)
}

// TypeText inserts text into the element (or the app's focused element).
func (s *Session) TypeText(ctx context.Context, t Target, text string) (Result, error) {
	return s.act(ctx, "type_text", t, false, map[string]any{"text": text})
}

// Keys presses one key ("return") or a chord (["cmd","s"]).
func (s *Session) Keys(ctx context.Context, t Target, keys []string) (Result, error) {
	switch len(keys) {
	case 0:
		return Result{}, errors.New("keys is required")
	case 1:
		return s.act(ctx, "press_key", t, false, map[string]any{"key": keys[0]})
	default:
		return s.act(ctx, "hotkey", t, false, map[string]any{"keys": keys})
	}
}

// Scroll scrolls up/down/left/right by amount notches (default 3).
func (s *Session) Scroll(ctx context.Context, t Target, direction string, amount int) (Result, error) {
	extra := map[string]any{"direction": direction}
	if amount > 0 {
		extra["amount"] = amount
	}
	return s.act(ctx, "scroll", t, false, extra)
}

// LaunchApp starts (or reuses) an app in the background by name or bundle id.
func (s *Session) LaunchApp(ctx context.Context, name, bundleID string) (Result, error) {
	if name == "" && bundleID == "" {
		return Result{}, errors.New("name or bundle_id is required")
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.allowed != nil {
		// Bundle ids are checked by their last component (com.apple.calculator -> calculator).
		want := strings.ToLower(name)
		if bundleID != "" {
			want = strings.ToLower(bundleID[strings.LastIndex(bundleID, ".")+1:])
		}
		if !s.allowed[strings.TrimSuffix(want, ".app")] {
			return Result{Refused: true, Text: fmt.Sprintf("launching %q is not allowed for computer use in this session; allowed: %s", name+bundleID, s.allowedList())}, nil
		}
	}
	args := map[string]any{"session": sessionLabel}
	if bundleID != "" {
		args["bundle_id"] = bundleID
	} else {
		args["name"] = name
	}
	res, err := s.call(ctx, "launch_app", args)
	if err != nil {
		return Result{}, err
	}
	return outcome(res), nil
}

// EncodePNG is a convenience for callers that need base64 image payloads.
func EncodePNG(b []byte) string { return base64.StdEncoding.EncodeToString(b) }
