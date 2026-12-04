package desktop

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"strings"
	"time"
)

// Tier is an action's risk class. Callers map it onto their approval policy:
// Read runs silently, Change asks under strict policies, Danger always asks.
type Tier string

const (
	TierRead   Tier = "R"
	TierChange Tier = "W"
	TierDanger Tier = "X"
)

// Action describes one Cercano-neutral computer-use action.
type Action struct {
	Name    string
	Tier    Tier
	Summary string
}

// Actions is the reviewed catalogue, in the order shown to models. Driver
// tools deliberately NOT exposed: browser_* (attach to the user's real
// browser profile; needs its own target-binding design), run_script and
// run_steps (would execute actions inside the driver, out of reach of
// per-action approval and the app allowlist), parse_visual_regions (needs the
// optional perception extension, whose licensing is unverified), and
// admin/cosmetic tools (config, updates, extensions, recording, cursor
// theming, sessions).
var Actions = []Action{
	// Finding and seeing.
	{"list_apps", TierRead, "running and installed apps"},
	{"list_windows", TierRead, "windows with pid and window_id; {app?, pid?, on_screen_only?}"},
	{"screenshot", TierRead, "window image + numbered accessibility rows; {pid, window_id}; query? (filter rows, 'a|b'), max_elements? (default 800, max 3000), tree_only?"},
	{"zoom", TierRead, "close-up JPEG of a window region; {pid, window_id, x, y, to_x, to_y} corners in screenshot pixels"},
	{"read_page", TierRead, "browser page text, or DOM matches with {mode:'dom', selector}; {pid, window_id}"},
	{"verify", TierRead, "check predicates on a window, optionally waiting; {pid, window_id, expect:[{element:{selector:{role?,label_contains?}, exists?, value_equals?, enabled?, selected?}} | {window:{exists?, bounds?}}], timeout_ms?, include_screenshot?}"},
	{"desktop_screenshot", TierRead, "whole-screen image, for orientation only (not available with an app allowlist)"},
	{"screen_size", TierRead, "main display size and scale"},
	{"cursor_position", TierRead, "pointer position in screen points"},
	{"status", TierRead, "Accessibility / Screen Recording permission status"},
	{"list_displays", TierRead, "virtual agent displays"},
	// Acting.
	{"click", TierChange, "{element} or {x, y}; button?, count?, modifiers? (modifiers need foreground)"},
	{"double_click", TierChange, "{element} or {x, y}"},
	{"right_click", TierChange, "{element} or {x, y}; modifiers?"},
	{"type", TierChange, "insert {text} into {element} or the focused field (no Return)"},
	{"key", TierChange, "{keys:['return']} or a chord {keys:['cmd','s']}; modifiers? for single keys"},
	{"scroll", TierChange, "{direction, amount?} at {element} or {x, y}"},
	{"drag", TierChange, "from {x, y} to {to_x, to_y} in window screenshot pixels; button?, modifiers?"},
	{"set_value", TierChange, "set {value} of {element} directly (fields, popups, checkboxes)"},
	{"select_menu", TierChange, "invoke an app menu item by path, e.g. {menu:['Format','Make Plain Text']}"},
	{"bring_to_front", TierChange, "activate an app and keep it frontmost; {pid, window_id?}"},
	{"set_window_frame", TierChange, "move/resize a window; {pid, window_id, x, y, width, height} in desktop points"},
	{"move_cursor", TierChange, "move the real pointer to desktop_screenshot pixels {x, y} (not available with an app allowlist)"},
	{"launch_app", TierChange, "start or reuse an app in the background; {app or bundle_id, urls?}"},
	{"clipboard_write", TierChange, "replace the clipboard with {text}"},
	{"clipboard_read", TierChange, "read clipboard text (not available with an app allowlist)"},
	{"create_display", TierChange, "add a virtual display to work off the user's screen; {name?, width?, height?}"},
	{"remove_display", TierChange, "remove a virtual display; {display_id}"},
	{"kill_app", TierDanger, "force-quit {pid}; only apps this session started with launch_app (unsaved work is lost)"},
}

