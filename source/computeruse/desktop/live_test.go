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

	obs, err := s.Observe(ctx, st.PID, st.WindowNumber, 0)
	if err != nil {
		t.Fatal(err)
	}
	if len(obs.Image) == 0 || obs.Snapshot == "" {
		t.Fatalf("expected screenshot and snapshot, got refused=%v text=%q", obs.Refused, obs.Text)
	}
	row := func(pattern string) int {
		m := regexp.MustCompile(`\[(\d+)\] ` + pattern).FindStringSubmatch(obs.Text)
		if m == nil {
			t.Fatalf("row %q not in tree:\n%s", pattern, obs.Text)
		}
		n, _ := strconv.Atoi(m[1])
		return n
	}
	button, field := row(`AXButton "Press me"`), row(`AXTextField`)

	r, err := s.Click(ctx, Target{PID: st.PID, WindowID: st.WindowNumber, Element: &button}, "", false)
	if err != nil || r.Refused {
		t.Fatalf("click: err=%v refused=%v %s", err, r.Refused, r.Text)
	}
	r, err = s.TypeText(ctx, Target{PID: st.PID, WindowID: st.WindowNumber, Element: &field}, "hello")
	if err != nil || r.Refused {
		t.Fatalf("type: err=%v refused=%v %s", err, r.Refused, r.Text)
	}
	time.Sleep(300 * time.Millisecond)
	read()
	if st.Presses != 1 || st.Text != "hello" {
		t.Fatalf("independent readback: presses=%d text=%q", st.Presses, st.Text)
	}
	fmt.Fprintf(os.Stderr, "live: observed %d-byte PNG, snapshot %s, click+type verified via target state\n", len(obs.Image), obs.Snapshot)
}
