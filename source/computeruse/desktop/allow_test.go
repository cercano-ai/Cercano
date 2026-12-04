package desktop

import (
	"context"
	"encoding/json"
	"os"
	"reflect"
	"strings"
	"testing"

	"github.com/modelcontextprotocol/go-sdk/mcp"
)

func TestAppNameFromPath(t *testing.T) {
	for in, want := range map[string]string{
		"/System/Applications/Calculator.app/Contents/MacOS/Calculator":                                         "Calculator",
		"/Applications/Google Chrome.app/Contents/Frameworks/Helpers/Google Chrome Helper.app/Contents/MacOS/x": "Google Chrome",
		"/usr/bin/python3": "python3",
	} {
		if got := appNameFromPath(in); got != want {
			t.Errorf("appNameFromPath(%q) = %q, want %q", in, got, want)
		}
	}
}

func f(v float64) *float64 { return &v }
func n(v int) *int         { return &v }
func str(v string) *string { return &v }

// The allowlist refuses before any driver is started (driver path is bogus).
func TestRestrictToAppsRefusesOtherApps(t *testing.T) {
	s := NewSession("/nonexistent/cua-driver")
	s.RestrictToApps([]string{"Calculator", "TextEdit.app"})
	self := int64(os.Getpid()) // the test binary: not an allowed app
	for _, r := range []Request{
		{Action: "screenshot", PID: self, WindowID: 1},
		{Action: "click", PID: self, WindowID: 1, Element: n(1)},
		{Action: "type", PID: self, Text: "x"},
		{Action: "key", PID: self, Keys: []string{"return"}},
		{Action: "bring_to_front", PID: self},
		{Action: "kill_app", PID: self},
		{Action: "verify", PID: self, WindowID: 1, Expect: json.RawMessage(`[{"window":{"exists":true}}]`)},
		{Action: "launch_app", App: "Messages"},
		{Action: "launch_app", BundleID: "com.tinyspeck.slackmacgap"},
		{Action: "desktop_screenshot"},
		{Action: "clipboard_read"},
		{Action: "move_cursor", X: f(1), Y: f(1)},
	} {
		res, err := s.Execute(context.Background(), r)
		if err != nil || !res.Refused {
			t.Errorf("%s: want refusal, got err=%v result=%+v", r.Action, err, res)
		}
	}
	if s.conn != nil || s.daemon != nil {
		t.Fatal("refusals must not start the driver")
	}
}