// ActionTier returns the action's tier; unknown actions are Change so that
// callers never run them silently.
func ActionTier(name string) Tier {
	for _, a := range Actions {
		if a.Name == name {
			return a.Tier
		}
	}
	return TierChange
}

// ActionNames lists catalogue names (for schemas).
func ActionNames() []string {
	out := make([]string, len(Actions))
	for i, a := range Actions {
		out[i] = a.Name
	}
	return out
}

// Request is one Cercano-neutral action. Only the fields an action uses are read.
type Request struct {
	Action            string          `json:"action"`
	App               string          `json:"app,omitempty"`
	BundleID          string          `json:"bundle_id,omitempty"`
	URLs              []string        `json:"urls,omitempty"`
	PID               int64           `json:"pid,omitempty"`
	WindowID          int64           `json:"window_id,omitempty"`
	Element           *int            `json:"element,omitempty"`
	X                 *float64        `json:"x,omitempty"`
	Y                 *float64        `json:"y,omitempty"`
	ToX               *float64        `json:"to_x,omitempty"`
	ToY               *float64        `json:"to_y,omitempty"`
	Width             *float64        `json:"width,omitempty"`
	Height            *float64        `json:"height,omitempty"`
	Text              string          `json:"text,omitempty"`
	Value             *string         `json:"value,omitempty"`
	Keys              []string        `json:"keys,omitempty"`
	Modifiers         []string        `json:"modifiers,omitempty"`
	Button            string          `json:"button,omitempty"`
	Count             int             `json:"count,omitempty"`
	Direction         string          `json:"direction,omitempty"`
	Amount            int             `json:"amount,omitempty"`
	Menu              []string        `json:"menu,omitempty"`
	Foreground        bool            `json:"foreground,omitempty"`
	Expect            json.RawMessage `json:"expect,omitempty"`
	TimeoutMS         int             `json:"timeout_ms,omitempty"`
	IncludeScreenshot bool            `json:"include_screenshot,omitempty"`
	OnScreenOnly      bool            `json:"on_screen_only,omitempty"`
	Mode              string          `json:"mode,omitempty"`
	Selector          string          `json:"selector,omitempty"`
	DisplayID         int64           `json:"display_id,omitempty"`
	Name              string          `json:"name,omitempty"`
	Query             string          `json:"query,omitempty"`
	MaxElements       int             `json:"max_elements,omitempty"`
	TreeOnly          bool            `json:"tree_only,omitempty"`
}

// Tree budget for screenshot: rows walked depth-first. The driver's own
// default (250) cuts real apps (TextEdit + sheet, Settings) mid-tree.
const (
	defaultMaxElements = 800
	maxMaxElements     = 3000
)

const (
	defaultTimeout = 30 * time.Second
	captureTimeout = 20 * time.Second
)

func refused(format string, a ...any) Result {
	return Result{Refused: true, Text: fmt.Sprintf(format, a...)}
}

