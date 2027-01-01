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

func TestComputer_RegisteredWhenDriverAvailable(t *testing.T) {
	has := func() bool {
		reg := capabilities.NewRegistry(capabilities.Services{})
		Register(reg)
		_, ok := reg.Get("computer")
		return ok
	}
	defer func(f func() bool) { computerUseAvailable = f }(computerUseAvailable)
	computerUseAvailable = func() bool { return false }
	if has() {
		t.Fatal("computer registered without a driver")
	}
	computerUseAvailable = func() bool { return true }
	if !has() {
		t.Fatal("computer not registered with a driver installed")
	}
	if (computerCap{}).Surfaces().Has(capabilities.SurfaceMCP) {
		t.Fatal("computer must not be offered over MCP: that path has no per-action approval")
	}
}

func TestComputer_UnavailableOffMacOS(t *testing.T) {
	if runtime.GOOS == "darwin" {
		t.Skip("macOS")
	}
	if computerUseAvailable() {
		t.Fatal("computer use available on " + runtime.GOOS)
	}
}
