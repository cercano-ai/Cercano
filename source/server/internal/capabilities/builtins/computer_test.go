package builtins

import (
	"encoding/json"
	"runtime"
	"testing"

	"cercano/source/server/internal/capabilities"
)

func TestComputer_TierFor(t *testing.T) {
	for action, want := range map[string]capabilities.Tier{
		"list_apps": capabilities.TierR, "list_windows": capabilities.TierR, "screenshot": capabilities.TierR,
		"click": capabilities.TierW, "double_click": capabilities.TierW, "right_click": capabilities.TierW,
		"type": capabilities.TierW, "key": capabilities.TierW, "scroll": capabilities.TierW,
		"launch_app": capabilities.TierW, "": capabilities.TierW, "bogus": capabilities.TierW,
		"verify": capabilities.TierR, "zoom": capabilities.TierR,
		"bring_to_front": capabilities.TierW, "select_menu": capabilities.TierW, "clipboard_read": capabilities.TierW,
		"kill_app": capabilities.TierX,
	} {
		args, _ := json.Marshal(map[string]string{"action": action})
		if got := (computerCap{}).TierFor(args); got != want {
			t.Errorf("TierFor(%q) = %s, want %s", action, got, want)
		}
	}
	if got := (computerCap{}).TierFor(json.RawMessage(`not json`)); got != capabilities.TierW {
		t.Errorf("malformed args must default to confirm, got %s", got)
	}
}

func TestComputer_RegisteredOnlyWhenEnabled(t *testing.T) {
	has := func() bool {
		reg := capabilities.NewRegistry(capabilities.Services{})
		Register(reg)
		for _, c := range reg.All() {
			if c.Name() == "computer" {
				return true
			}
		}
		return false
	}
	t.Setenv("CERCANO_COMPUTER_USE", "")
	if has() {
		t.Fatal("computer registered without opt-in")
	}
	t.Setenv("CERCANO_COMPUTER_USE", "1")
	if runtime.GOOS != "darwin" {
		if has() {
			t.Fatal("computer registered on a non-macOS host")
		}
		return
	}
	if !has() {
		t.Fatal("computer not registered with CERCANO_COMPUTER_USE=1 on macOS")
	}
}