// Execute runs one action. Errors are for malformed requests and transport
// failures; driver and policy refusals come back as Result.Refused with an
// explanation the model can act on.
func (s *Session) Execute(ctx context.Context, r Request) (Result, error) {
	s.mu.Lock()
	defer s.mu.Unlock()

	needWindow := func() error {
		if r.PID <= 0 || r.WindowID <= 0 {
			return errors.New("pid and window_id are required (from list_windows)")
		}
		return nil
	}
	// Allowlist gate for everything aimed at a process.
	if r.PID > 0 {
		if res, ok := s.checkPID(r.PID); !ok {
			return res, nil
		}
	}
	noAllowlist := func(what string) (Result, bool) {
		if s.allowed != nil {
			return refused("%s is not available while computer use is limited to: %s", what, s.allowedList()), false
		}
		return Result{}, true
	}
	delivery := func(args map[string]any) {
		if r.Foreground {
			args["delivery_mode"] = "foreground"
		}
	}

	var (
		tool    = ""
		args    = map[string]any{}
		timeout = defaultTimeout
	)
	switch r.Action {
	case "list_apps":
		tool = "list_apps"
	case "list_windows":
		tool = "list_windows"
		if r.App != "" {
			args["app"] = r.App
		}
		if r.PID > 0 {
			args["pid"] = r.PID
		}
		if r.OnScreenOnly {
			args["on_screen_only"] = true
		}
	case "screenshot":
		if err := needWindow(); err != nil {
			return Result{}, err
		}
		return s.observe(ctx, r)
	case "zoom":
		if err := needWindow(); err != nil {
			return Result{}, err
		}
		if r.X == nil || r.Y == nil || r.ToX == nil || r.ToY == nil {
			return Result{}, errors.New("zoom needs x, y (top-left) and to_x, to_y (bottom-right)")
		}
		tool, timeout = "zoom", captureTimeout
		args = map[string]any{"pid": r.PID, "window_id": r.WindowID, "x1": *r.X, "y1": *r.Y, "x2": *r.ToX, "y2": *r.ToY}
	case "read_page":
		if err := needWindow(); err != nil {
			return Result{}, err
		}
		tool = "page"
		args = map[string]any{"pid": r.PID, "window_id": r.WindowID, "action": "get_text"}
		if r.Mode == "dom" {
			if r.Selector == "" {
				return Result{}, errors.New("read_page mode 'dom' needs a selector")
			}
			args["action"], args["css_selector"] = "query_dom", r.Selector
		}
	case "verify":
		if err := needWindow(); err != nil {
			return Result{}, err
		}
		if len(r.Expect) == 0 {
			return Result{}, errors.New("verify needs expect: one to eight predicates")
		}
		tool = "verify_state"
		args = map[string]any{"pid": r.PID, "window_id": r.WindowID, "expect": r.Expect}
		if r.TimeoutMS > 0 {
			args["timeout_ms"] = r.TimeoutMS
			timeout = time.Duration(r.TimeoutMS)*time.Millisecond + defaultTimeout
		}
		if r.IncludeScreenshot {
			args["include_screenshot"] = true
		}
	case "desktop_screenshot":
		if res, ok := noAllowlist("desktop_screenshot"); !ok {
			return res, nil
		}
		tool, timeout = "get_desktop_state", captureTimeout
		args = map[string]any{"max_image_dimension": DefaultImageMaxDimension}
	case "screen_size":
		tool = "get_screen_size"
	case "cursor_position":
		tool = "get_cursor_position"
	case "status":
		tool = "check_permissions"
		args = map[string]any{"prompt": false}
	case "list_displays":
		tool = "agent_display"
		args = map[string]any{"action": "list"}

	case "click", "double_click", "right_click", "type", "scroll", "set_value":
		var err error
		if args, err = s.targetArgs(r, r.Action != "type"); err != nil {
			return Result{}, err
		}
		delivery(args)
		tool = r.Action
		switch r.Action {
		case "click":
			if r.Button != "" {
				args["button"] = r.Button
			}
			if r.Count > 1 {
				args["count"] = r.Count
			}
			if len(r.Modifiers) > 0 {
				args["modifier"] = r.Modifiers
			}
		case "right_click":
			if len(r.Modifiers) > 0 {
				args["modifier"] = r.Modifiers
			}
		case "type":
			tool = "type_text"
			args["text"] = r.Text
		case "scroll":
			if r.Direction == "" {
				return Result{}, errors.New("scroll needs direction")
			}
			args["direction"] = r.Direction
			if r.Amount > 0 {
				args["amount"] = r.Amount
			}
		case "set_value":
			if r.Element == nil || r.Value == nil {
				return Result{}, errors.New("set_value needs element and value")
			}
			args["value"] = *r.Value
		}
	case "key":
		var err error
		if args, err = s.targetArgs(r, false); err != nil {
			return Result{}, err
		}
		delivery(args)
		switch len(r.Keys) {
		case 0:
			return Result{}, errors.New("key needs keys")
		case 1:
			tool = "press_key"
			args["key"] = r.Keys[0]
			if len(r.Modifiers) > 0 {
				args["modifiers"] = r.Modifiers
			}
		default:
			tool = "hotkey"
			args["keys"] = r.Keys
		}
	case "drag":
		if err := needWindow(); err != nil {
			return Result{}, err
		}
		if r.X == nil || r.Y == nil || r.ToX == nil || r.ToY == nil {
			return Result{}, errors.New("drag needs x, y and to_x, to_y")
		}
		tool = "drag"
		args = map[string]any{"pid": r.PID, "window_id": r.WindowID, "from_x": *r.X, "from_y": *r.Y, "to_x": *r.ToX, "to_y": *r.ToY}
		if r.Button != "" {
			args["button"] = r.Button
		}
		if len(r.Modifiers) > 0 {
			args["modifier"] = r.Modifiers
		}
		delivery(args)
	case "select_menu":
		if err := needWindow(); err != nil {
			return Result{}, err
		}
		if len(r.Menu) == 0 {
			return Result{}, errors.New("select_menu needs menu, e.g. ['File','Save…']")
		}
		tool = "invoke_menu"
		args = map[string]any{"pid": r.PID, "window_id": r.WindowID, "path": r.Menu}
		delivery(args)
	case "bring_to_front":
		if r.PID <= 0 {
			return Result{}, errors.New("bring_to_front needs pid")
		}
		tool = "bring_to_front"
		args = map[string]any{"pid": r.PID}
		if r.WindowID > 0 {
			args["window_id"] = r.WindowID
		}
	case "set_window_frame":
		if err := needWindow(); err != nil {
			return Result{}, err
		}
		if r.X == nil || r.Y == nil || r.Width == nil || r.Height == nil {
			return Result{}, errors.New("set_window_frame needs x, y, width, height")
		}
		tool = "set_window_frame"
		args = map[string]any{"pid": r.PID, "window_id": r.WindowID, "x": *r.X, "y": *r.Y, "width": *r.Width, "height": *r.Height}
	case "move_cursor":
		if res, ok := noAllowlist("move_cursor"); !ok {
			return res, nil
		}
		if r.X == nil || r.Y == nil {
			return Result{}, errors.New("move_cursor needs x, y (desktop_screenshot pixels)")
		}
		tool = "move_cursor"
		args = map[string]any{"scope": "desktop", "x": *r.X, "y": *r.Y}
		delivery(args)
	case "launch_app":
		if r.App == "" && r.BundleID == "" {
			return Result{}, errors.New("launch_app needs app or bundle_id")
		}
		if res, ok := s.checkLaunch(r.App, r.BundleID); !ok {
			return res, nil
		}
		tool = "launch_app"
		if r.BundleID != "" {
			args["bundle_id"] = r.BundleID
		} else {
			args["name"] = r.App
		}
		if len(r.URLs) > 0 {
			args["urls"] = r.URLs
		}
	case "clipboard_write":
		tool = "clipboard_write"
		args = map[string]any{"text": r.Text}
	case "clipboard_read":
		if res, ok := noAllowlist("clipboard_read"); !ok {
			return res, nil
		}
		tool = "clipboard_read"
		args = map[string]any{"include_text": true}
	case "create_display":
		tool = "agent_display"
		args = map[string]any{"action": "create"}
		if r.Name != "" {
			args["name"] = r.Name
		}
		if r.Width != nil {
			args["width"] = int(*r.Width)
		}
		if r.Height != nil {
			args["height"] = int(*r.Height)
		}
	case "remove_display":
		if r.DisplayID <= 0 {
			return Result{}, errors.New("remove_display needs display_id")
		}
		tool = "agent_display"
		args = map[string]any{"action": "remove", "display_id": r.DisplayID}
	case "kill_app":
		if r.PID <= 0 {
			return Result{}, errors.New("kill_app needs pid")
		}
		tool = "kill_app"
		args = map[string]any{"pid": r.PID}
	default:
		return Result{}, fmt.Errorf("unknown action %q (known: %s)", r.Action, strings.Join(ActionNames(), ", "))
	}

	args["session"] = sessionLabel // every exposed driver tool accepts it; keeps one driver session
	res, err := s.call(ctx, tool, args, timeout)
	if errors.Is(err, errTimedOut) {
		return refused("%s timed out after %s; the driver may be blocked (for screenshots: screen capture unavailable, e.g. a pending macOS screen-recording prompt). Try 'status', or continue without images.", r.Action, timeout), nil
	}
	if err != nil {
		return Result{}, err
	}
	out := outcome(res)
	out.Image, out.ImageType = imageOf(res)
	return out, nil
}

