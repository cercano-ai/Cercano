package desktop

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"strings"
	"time"

	"github.com/modelcontextprotocol/go-sdk/mcp"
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

// Actions is the reviewed catalogue, in the order shown to models, for
// cua-driver 0.86. Driver tools deliberately NOT exposed: browser_prepare,
// get_browser_state and browser_cdp (attach to the user's real browser
// profile; need their own target-binding design), run_script and
// model-written run_steps batches (would execute actions inside the driver,
// out of reach of per-action approval and the app allowlist; run_steps is
// used internally only for one host-built step aimed by role/label at an
// already-checked pid and window), parse_visual_regions (needs the optional
// perception extension, whose licensing is unverified), and admin/cosmetic
// tools (config, updates, extensions, recording, cursor, sessions).
// double_click, right_click, move_cursor, screen_size, cursor_position and
// zoom map onto 0.86's click, get_desktop_state and get_window_state.
var Actions = []Action{
	// Finding and seeing.
	{"list_apps", TierRead, "running and installed apps"},
	{"list_windows", TierRead, "windows with pid, window_id, title and frame; {app?, pid?, on_screen_only?}; match windows by the exact title shown here (titles often carry extra text, e.g. ' – Page 16 of 238')"},
	{"screenshot", TierRead, "window image + numbered accessibility rows; {pid, window_id}; query? (filter rows, 'a|b'), max_elements? (default 800, max 3000), tree_only?"},
	{"zoom", TierRead, "close-up JPEG of a window region at full resolution; {pid, window_id, x, y, to_x, to_y} corners in screenshot pixels (needs a screenshot of the window first)"},
	{"verify", TierRead, "check predicates on a window, optionally waiting; {pid, window_id, expect:[{element:{selector:{role?,label_contains?}, exists?, value_equals?, enabled?, selected?}} | {window:{exists?, bounds?}}], timeout_ms?, include_screenshot?}"},
	{"desktop_screenshot", TierRead, "whole-screen image, for orientation only (not available with an app allowlist)"},
	{"screen_size", TierRead, "main display size and scale"},
	{"cursor_position", TierRead, "pointer position in screen points"},
	{"wait", TierRead, "pause {duration_ms?} (default 1000, max 10000) to let something load; on a window you took a screenshot of, the change report shows what changed meanwhile"},
	{"status", TierRead, "Accessibility / Screen Recording permission status"},
	{"list_displays", TierRead, "virtual agent displays"},
	// Acting.
	{"click", TierChange, "{element}, {role?, label?, nth?} or {x, y}; button?, count?, modifiers? (modifiers need foreground), ax_action? (element/role targets only, and only an action the row lists: show_menu, confirm, cancel, open, pick, show_alternate_ui, or the row's own custom action name such as Safari's 'close tab')"},
	{"double_click", TierChange, "{element}, {role?, label?} or {x, y}"},
	{"right_click", TierChange, "{element}, {role?, label?} or {x, y}; modifiers?"},
	{"type", TierChange, "insert {text} into {element}, {role?, label?} or the focused field (no Return)"},
	{"key", TierChange, "press keys in order: {keys:['1','.','5','+','2','=']}; an item may be a chord: {keys:['cmd+s']} or {keys:['cmd+shift+g']}; '+' alone is the plus key"},
	{"scroll", TierChange, "{direction, amount?, by? ('line' default or 'page')} at {element}, {role?, label?} or {x, y}"},
	{"drag", TierChange, "from {x, y} to {to_x, to_y}, screenshot pixels; briefly brings the window forward (background drops do not land); prefer menu commands or cut/paste where possible"},
	{"set_value", TierChange, "set {value} of {element} or {role?, label?} directly (fields, popups, checkboxes)"},
	{"select_menu", TierChange, "invoke an app menu item by path, e.g. {menu:['Format','Make Plain Text']}"},
	{"bring_to_front", TierChange, "activate an app and keep it frontmost; {pid, window_id?}"},
	{"set_window_frame", TierChange, "move/resize a window; {pid, window_id, x, y, width, height} in desktop points (screen_size units, not screenshot pixels)"},
	{"move_cursor", TierChange, "move the real pointer to desktop_screenshot pixels {x, y} (not available with an app allowlist)"},
	{"launch_app", TierChange, "start or reuse an app in the background; {app or bundle_id, urls?}"},
	{"clipboard_write", TierChange, "replace the clipboard with {text}"},
	{"clipboard_read", TierChange, "read clipboard text (not available with an app allowlist)"},
	{"create_display", TierChange, "add a virtual display to work off the user's screen; {name?, width?, height?}"},
	{"remove_display", TierChange, "remove a virtual display; {display_id}"},
	{"release", TierRead, "give the computer back to other agents when your task is finished"},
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
	DisplayID         int64           `json:"display_id,omitempty"`
	Name              string          `json:"name,omitempty"`
	Query             string          `json:"query,omitempty"`
	Snapshot          string          `json:"snapshot,omitempty"`
	MaxElements       int             `json:"max_elements,omitempty"`
	TreeOnly          bool            `json:"tree_only,omitempty"`
	NoReadback        bool            `json:"no_readback,omitempty"`
	Role              string          `json:"role,omitempty"`
	Label             string          `json:"label,omitempty"`
	Nth               *int            `json:"nth,omitempty"`
	AXAction          string          `json:"ax_action,omitempty"`
	By                string          `json:"by,omitempty"`
	DurationMS        int             `json:"duration_ms,omitempty"`

	// Owner identifies the caller (host pid + conversation). It scopes
	// snapshots and holds the control lease. Set by the host, never the model.
	Owner string `json:"-"`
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

// readbackActions are input actions whose effect the driver usually cannot
// confirm; after them the window is re-read as a diff (see readback).
var readbackActions = map[string]bool{
	"click": true, "double_click": true, "right_click": true, "type": true, "key": true,
	"scroll": true, "set_value": true, "drag": true, "select_menu": true, "wait": true,
}

// named are the actions that accept a role/label target.
var named = map[string]bool{"click": true, "double_click": true, "right_click": true, "type": true, "scroll": true, "set_value": true}

// maxWait caps the wait action; longer waits belong to verify with a timeout.
const maxWait = 10 * time.Second

// Execute runs one action. Errors are for malformed requests and transport
// failures; driver and policy refusals come back as Result.Refused with an
// explanation the model can act on.
//
// Changing actions need the machine-wide control lease (one conversation at
// the controls); input actions on an observed window are followed by a diff
// read so the model sees what changed without another screenshot.
func (s *Session) Execute(ctx context.Context, r Request) (Result, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if r.Owner == "" {
		r.Owner = fmt.Sprintf("%d/", os.Getpid())
	}
	if r.Action == "release" {
		if s.sharedDir != "" {
			releaseLease(s.sharedDir, r.Owner)
		}
		return Result{Text: "Released: other agents may use the computer now."}, nil
	}
	// Allowlist gate for everything aimed at a process, before the lease so a
	// refused action never locks other agents out.
	if r.PID > 0 {
		if res, ok := s.checkPID(r.PID); !ok {
			return res, nil
		}
	}
	if s.sharedDir != "" && ActionTier(r.Action) != TierRead {
		holder, err := acquireLease(s.sharedDir, r.Owner, time.Now())
		if errors.Is(err, errLeaseHeld) {
			who := "another conversation in this Cercano agent"
			if holder.HostPID != os.Getpid() {
				who = fmt.Sprintf("another Cercano agent (process %d)", holder.HostPID)
			}
			idle := time.Since(time.Unix(holder.Renewed, 0)).Round(time.Second)
			return refused("the computer is being used by %s (last action %s ago; released after %s idle or when it finishes). Wait and retry, or ask the user. Looking (screenshots, lists) still works.", who, idle, LeaseIdle()), nil
		}
		if err != nil {
			return Result{}, fmt.Errorf("computer use: control lease: %w", err)
		}
	}
	res, err := s.execute(ctx, r)
	if err == nil && !res.Refused && !res.observed && readbackActions[r.Action] && !r.NoReadback {
		if after := s.readback(ctx, r); after != "" {
			res.Text += "\n" + after
		}
	}
	return res, err
}

func (s *Session) key(r Request) winKey { return winKey{r.Owner, r.PID, r.WindowID} }

// execute runs one action; caller holds s.mu.
func (s *Session) execute(ctx context.Context, r Request) (Result, error) {

	needWindow := func() error {
		if r.PID <= 0 || r.WindowID <= 0 {
			return errors.New("pid and window_id are required (from list_windows)")
		}
		return nil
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
		for _, p := range [][2]float64{{*r.X, *r.Y}, {*r.ToX, *r.ToY}} {
			if res, ok := s.checkPoint(r, p[0], p[1]); !ok {
				return res, nil
			}
		}
		return s.zoom(ctx, r)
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
		tool = "get_desktop_state"
		args = map[string]any{"metadata_only": "display"}
	case "cursor_position":
		tool = "get_desktop_state"
		args = map[string]any{"metadata_only": "pointer"}
	case "status":
		tool = "check_permissions"
		args = map[string]any{"prompt": false}
	case "list_displays":
		tool = "agent_display"
		args = map[string]any{"action": "list"}
	case "wait":
		d := time.Duration(r.DurationMS) * time.Millisecond
		if r.DurationMS <= 0 {
			d = time.Second
		}
		if d > maxWait {
			return Result{}, fmt.Errorf("wait is at most %s; to wait for something specific use verify with timeout_ms", maxWait)
		}
		select {
		case <-time.After(d):
		case <-ctx.Done():
			return Result{}, ctx.Err()
		}
		return Result{Text: fmt.Sprintf("Waited %s.", d)}, nil

	case "click", "double_click", "right_click", "type", "scroll", "set_value":
		var err error
		if args, err = s.targetArgs(r, r.Action != "type"); err != nil {
			return Result{}, err
		}
		delivery(args)
		tool = r.Action
		switch r.Action {
		case "double_click":
			// 0.86 folds double and right clicks into click.
			tool = "click"
			args["count"] = 2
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
			if r.AXAction != "" {
				if _, pixel := args["x"]; pixel {
					return Result{}, errors.New("ax_action works on an element or role/label target, not x/y")
				}
				args["action"] = r.AXAction
			}
		case "right_click":
			tool = "click"
			args["button"] = "right"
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
			switch r.By {
			case "":
			case "line", "page":
				args["by"] = r.By
			default:
				return Result{}, errors.New("scroll by is 'line' or 'page'")
			}
		case "set_value":
			if (r.Element == nil && !byName(r)) || r.Value == nil {
				return Result{}, errors.New("set_value needs value and element (or role/label)")
			}
			delete(args, "delivery_mode") // set_value is an AX write: no delivery mode in 0.86
			args["value"] = *r.Value
		}
	case "key":
		if byName(r) {
			return Result{}, errors.New("key goes to the focused element: focus it first (click it by role/label), then send keys")
		}
		var err error
		if args, err = s.targetArgs(r, false); err != nil {
			return Result{}, err
		}
		delivery(args)
		presses, err := keyPresses(r.Keys)
		if err != nil {
			return Result{}, err
		}
		return s.pressKeys(ctx, r.Owner, args, presses, r.Modifiers)
	case "drag":
		if err := needWindow(); err != nil {
			return Result{}, err
		}
		if r.X == nil || r.Y == nil || r.ToX == nil || r.ToY == nil {
			return Result{}, errors.New("drag needs x, y and to_x, to_y")
		}
		for _, p := range [][2]float64{{*r.X, *r.Y}, {*r.ToX, *r.ToY}} {
			if res, ok := s.checkPoint(r, p[0], p[1]); !ok {
				return res, nil
			}
		}
		tool = "drag"
		args = map[string]any{"pid": r.PID, "window_id": r.WindowID, "from_x": *r.X, "from_y": *r.Y, "to_x": *r.ToX, "to_y": *r.ToY,
			// Background drags start a real drag session whose drop never
			// lands (seen in Finder); foreground is the working default.
			"delivery_mode": "foreground"}
		if r.Button != "" {
			args["button"] = r.Button
		}
		if len(r.Modifiers) > 0 {
			args["modifier"] = r.Modifiers
		}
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
		// A desktop-scoped hover moves the real pointer without pressing.
		tool = "click"
		args = map[string]any{"scope": "desktop", "button": "none", "x": *r.X, "y": *r.Y}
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

	observing := false
	if named[r.Action] && byName(r) {
		tool, args, timeout = namedStep(tool, args, r)
		// No earlier read of this window to diff against: let run_steps read
		// it around the step (its name lookup is the "before"), so the model
		// still gets a change report without a screenshot.
		if _, seen := s.snapshots[s.key(r)]; !seen && !r.NoReadback {
			args["observe"] = map[string]any{"include_screenshot": false, "max_elements": defaultMaxElements}
			observing = true
		}
	}
	args["session"] = labelFor(r.Owner) // every exposed driver tool accepts it; one driver session per conversation
	res, err := s.call(ctx, tool, args, timeout)
	if errors.Is(err, errTimedOut) {
		return refused("%s timed out after %s; the driver may be blocked (for screenshots: screen capture unavailable, e.g. a pending macOS screen-recording prompt). Try 'status', or continue without images.", r.Action, timeout), nil
	}
	if err != nil {
		return Result{}, err
	}
	out := outcome(res)
	out.Image, out.ImageType = imageOf(res)
	if tool == "run_steps" && !out.Refused && stepFailed(res) {
		out.Refused = true
	}
	if observing && !out.Refused {
		s.adoptObserved(r, &out)
	}
	if out.Refused && readbackActions[r.Action] && cannotComplete(out.Text) {
		// kAXErrorCannotComplete: the app did not answer the AX call. The
		// press may or may not have landed (a button that closes its own
		// dialog can do this; so can one blocked by an alert on top). Not a
		// refusal: the change report that follows says what happened.
		out.Refused = false
		out.Text = "(uncertain: the app did not confirm the action (-25205); it may or may not have taken effect. Read the change report below, or look, before retrying. If an alert or sheet is on top, answer it first.)\n" + out.Text
	}
	switch {
	case tool == "list_windows" && !out.Refused:
		if text, ok := formatWindows(res); ok {
			out.Text = text
		}
	case tool == "set_window_frame":
		if out.Refused && strings.Contains(out.Text, "settle") {
			// Background windows often refuse to settle at a new frame;
			// fronting the window first is the known-good recovery. Geometry
			// is idempotent, so one retry is safe.
			if _, err := s.call(ctx, "bring_to_front", map[string]any{"pid": r.PID, "window_id": r.WindowID, "session": labelFor(r.Owner)}, defaultTimeout); err == nil {
				if res, err = s.call(ctx, tool, args, timeout); err == nil {
					out = outcome(res)
					out.Text = "(window brought to front, then resized)\n" + out.Text
				}
			}
		}
		s.frameReadback(ctx, r, &out)
	case tool == "bring_to_front" && out.Refused && strings.Contains(out.Text, "verified"):
		// The app is activated but the driver could not prove the exact
		// window is first (another app's utility window, another display).
		// Not a failure to retry: say what is known.
		out.Refused = false
		out.Text = "(activated; the driver could not verify this exact window is frontmost, often because of another app's floating window or another display. Usually fine: check with a screenshot if it matters.)\n" + out.Text
	}
	return out, nil
}

var modifierKeys = map[string]bool{"cmd": true, "command": true, "shift": true, "option": true, "alt": true, "ctrl": true, "control": true, "fn": true}

// keyPresses turns the model's keys into an ordered list of presses, each a
// single key or a chord. ['cmd','s'] (modifiers then one key) stays one chord
// for compatibility; anything else is pressed item by item, and an item may
// itself be a chord written 'cmd+shift+g'.
func keyPresses(keys []string) ([][]string, error) {
	if len(keys) == 0 {
		return nil, errors.New("key needs keys")
	}
	legacyChord := len(keys) > 1
	for _, k := range keys[:len(keys)-1] {
		legacyChord = legacyChord && modifierKeys[strings.ToLower(k)]
	}
	if legacyChord {
		return [][]string{keys}, nil
	}
	var out [][]string
	for _, k := range keys {
		switch {
		case k == "":
			return nil, errors.New("empty key name")
		case len(k) == 1 || !strings.Contains(k, "+"):
			out = append(out, []string{k})
		default:
			plus := strings.HasSuffix(k, "++")
			if !plus && strings.HasSuffix(k, "+") {
				return nil, fmt.Errorf("malformed chord %q (write it like 'cmd+shift+g')", k)
			}
			body := strings.TrimSuffix(k, "+")
			if plus {
				body = strings.TrimSuffix(k, "++")
			}
			parts := strings.Split(body, "+")
			if plus {
				parts = append(parts, "+")
			}
			for _, p := range parts {
				if p == "" {
					return nil, fmt.Errorf("malformed chord %q (write it like 'cmd+shift+g')", k)
				}
			}
			out = append(out, parts)
		}
	}
	if len(out) > 64 {
		return nil, errors.New("at most 64 key presses per call; use type for text")
	}
	return out, nil
}

// pressKeys sends presses one at a time and stops at the first refusal.
// Caller holds s.mu.
func (s *Session) pressKeys(ctx context.Context, owner string, target map[string]any, presses [][]string, modifiers []string) (Result, error) {
	var sent []string
	for _, p := range presses {
		args := map[string]any{"session": labelFor(owner)}
		for k, v := range target {
			args[k] = v
		}
		tool := "press_key"
		if len(p) == 1 {
			args["key"] = p[0]
			if len(modifiers) > 0 {
				args["modifiers"] = modifiers
			}
		} else {
			// A chord is its last key with the rest held as modifiers.
			args["key"] = p[len(p)-1]
			args["modifiers"] = p[:len(p)-1]
		}
		res, err := s.call(ctx, tool, args, defaultTimeout)
		if errors.Is(err, errTimedOut) {
			return refused("key timed out after sending %d of %d presses (%s)", len(sent), len(presses), strings.Join(sent, " ")), nil
		}
		if err != nil {
			return Result{}, err
		}
		if out := outcome(res); out.Refused {
			out.Text = fmt.Sprintf("refused at press %d of %d (%s); sent before it: %s\n%s", len(sent)+1, len(presses), strings.Join(p, "+"), strings.Join(sent, " "), out.Text)
			return out, nil
		}
		sent = append(sent, strings.Join(p, "+"))
	}
	if len(presses) == 1 {
		return Result{Text: "Sent " + sent[0] + ".\n(delivered; the driver cannot confirm key input, which is normal. Check with a screenshot or verify before retrying, so nothing is sent twice.)"}, nil
	}
	return Result{Text: fmt.Sprintf("Sent %d presses in order: %s\n(delivered; the driver cannot confirm key input, which is normal. Check with a screenshot or verify before retrying, so nothing is sent twice.)", len(sent), strings.Join(sent, " "))}, nil
}

// checkPoint refuses x,y outside the latest screenshot of the window. The
// driver otherwise reinterprets out-of-range points, which has sent a drop
// to the wrong folder. Caller holds s.mu.
func (s *Session) checkPoint(r Request, x, y float64) (Result, bool) {
	f, ok := s.frames[s.key(r)]
	if !ok {
		return Result{}, true // the driver refuses pixel actions with no screenshot context
	}
	if x < 0 || y < 0 || x >= float64(f[0]) || y >= float64(f[1]) {
		return refused("point (%.0f, %.0f) is outside the latest screenshot of this window (%d×%d pixels). x/y are pixels in that screenshot image, not screen points.", x, y, f[0], f[1]), false
	}
	return Result{}, true
}

// pngSize reads the pixel size from a PNG header.
func pngSize(b []byte) (int, int, bool) {
	if len(b) < 24 || string(b[1:4]) != "PNG" {
		return 0, 0, false
	}
	w := int(b[16])<<24 | int(b[17])<<16 | int(b[18])<<8 | int(b[19])
	h := int(b[20])<<24 | int(b[21])<<16 | int(b[22])<<8 | int(b[23])
	return w, h, true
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
		"pid": pid, "window_id": window, "session": labelFor(r.Owner),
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
	k := s.key(r)
	s.scopes[k] = readScope{query: r.Query, max: limit}
	if snap != "" {
		s.snapshots[k] = snap
		s.valid[k] = map[string]bool{snap: true}
		out.Snapshot = snap
		out.Text += fmt.Sprintf("\n(rows above are snapshot %s; any later screenshot of this window replaces them. Pass snapshot:'%s' with element to guard against using an old row.)", snap, snap)
	}
	if w, h, ok := pngSize(out.Image); ok {
		s.frames[k] = [2]int{w, h}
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
	if n := btoi(r.Element != nil) + btoi(byName(r)) + btoi(r.X != nil || r.Y != nil); n > 1 {
		return nil, errors.New("give only one target: element, role/label, or x/y")
	}
	switch {
	case r.Element != nil:
		k := s.key(r)
		snap, ok := s.snapshots[k]
		if !ok {
			return nil, errors.New("no screenshot of this window yet: take one first, then use its row numbers")
		}
		if r.Snapshot != "" && !s.valid[k][r.Snapshot] {
			return nil, fmt.Errorf("stale row: snapshot %s was replaced by %s and rows were renumbered; read the row number again from the latest screenshot or change report, or target the element by role/label, which does not go stale", r.Snapshot, snap)
		}
		args["element_token"] = fmt.Sprintf("%s:%d", snap, *r.Element)
	case byName(r):
		// Found fresh by the driver inside this exact window (see namedStep);
		// never by app or window title, which would bypass the allowlist.
		if r.WindowID <= 0 {
			return nil, errors.New("window_id is required with role/label")
		}
		if r.Role != "" {
			args["role"] = r.Role
		}
		if r.Label != "" {
			args["name"] = r.Label
		}
		if r.Nth != nil {
			if *r.Nth < 0 {
				return nil, errors.New("nth is 0-based and not negative")
			}
			args["nth"] = *r.Nth
		}
	case r.X != nil && r.Y != nil:
		if r.WindowID <= 0 {
			return nil, errors.New("window_id is required with x/y")
		}
		if res, ok := s.checkPoint(r, *r.X, *r.Y); !ok {
			return nil, errors.New(res.Text)
		}
		args["x"], args["y"] = *r.X, *r.Y
	case needPoint:
		return nil, errors.New("give element (row number from the screenshot), role/label, or x and y")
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

// readback re-reads the window as a diff against the latest snapshot, so the
// model sees the effect of input the driver cannot confirm. Unlisted rows
// keep their numbers; a "reindexed:" line or a fallback to a full read means
// they changed. Best effort: failures become a short note. Caller holds s.mu.
func (s *Session) readback(ctx context.Context, r Request) string {
	k := s.key(r)
	snap, ok := s.snapshots[k]
	if !ok || r.WindowID <= 0 {
		return ""
	}
	scope := s.scopes[k]
	args := map[string]any{
		"pid": r.PID, "window_id": r.WindowID, "session": labelFor(r.Owner),
		"since": snap, "include_screenshot": false, "max_elements": scope.max, "timeout_ms": 2000,
	}
	if scope.query != "" {
		args["query"] = scope.query
	}
	res, err := s.call(ctx, "get_window_state", args, 6*time.Second)
	if err != nil {
		return "(after: could not re-read the window: " + err.Error() + ")"
	}
	out := outcome(res)
	if out.Refused {
		first, _, _ := strings.Cut(out.Text, "\n")
		return "(after: could not re-read the window: " + first + ". It may have closed or been replaced by a dialog: list_windows.)"
	}
	newSnap, status := "", ""
	if m := structured(res); m != nil {
		newSnap, _ = m["snapshot_id"].(string)
		status, _ = m["since_status"].(string)
	}
	if newSnap == "" {
		if mm := snapshotRe.FindStringSubmatch(out.Text); mm != nil {
			newSnap = mm[1]
		}
	}
	if newSnap == "" {
		return ""
	}
	s.snapshots[k] = newSnap
	if isFullRead(out.Text, status) {
		s.valid[k] = map[string]bool{newSnap: true}
		return fmt.Sprintf("(after: the window changed too much to list the changes (%s). Row numbers changed: take a screenshot before using rows.)", orDefault(status, "full re-read"))
	}
	text := out.Text
	const max = 2500
	if len(text) > max {
		text = text[:max] + "\n… (more changes: take a screenshot)"
	}
	if strings.Contains(out.Text, "reindexed:") {
		s.valid[k] = map[string]bool{newSnap: true}
		return "(after: changes since your screenshot; rows were renumbered: use the numbers below, snapshot " + newSnap + ")\n" + text
	}
	s.valid[k][newSnap] = true // unlisted rows kept their numbers
	if r.Action == "wait" {
		return "(after: changes since your screenshot)\n" + text
	}
	return "(after: changes since your screenshot; a 'no change' means the input probably did not land)\n" + text
}

// isFullRead tells a fallback full read from a diff. The driver reports the
// reason in since_status; independently, a full tree always lists its root
// window row "- [0] AX…", which a diff only does if that row was removed.
func isFullRead(text, status string) bool {
	if strings.Contains(text, "no change since") {
		return false
	}
	for _, w := range []string{"fallback", "full", "unknown", "expired", "mismatch", "scope", "other"} {
		if strings.Contains(strings.ToLower(status), w) {
			return true
		}
	}
	return strings.Contains(text, "- [0] AX")
}

func orDefault(s, d string) string {
	if s == "" {
		return d
	}
	return s
}

func btoi(b bool) int {
	if b {
		return 1
	}
	return 0
}

// byName reports whether the request names its element by role/label.
func byName(r Request) bool { return r.Role != "" || r.Label != "" }

// namedStep wraps one action aimed by role/label into a single-step run_steps
// call: only run_steps resolves those names. The step is built here, never by
// the model, and always pinned to the checked pid and window_id.
func namedStep(tool string, args map[string]any, r Request) (string, map[string]any, time.Duration) {
	step := map[string]any{}
	for k, v := range args {
		if k != "pid" && k != "window_id" {
			step[k] = v
		}
	}
	entry := map[string]any{"tool": tool, "args": step}
	wait := 3000
	if r.TimeoutMS > 0 {
		wait = min(r.TimeoutMS, 10000)
		entry["timeout_ms"] = wait
	}
	return "run_steps", map[string]any{"pid": args["pid"], "window_id": args["window_id"], "steps": []any{entry}},
		defaultTimeout + time.Duration(wait)*time.Millisecond
}

// stepFailed reads run_steps' per-step report: a failed step (element not
// found, several matches, refused) is a refusal even if the call succeeded.
func stepFailed(res *mcp.CallToolResult) bool {
	m := structured(res)
	if m == nil {
		return false
	}
	if ok, present := m["ok"].(bool); present && !ok {
		return true
	}
	steps, _ := m["steps"].([]any)
	for _, st := range steps {
		e, _ := st.(map[string]any)
		if status, _ := e["status"].(string); status != "" && status != "ok" {
			return true
		}
	}
	return false
}

// cannotComplete recognises kAXErrorCannotComplete in a driver message.
func cannotComplete(text string) bool {
	return strings.Contains(text, "-25205") || strings.Contains(text, "kAXErrorCannotComplete")
}

// adoptObserved records the snapshot of a run_steps observe as this window's
// latest read, so its rows (and later change reports) can be used, and keeps
// a whole-tree fallback from flooding the result. Caller holds s.mu.
func (s *Session) adoptObserved(r Request, out *Result) {
	m := snapshotRe.FindAllStringSubmatch(out.Text, -1)
	if m == nil {
		return // no observe in the reply: plain result, no readback possible
	}
	snap := m[len(m)-1][1]
	k := s.key(r)
	s.snapshots[k] = snap
	s.valid[k] = map[string]bool{snap: true}
	s.scopes[k] = readScope{max: defaultMaxElements}
	out.observed = true
	const max = 4000
	if len(out.Text) > max {
		out.Text = out.Text[:max] + "\n… (more rows: take a screenshot, or screenshot with query:'…')"
	}
	out.Text += fmt.Sprintf("\n(rows above are snapshot %s of this window; pass snapshot:'%s' with element to use them)", snap, snap)
}