// Translation: each Cercano action reaches the right driver tool with exactly
// the expected arguments.
func TestExecuteTranslation(t *testing.T) {
	s := NewSession("/nonexistent/cua-driver")
	var gotTool string
	var gotArgs map[string]any
	s.callHook = func(tool string, args map[string]any) (*mcp.CallToolResult, error) {
		gotTool, gotArgs = tool, args
		return &mcp.CallToolResult{
			Content:           []mcp.Content{&mcp.TextContent{Text: "ok snapshot_id=s0000002a"}},
			StructuredContent: map[string]any{"snapshot_id": "s0000002a", "capture_id": "cap1"},
		}, nil
	}
	ctx := context.Background()
	// Observe first so element rows and capture ids resolve.
	if _, err := s.Execute(ctx, Request{Action: "screenshot", PID: 7, WindowID: 9}); err != nil {
		t.Fatal(err)
	}
	cases := []struct {
		req  Request
		tool string
		args map[string]any
	}{
		{Request{Action: "click", PID: 7, WindowID: 9, Element: n(3)}, "click",
			map[string]any{"pid": int64(7), "window_id": int64(9), "element_token": "s0000002a:3"}},
		{Request{Action: "click", PID: 7, WindowID: 9, X: f(10), Y: f(20), Count: 3, Modifiers: []string{"cmd"}, Foreground: true}, "click",
			map[string]any{"pid": int64(7), "window_id": int64(9), "x": 10.0, "y": 20.0, "count": 3, "modifier": []string{"cmd"}, "delivery_mode": "foreground"}},
		{Request{Action: "type", PID: 7, WindowID: 9, Element: n(2), Text: "hi"}, "type_text",
			map[string]any{"pid": int64(7), "window_id": int64(9), "element_token": "s0000002a:2", "text": "hi"}},
		{Request{Action: "key", PID: 7, Keys: []string{"return"}, Modifiers: []string{"shift"}}, "press_key",
			map[string]any{"pid": int64(7), "key": "return", "modifiers": []string{"shift"}}},
		{Request{Action: "key", PID: 7, WindowID: 9, Keys: []string{"cmd", "s"}}, "hotkey",
			map[string]any{"pid": int64(7), "window_id": int64(9), "keys": []string{"cmd", "s"}}},
		{Request{Action: "set_value", PID: 7, WindowID: 9, Element: n(4), Value: str("Plain")}, "set_value",
			map[string]any{"pid": int64(7), "window_id": int64(9), "element_token": "s0000002a:4", "value": "Plain"}},
		{Request{Action: "drag", PID: 7, WindowID: 9, X: f(1), Y: f(2), ToX: f(3), ToY: f(4)}, "drag",
			map[string]any{"pid": int64(7), "window_id": int64(9), "from_x": 1.0, "from_y": 2.0, "to_x": 3.0, "to_y": 4.0}},
		{Request{Action: "select_menu", PID: 7, WindowID: 9, Menu: []string{"Format", "Make Plain Text"}}, "invoke_menu",
			map[string]any{"pid": int64(7), "window_id": int64(9), "path": []string{"Format", "Make Plain Text"}}},
		{Request{Action: "bring_to_front", PID: 7, WindowID: 9}, "bring_to_front",
			map[string]any{"pid": int64(7), "window_id": int64(9)}},
		{Request{Action: "set_window_frame", PID: 7, WindowID: 9, X: f(0), Y: f(25), Width: f(800), Height: f(600)}, "set_window_frame",
			map[string]any{"pid": int64(7), "window_id": int64(9), "x": 0.0, "y": 25.0, "width": 800.0, "height": 600.0}},
		{Request{Action: "zoom", PID: 7, WindowID: 9, X: f(1), Y: f(2), ToX: f(3), ToY: f(4)}, "zoom",
			map[string]any{"pid": int64(7), "window_id": int64(9), "x1": 1.0, "y1": 2.0, "x2": 3.0, "y2": 4.0}},
		{Request{Action: "read_page", PID: 7, WindowID: 9, Mode: "dom", Selector: "a"}, "page",
			map[string]any{"pid": int64(7), "window_id": int64(9), "action": "query_dom", "css_selector": "a"}},
		{Request{Action: "verify", PID: 7, WindowID: 9, Expect: json.RawMessage(`[{"window":{"exists":true}}]`), TimeoutMS: 500}, "verify_state",
			map[string]any{"pid": int64(7), "window_id": int64(9), "expect": json.RawMessage(`[{"window":{"exists":true}}]`), "timeout_ms": 500}},
		{Request{Action: "launch_app", BundleID: "com.apple.TextEdit", URLs: []string{"/tmp/x.txt"}}, "launch_app",
			map[string]any{"bundle_id": "com.apple.TextEdit", "urls": []string{"/tmp/x.txt"}}},
		{Request{Action: "status"}, "check_permissions", map[string]any{"prompt": false}},
		{Request{Action: "create_display", Width: f(1280), Height: f(800)}, "agent_display",
			map[string]any{"action": "create", "width": 1280, "height": 800}},
		{Request{Action: "kill_app", PID: 7}, "kill_app", map[string]any{"pid": int64(7)}},
		{Request{Action: "move_cursor", X: f(5), Y: f(6)}, "move_cursor", map[string]any{"scope": "desktop", "x": 5.0, "y": 6.0}},
	}
	for _, c := range cases {
		if _, err := s.Execute(ctx, c.req); err != nil {
			t.Errorf("%s: %v", c.req.Action, err)
			continue
		}
		c.args["session"] = sessionLabel
		if gotTool != c.tool || !reflect.DeepEqual(gotArgs, c.args) {
			t.Errorf("%s:\n got %s %#v\nwant %s %#v", c.req.Action, gotTool, gotArgs, c.tool, c.args)
		}
	}
}

func TestObserveOptions(t *testing.T) {
	s := NewSession("/nonexistent/cua-driver")
	var got map[string]any
	text := "tree"
	s.callHook = func(tool string, args map[string]any) (*mcp.CallToolResult, error) {
		got = args
		return &mcp.CallToolResult{
			Content:           []mcp.Content{&mcp.TextContent{Text: text}},
			StructuredContent: map[string]any{"snapshot_id": "s00000001", "truncated": true},
		}, nil
	}
	ctx := context.Background()
	r, _ := s.Execute(ctx, Request{Action: "screenshot", PID: 1, WindowID: 2})
	if got["max_elements"] != defaultMaxElements || got["query"] != nil || got["include_screenshot"] != nil {
		t.Errorf("defaults: %#v", got)
	}
	if !strings.Contains(r.Text, "query:") {
		t.Errorf("truncation hint missing: %q", r.Text)
	}
	s.Execute(ctx, Request{Action: "screenshot", PID: 1, WindowID: 2, Query: "Save|Name", MaxElements: 99999, TreeOnly: true})
	if got["max_elements"] != maxMaxElements || got["query"] != "Save|Name" || got["include_screenshot"] != false {
		t.Errorf("options: %#v", got)
	}
}

func TestUnverifiableIsExplained(t *testing.T) {
	r := outcome(&mcp.CallToolResult{
		Content:           []mcp.Content{&mcp.TextContent{Text: "Pressed 7."}},
		StructuredContent: map[string]any{"effect": "unverifiable"},
	})
	if r.Refused || !strings.Contains(r.Text, "delivered") || !strings.Contains(r.Text, "before retrying") {
		t.Errorf("got %+v", r)
	}
}

func TestEveryActionHasATier(t *testing.T) {
	seen := map[string]bool{}
	for _, a := range Actions {
		if seen[a.Name] || (a.Tier != TierRead && a.Tier != TierChange && a.Tier != TierDanger) {
			t.Errorf("bad catalogue entry %+v", a)
		}
		seen[a.Name] = true
	}
	if ActionTier("nope") != TierChange || ActionTier("kill_app") != TierDanger || ActionTier("screenshot") != TierRead {
		t.Error("tier lookup wrong")
	}
}