// observe snapshots one window: screenshot plus numbered accessibility rows.
// Row numbers stay valid for actions on that window until the next observe.
// Caller holds s.mu and has applied the allowlist.
func (s *Session) observe(ctx context.Context, r Request) (Result, error) {
	pid, window := r.PID, r.WindowID
	limit := r.MaxElements
	if limit <= 0 {
		limit = defaultMaxElements
	}
	if limit > maxMaxElements {
		limit = maxMaxElements
	}
	args := map[string]any{
		"pid": pid, "window_id": window, "session": sessionLabel,
		"max_image_dimension": DefaultImageMaxDimension, "max_elements": limit, "timeout_ms": 5000,
	}
	if r.Query != "" {
		args["query"] = r.Query
	}
	if r.TreeOnly {
		args["include_screenshot"] = false
	}
	res, err := s.call(ctx, "get_window_state", args, captureTimeout)
	if errors.Is(err, errTimedOut) {
		return refused("screenshot timed out after %s: screen capture seems unavailable (a pending macOS screen-recording prompt?). Try 'status'.", captureTimeout), nil
	}
	if err != nil {
		return Result{}, err
	}
	out := outcome(res)
	out.Image, out.ImageType = imageOf(res)
	snap, truncated := "", false
	if m := structured(res); m != nil {
		snap, _ = m["snapshot_id"].(string)
		truncated, _ = m["truncated"].(bool)
	}
	if snap == "" {
		if mm := snapshotRe.FindStringSubmatch(out.Text); mm != nil {
			snap = mm[1]
		}
	}
	if truncated || strings.Contains(out.Text, "Tree truncated") {
		if r.Query == "" {
			out.Text += fmt.Sprintf("\n(tree cut at %d rows: re-run screenshot with query:'<label words>' to find specific rows, tree_only:true to skip the image, or max_elements up to %d)", limit, maxMaxElements)
		} else {
			out.Text += fmt.Sprintf("\n(matches cut at %d rows: narrow the query or raise max_elements, up to %d)", limit, maxMaxElements)
		}
	}
	if snap != "" {
		s.snapshots[[2]int64{pid, window}] = snap
		out.Snapshot = snap
	}
	return out, nil
}

