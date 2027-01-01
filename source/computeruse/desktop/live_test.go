//go:build darwin

package desktop

import (
	"context"
	"encoding/json"
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"regexp"
	"strconv"
	"strings"
	"syscall"
	"testing"
	"time"
)

// TestLivePilotTarget drives the real pinned driver against PilotTarget and
// verifies effects through the target's own state file, not driver reports.
// Opt-in: CERCANO_CU_LIVE=1 (needs Accessibility + Screen Recording for the
// launching terminal, and `pilot.sh build`).
func TestLivePilotTarget(t *testing.T) {
	if os.Getenv("CERCANO_CU_LIVE") != "1" {
		t.Skip("set CERCANO_CU_LIVE=1 to drive the real desktop")
	}
	driver, err := ResolveDriver()
	if err != nil {
		t.Fatal(err)
	}
	home, _ := os.UserHomeDir()
	targetBin := filepath.Join(home, ".cercano-pilot", "bin", "PilotTarget")
	statePath := filepath.Join(t.TempDir(), "state.json")
	target := exec.Command(targetBin, statePath)
	if err := target.Start(); err != nil {
		t.Fatalf("start PilotTarget (run pilot.sh build): %v", err)
	}
	defer target.Process.Kill()

	var st struct {
		PID, WindowNumber, Presses int64
		Text                       string
	}
	read := func() {
		b, err := os.ReadFile(statePath)
		if err == nil {
			var raw map[string]any
			json.Unmarshal(b, &raw)
			st.PID = int64(raw["pid"].(float64))
			st.WindowNumber = int64(raw["window_number"].(float64))
			st.Presses = int64(raw["presses"].(float64))
			st.Text, _ = raw["text"].(string)
		}
	}
	for i := 0; i < 50 && st.PID == 0; i++ {
		time.Sleep(100 * time.Millisecond)
		read()
	}
	if st.PID == 0 {
		t.Fatal("target did not report state")
	}

	ctx, cancel := context.WithTimeout(context.Background(), 60*time.Second)
	defer cancel()
	s := NewSession(driver)
	defer s.Close()

	// waitFor polls the target's own state file (independent readback).
	waitFor := func(what string, ok func() bool) {
		t.Helper()
		for i := 0; i < 30; i++ {
			read()
			if ok() {
				return
			}
			time.Sleep(100 * time.Millisecond)
		}
		t.Fatalf("%s: target state presses=%d text=%q", what, st.Presses, st.Text)
	}
	pid, win := st.PID, st.WindowNumber
	do := func(r Request) Result {
		t.Helper()
		r.PID, r.WindowID = pid, win
		res, err := s.Execute(ctx, r)
		if err != nil || res.Refused {
			t.Fatalf("%s: err=%v refused=%v %s", r.Action, err, res.Refused, res.Text)
		}
		return res
	}
	obs := do(Request{Action: "screenshot"})
	if len(obs.Image) == 0 || obs.Snapshot == "" {
		t.Fatalf("expected screenshot and snapshot, got %q", obs.Text)
	}
	row := func(pattern string) *int {
		m := regexp.MustCompile(`\[(\d+)\] ` + pattern).FindStringSubmatch(obs.Text)
		if m == nil {
			t.Fatalf("row %q not in tree:\n%s", pattern, obs.Text)
		}
		n, _ := strconv.Atoi(m[1])
		return &n
	}
	button, field := row(`AXButton "Press me"`), row(`AXTextField`)
	if q := do(Request{Action: "screenshot", Query: "Press me", TreeOnly: true}); len(q.Image) != 0 || !strings.Contains(q.Text, "Press me") || strings.Contains(q.Text, "AXTextField") {
		t.Fatalf("query/tree_only read: image=%d bytes, text:\n%s", len(q.Image), q.Text)
	}
	obs = do(Request{Action: "screenshot"}) // full snapshot again: rows below come from it
	button, field = row(`AXButton "Press me"`), row(`AXTextField`)

	do(Request{Action: "click", Element: button})
	do(Request{Action: "type", Element: field, Text: "hello"})
	waitFor("click+type", func() bool { return st.Presses == 1 && st.Text == "hello" })

	// A key sequence is pressed in order (it used to be sent as one chord).
	do(Request{Action: "key", Element: field, Keys: []string{"x", "+", "1"}})
	waitFor("key sequence", func() bool { return st.Text == "hellox+1" })

	// Role/label target (no row number), then wait with a change report.
	named := do(Request{Action: "click", Role: "button", Label: "Press me"})
	t.Logf("named click said: %.300s", named.Text)
	waitFor("click by role/label", func() bool { return st.Presses == 2 })
	if w := do(Request{Action: "wait", DurationMS: 300}); !strings.Contains(w.Text, "Waited") {
		t.Fatalf("wait: %s", w.Text)
	}

	// Points outside the screenshot are refused before reaching the driver.
	far := 99999.0
	if res, err := s.Execute(ctx, Request{Action: "click", PID: pid, WindowID: win, X: &far, Y: &far}); err == nil || res.Refused == false && !strings.Contains(err.Error(), "outside") {
		t.Fatalf("out-of-bounds click: err=%v %+v", err, res)
	}

	// set_value replaces the field; verify waits for it through the driver's
	// own predicates, and the target's state file confirms independently.
	v := "set by set_value"
	do(Request{Action: "set_value", Element: field, Value: &v})
	ver := do(Request{Action: "verify", TimeoutMS: 2000, Expect: json.RawMessage(`[{"element":{"selector":{"role":"AXTextField"},"value_equals":"set by set_value"}}]`)})
	t.Logf("verify said: %.200s", ver.Text)
	waitFor("set_value", func() bool { return st.Text == v })

	// Move the window, then check its bounds via verify.
	x, y, w, h := 120.0, 140.0, 420.0, 220.0
	do(Request{Action: "set_window_frame", X: &x, Y: &y, Width: &w, Height: &h})
	do(Request{Action: "verify", TimeoutMS: 2000, Expect: json.RawMessage(`[{"window":{"bounds":{"x":120,"y":140,"width":420,"height":220,"tolerance_px":40}}}]`)})

	// Menu invocation by path, through accessibility.
	menuRes := do(Request{Action: "select_menu", Menu: []string{"Actions", "Reset"}})
	t.Logf("select_menu said: %s", menuRes.Text)
	waitFor("select_menu Actions>Reset", func() bool { return st.Presses == 0 && st.Text == "" })
	// Keyboard shortcut for the same item (cmd+r), after another press.
	do(Request{Action: "screenshot"})
	do(Request{Action: "click", Element: button})
	waitFor("press before shortcut", func() bool { return st.Presses == 1 })
	do(Request{Action: "key", Keys: []string{"cmd", "r"}, Foreground: true})
	waitFor("cmd+r shortcut", func() bool { return st.Presses == 0 })

	for _, ro := range []string{"status", "screen_size", "cursor_position", "list_displays"} {
		if res, err := s.Execute(ctx, Request{Action: ro}); err != nil || res.Refused {
			t.Fatalf("%s: err=%v %s", ro, err, res.Text)
		}
	}

	do(Request{Action: "bring_to_front"})
	obs = do(Request{Action: "screenshot"})
	x1, y1, x2, y2 := 0.0, 0.0, 200.0, 120.0
	if z := do(Request{Action: "zoom", X: &x1, Y: &y1, ToX: &x2, ToY: &y2}); len(z.Image) == 0 {
		t.Fatalf("zoom returned no image: %s", z.Text)
	}
	// The driver only force-quits apps its own runtime launched; PilotTarget
	// was started by the test, so this must be refused and the target survive.
	if res, err := s.Execute(ctx, Request{Action: "kill_app", PID: pid}); err != nil || !res.Refused {
		t.Fatalf("kill_app of a process the driver did not launch: want refusal, got err=%v %+v", err, res)
	}
	if err := target.Process.Signal(syscall.Signal(0)); err != nil {
		t.Fatalf("target died despite refusal: %v", err)
	}
	fmt.Fprintf(os.Stderr, "live: click, type, key sequence, bounds, set_value, verify, set_window_frame, select_menu, cmd+r, read-only status, bring_to_front, zoom, kill_app-refusal OK (snapshot %s)\n", obs.Snapshot)
}
