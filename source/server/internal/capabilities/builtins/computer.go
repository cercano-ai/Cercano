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

// ComputerUseEnabled reports whether the computer capability is offered: on
// macOS whenever the pinned cua-driver is installed, with no switch. Profiles
// and per-action tiers govern it like any other tool. Local machine only, no
// broker (efforts/cua-computer-use-integration).
func ComputerUseEnabled() bool { return computerUseAvailable() }

// computerUseAvailable is a variable so tests do not depend on whether the
// machine running them has the driver.
var computerUseAvailable = func() bool {
	if runtime.GOOS != "darwin" {
		return false
	}
	p, err := desktop.ResolveDriver()
	if err != nil {
		return false
	}
	_, err = os.Stat(p)
	return err == nil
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

// Surfaces is the agent only: the agent loop asks before every action that
// changes the desktop and shows screenshots to the model. The MCP bridge does
// neither (it forwards calls unconfirmed and returns text), so other agents
// connected to Cercano do not get desktop control.
func (computerCap) Surfaces() capabilities.Surface { return capabilities.SurfaceAgent }

// TierFor takes each action's tier from the desktop catalogue: looking is
// silent, changing the desktop is W, force-quitting is X. Malformed or
// unknown actions are W so they are never silent.
func (computerCap) TierFor(args json.RawMessage) capabilities.Tier {
	var a struct {
		Action string `json:"action"`
	}
	if json.Unmarshal(args, &a) != nil {
		return capabilities.TierW
	}
	switch desktop.ActionTier(a.Action) {
	case desktop.TierRead:
		return capabilities.TierR
	case desktop.TierDanger:
		return capabilities.TierX
	}
	return capabilities.TierW
}

func (computerCap) Description() string {
	var b strings.Builder
	b.WriteString(`Operate apps on this Mac (experimental computer use).
Workflow: list_windows → screenshot {pid, window_id} (image + numbered accessibility rows like '[3] AXButton "Save"') → act on a row with {element: N} (preferred: background, no cursor movement) or on screenshot pixels {x, y} → confirm with a new screenshot or verify. Action results are driver reports, not proof. Row numbers expire at the next screenshot of that window. In big windows use screenshot query:'Save|Name' instead of reading the whole tree. After click/type/key/scroll/set_value/drag/select_menu on a window you took a screenshot of (or any action aimed by role/label), the result ends with "(after: …)" or a change list: the rows that changed since then. That is your check; take a new screenshot only when it says rows changed too much or you need to see pixels. "no change" means the input probably did not land: look before resending. no_readback:true skips it.
One agent at a time controls the computer: if another conversation is acting, changing actions are refused until it finishes (looking still works). Call release when your task is done.
Coordinates: x/y (and to_x/to_y) are pixels in the latest screenshot of that window, never screen points; only set_window_frame uses desktop points (screen_size units).
Text: in dialog fields (Save panel name, Go to Folder path) use set_value, not type — those fields read their value at end of edit. After set_value into a document's text area, press a key and undo it (e.g. keys:['space','delete']) so the app registers the edit.
Targets: instead of element, you can name it with role and label (e.g. {role:'button', label:'Save'}): found fresh in the window, waiting up to timeout_ms (default 3000) for it to appear, so it never goes stale and works right after a dialog opens. Use nth when several match; when a sheet or alert repeats a label (several Cancel buttons), a row number from a fresh screenshot is clearer. ax_action: only use an action the row lists (rows show their actions, including app-specific custom ones like Safari's tab 'close tab'); alert and sheet buttons support only press, so just click them. Hover-only controls: use show_alternate_ui where the row lists it, else the row's custom action. A result marked "uncertain" may or may not have taken effect: check the change report before retrying. To let something load, use wait (the change report then shows what changed meanwhile).
verify selectors use accessibility role names as shown in the tree: AXTextArea, AXTextField, AXButton, AXStaticText. Prefer select_menu for menu commands and set_value for fields/popups. Use foreground:true only when background delivery did not work.
Actions:
`)
	for _, a := range desktop.Actions {
		fmt.Fprintf(&b, "- %s: %s\n", a.Name, a.Summary)
	}
	return b.String()
}

func (computerCap) Schema() capabilities.Schema {
	actions, _ := json.Marshal(desktop.ActionNames())
	return capabilities.Schema(`{
		"type": "object",
		"required": ["action"],
		"properties": {
			"action": {"type": "string", "enum": ` + string(actions) + `},
			"app": {"type": "string", "description": "list_windows filter / launch_app name."},
			"bundle_id": {"type": "string"},
			"urls": {"type": "array", "items": {"type": "string"}, "description": "launch_app: files or URLs to open."},
			"pid": {"type": "integer"},
			"window_id": {"type": "integer"},
			"element": {"type": "integer", "description": "Row number [N] from the latest screenshot of this window."},
			"x": {"type": "number"}, "y": {"type": "number"},
			"to_x": {"type": "number"}, "to_y": {"type": "number"},
			"width": {"type": "number"}, "height": {"type": "number"},
			"text": {"type": "string"},
			"value": {"type": "string", "description": "set_value: new value."},
			"keys": {"type": "array", "items": {"type": "string"}, "description": "Pressed in order; an item may be a chord like 'cmd+s'."},
			"modifiers": {"type": "array", "items": {"type": "string", "enum": ["cmd","shift","option","ctrl","fn"]}},
			"button": {"type": "string", "enum": ["left","right","middle"]},
			"count": {"type": "integer", "description": "click: 2 = double, 3 = triple (pixel clicks)."},
			"direction": {"type": "string", "enum": ["up","down","left","right"]},
			"amount": {"type": "integer"},
			"menu": {"type": "array", "items": {"type": "string"}, "description": "select_menu path, e.g. ['File','Save…']."},
			"foreground": {"type": "boolean", "description": "Briefly bring the window forward to deliver input; last resort."},
			"expect": {"type": "array", "items": {"type": "object"}, "description": "verify predicates (see action list)."},
			"timeout_ms": {"type": "integer"},
			"include_screenshot": {"type": "boolean"},
			"on_screen_only": {"type": "boolean"},
			"query": {"type": "string", "description": "screenshot: only rows whose text contains this (case-insensitive; 'a|b' for either), plus their ancestors."},
			"max_elements": {"type": "integer", "description": "screenshot: tree row budget (default 800, max 3000)."},
			"tree_only": {"type": "boolean", "description": "screenshot: skip the image (cheaper re-reads)."},
			"no_readback": {"type": "boolean", "description": "Skip the automatic change report after input."},
			"snapshot": {"type": "string", "description": "With element: the snapshot id the row came from; refused if a newer screenshot replaced it."},
			"role": {"type": "string", "description": "Target an element by role instead of a row number: button, textfield, checkbox, link, menuitem… (with label; no screenshot needed)."},
			"label": {"type": "string", "description": "Target an element by its label text (exact match wins over substring, case-insensitive). With role and/or nth."},
			"nth": {"type": "integer", "description": "With role/label: 0-based pick when several elements match."},
			"ax_action": {"type": "string", "description": "click on an element: an action the row lists, e.g. press (default), show_menu, pick, confirm, cancel, open, show_alternate_ui, or a custom action name the row shows."},
			"by": {"type": "string", "enum": ["line","page"], "description": "scroll granularity (default line)."},
			"duration_ms": {"type": "integer", "description": "wait: how long, up to 10000 (default 1000)."},
			"display_id": {"type": "integer"},
			"name": {"type": "string", "description": "create_display: display name."}
		}
	}`)
}

func (computerCap) Execute(ctx context.Context, call *capabilities.Call) (*capabilities.Result, error) {
	if !ComputerUseEnabled() {
		return nil, errors.New("computer: unavailable (macOS only, and the pinned cua-driver must be installed)")
	}
	var req desktop.Request
	if err := json.Unmarshal(call.Args, &req); err != nil {
		return nil, fmt.Errorf("computer: parse args: %w", err)
	}
	// One conversation at the controls machine-wide; snapshots are scoped to it.
	req.Owner = fmt.Sprintf("%d/%s", os.Getpid(), call.ConversationID)
	s, err := sharedDesktop()
	if err != nil {
		return nil, err
	}
	r, err := s.Execute(ctx, req)
	if err != nil {
		return nil, fmt.Errorf("computer %s: %w", req.Action, err)
	}
	text := r.Text
	if r.Refused {
		text = "[refused]\n" + text
	}
	res := &capabilities.Result{Type: capabilities.ResultText, Text: text, Detail: req.Action}
	if len(r.Image) > 0 {
		res.Images = []llm.Block{{Type: llm.BlockImage, MediaType: r.ImageType, ImageData: desktop.EncodePNG(r.Image)}}
	}
	return res, nil
}