// targetArgs addresses a window plus an element row (latest observation) or
// screenshot pixels. Caller holds s.mu.
func (s *Session) targetArgs(r Request, needPoint bool) (map[string]any, error) {
	if r.PID <= 0 {
		return nil, errors.New("pid is required")
	}
	args := map[string]any{"pid": r.PID}
	if r.WindowID > 0 {
		args["window_id"] = r.WindowID
	}
	switch {
	case r.Element != nil:
		snap, ok := s.snapshots[[2]int64{r.PID, r.WindowID}]
		if !ok {
			return nil, errors.New("no screenshot of this window yet: take one first, then use its row numbers")
		}
		args["element_token"] = fmt.Sprintf("%s:%d", snap, *r.Element)
	case r.X != nil && r.Y != nil:
		if r.WindowID <= 0 {
			return nil, errors.New("window_id is required with x/y")
		}
		args["x"], args["y"] = *r.X, *r.Y
	case needPoint:
		return nil, errors.New("give element (row number from the screenshot) or x and y")
	}
	return args, nil
}

// checkLaunch applies the allowlist to launch_app. Bundle ids are matched by
// their last component (com.apple.calculator -> calculator).
func (s *Session) checkLaunch(name, bundleID string) (Result, bool) {
	if s.allowed == nil {
		return Result{}, true
	}
	want := strings.ToLower(strings.TrimSuffix(name, ".app"))
	if bundleID != "" {
		want = strings.ToLower(bundleID[strings.LastIndex(bundleID, ".")+1:])
	}
	if !s.allowed[want] {
		return refused("launching %q is not allowed for computer use in this session; allowed: %s", name+bundleID, s.allowedList()), false
	}
	return Result{}, true
}
