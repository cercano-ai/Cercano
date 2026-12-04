package builtins

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"runtime"
	"strings"
	"sync"

	"cercano/source/computeruse/desktop"
	"cercano/source/server/internal/capabilities"
	"cercano/source/server/internal/llm"
)

// ComputerUseEnabled gates the computer capability. It is experimental
// (efforts/cua-computer-use-integration): local machine only, no broker, no
// desktop grants beyond macOS's own and the loop's per-action approval.
func ComputerUseEnabled() bool {
	return runtime.GOOS == "darwin" && os.Getenv("CERCANO_COMPUTER_USE") == "1"
}

var (
	desktopMu      sync.Mutex
	desktopSession *desktop.Session
)

func sharedDesktop() (*desktop.Session, error) {
	desktopMu.Lock()
	defer desktopMu.Unlock()
	if desktopSession == nil {
		driver, err := desktop.ResolveDriver()
		if err != nil {
			return nil, err
		}
		desktopSession = desktop.NewSession(driver)
		// Optional hard boundary: comma-separated app names, e.g. "Calculator,TextEdit".
		if apps := os.Getenv("CERCANO_COMPUTER_USE_APPS"); strings.TrimSpace(apps) != "" {
			desktopSession.RestrictToApps(strings.Split(apps, ","))
		}
	}
	return desktopSession, nil
}

type computerCap struct{}

// Computer constructs the experimental computer-use capability.
func Computer() capabilities.Capability { return computerCap{} }

func (computerCap) Name() string            { return "computer" }
func (computerCap) Tier() capabilities.Tier { return capabilities.TierW }
func (computerCap) Surfaces() capabilities.Surface {
	return capabilities.SurfaceAgent | capabilities.SurfaceMCP
}

// TierFor: looking is silent; anything that changes the desktop asks first.
func (computerCap) TierFor(args json.RawMessage) capabilities.Tier {
	var a struct {
		Action string `json:"action"`
	}
	_ = json.Unmarshal(args, &a)
	switch a.Action {
	case "list_apps", "list_windows", "screenshot":
		return capabilities.TierR
	}
	return capabilities.TierW
}

func (computerCap) Description() string {
	return `Operate apps on this Mac (experimental computer use). Workflow:
1. list_windows (optionally {app}) to get pid and window_id; launch_app first if the app is not running.
2. screenshot {pid, window_id}: returns the window image plus numbered accessibility rows like '[3] AXButton "Save"'.
3. Act on a row with {element: N} (preferred: works in the background, no cursor movement) or on image pixels {x, y} of the latest screenshot.
4. Take a new screenshot to confirm the effect: action results are driver reports, not proof. Row numbers expire after the next screenshot of that window.
Actions: list_apps, list_windows, screenshot, click, double_click, right_click, type, key, scroll, launch_app. type inserts text without pressing Return; use key ["return"] or chords like ["cmd","s"].`
}

func (computerCap) Schema() capabilities.Schema {
	return capabilities.Schema(`{
		"type": "object",
		"required": ["action"],
		"properties": {
			"action": {"type": "string", "enum": ["list_apps","list_windows","screenshot","click","double_click","right_click","type","key","scroll","launch_app"]},
			"app": {"type": "string", "description": "list_windows: filter by app name or bundle id. launch_app: app name."},
			"bundle_id": {"type": "string", "description": "launch_app: bundle identifier (preferred over app)."},
			"pid": {"type": "integer", "description": "Target process id (from list_windows)."},
			"window_id": {"type": "integer", "description": "Target window id (from list_windows)."},
			"element": {"type": "integer", "description": "Row number [N] from the latest screenshot of this window."},
			"x": {"type": "number", "description": "Pixel x in the latest screenshot of this window."},
			"y": {"type": "number", "description": "Pixel y in the latest screenshot of this window."},
			"text": {"type": "string", "description": "type: text to insert."},
			"keys": {"type": "array", "items": {"type": "string"}, "description": "key: one key ['return'] or a chord ['cmd','s']."},
			"direction": {"type": "string", "enum": ["up","down","left","right"], "description": "scroll direction."},
			"amount": {"type": "integer", "description": "scroll: notches (default 3)."}
		}
	}`)
}

type computerArgs struct {
	Action    string   `json:"action"`
	App       string   `json:"app"`
	BundleID  string   `json:"bundle_id"`
	PID       int64    `json:"pid"`
	WindowID  int64    `json:"window_id"`
	Element   *int     `json:"element"`
	X         *float64 `json:"x"`
	Y         *float64 `json:"y"`
	Text      string   `json:"text"`
	Keys      []string `json:"keys"`
	Direction string   `json:"direction"`
	Amount    int      `json:"amount"`
}

func (computerCap) Execute(ctx context.Context, call *capabilities.Call) (*capabilities.Result, error) {
	if !ComputerUseEnabled() {
		return nil, errors.New("computer: disabled (macOS only; set CERCANO_COMPUTER_USE=1)")
	}
	var a computerArgs
	if err := json.Unmarshal(call.Args, &a); err != nil {
		return nil, fmt.Errorf("computer: parse args: %w", err)
	}
	s, err := sharedDesktop()
	if err != nil {
		return nil, err
	}
	t := desktop.Target{PID: a.PID, WindowID: a.WindowID, Element: a.Element, X: a.X, Y: a.Y}

	var r desktop.Result
	switch a.Action {
	case "list_apps":
		r, err = s.ListApps(ctx)
	case "list_windows":
		r, err = s.ListWindows(ctx, a.App)
	case "screenshot":
		r, err = s.Observe(ctx, a.PID, a.WindowID, 0)
	case "click":
		r, err = s.Click(ctx, t, "", false)
	case "double_click":
		r, err = s.Click(ctx, t, "", true)
	case "right_click":
		r, err = s.Click(ctx, t, "right", false)
	case "type":
		r, err = s.TypeText(ctx, t, a.Text)
	case "key":
		r, err = s.Keys(ctx, t, a.Keys)
	case "scroll":
		r, err = s.Scroll(ctx, t, a.Direction, a.Amount)
	case "launch_app":
		r, err = s.LaunchApp(ctx, a.App, a.BundleID)
	default:
		return nil, fmt.Errorf("computer: unknown action %q", a.Action)
	}
	if err != nil {
		return nil, fmt.Errorf("computer %s: %w", a.Action, err)
	}

	text := r.Text
	if r.Refused {
		text = "[refused by the desktop driver]\n" + text
	}
	res := &capabilities.Result{Type: capabilities.ResultText, Text: text, Detail: a.Action}
	if len(r.Image) > 0 {
		res.Images = []llm.Block{{Type: llm.BlockImage, MediaType: "image/png", ImageData: desktop.EncodePNG(r.Image)}}
	}
	return res, nil
}
