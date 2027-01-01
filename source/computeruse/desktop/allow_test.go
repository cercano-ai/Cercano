package desktop

import (
	"context"
	"encoding/json"
	"fmt"
	"os"
	"reflect"
	"strings"
	"testing"
	"time"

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
		if gotTool == "" { // first call of the action; later ones are readbacks
			gotTool, gotArgs = tool, args
		}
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
		{Request{Action: "key", PID: 7, WindowID: 9, Keys: []string{"cmd", "s"}}, "press_key",
			map[string]any{"pid": int64(7), "window_id": int64(9), "key": "s", "modifiers": []string{"cmd"}}},
		{Request{Action: "set_value", PID: 7, WindowID: 9, Element: n(4), Value: str("Plain")}, "set_value",
			map[string]any{"pid": int64(7), "window_id": int64(9), "element_token": "s0000002a:4", "value": "Plain"}},
		{Request{Action: "drag", PID: 7, WindowID: 9, X: f(1), Y: f(2), ToX: f(3), ToY: f(4)}, "drag",
			map[string]any{"pid": int64(7), "window_id": int64(9), "from_x": 1.0, "from_y": 2.0, "to_x": 3.0, "to_y": 4.0, "delivery_mode": "foreground"}},
		{Request{Action: "select_menu", PID: 7, WindowID: 9, Menu: []string{"Format", "Make Plain Text"}}, "invoke_menu",
			map[string]any{"pid": int64(7), "window_id": int64(9), "path": []string{"Format", "Make Plain Text"}}},
		{Request{Action: "bring_to_front", PID: 7, WindowID: 9}, "bring_to_front",
			map[string]any{"pid": int64(7), "window_id": int64(9)}},
		{Request{Action: "set_window_frame", PID: 7, WindowID: 9, X: f(0), Y: f(25), Width: f(800), Height: f(600)}, "set_window_frame",
			map[string]any{"pid": int64(7), "window_id": int64(9), "x": 0.0, "y": 25.0, "width": 800.0, "height": 600.0}},
		{Request{Action: "double_click", PID: 7, WindowID: 9, Element: n(3)}, "click",
			map[string]any{"pid": int64(7), "window_id": int64(9), "element_token": "s0000002a:3", "count": 2}},
		{Request{Action: "right_click", PID: 7, WindowID: 9, Element: n(3)}, "click",
			map[string]any{"pid": int64(7), "window_id": int64(9), "element_token": "s0000002a:3", "button": "right"}},
		{Request{Action: "set_value", PID: 7, WindowID: 9, Element: n(4), Value: str("x"), Foreground: true}, "set_value",
			map[string]any{"pid": int64(7), "window_id": int64(9), "element_token": "s0000002a:4", "value": "x"}},
		{Request{Action: "screen_size"}, "get_desktop_state", map[string]any{"metadata_only": "display"}},
		{Request{Action: "cursor_position"}, "get_desktop_state", map[string]any{"metadata_only": "pointer"}},
		{Request{Action: "verify", PID: 7, WindowID: 9, Expect: json.RawMessage(`[{"window":{"exists":true}}]`), TimeoutMS: 500}, "verify_state",
			map[string]any{"pid": int64(7), "window_id": int64(9), "expect": json.RawMessage(`[{"window":{"exists":true}}]`), "timeout_ms": 500}},
		{Request{Action: "launch_app", BundleID: "com.apple.TextEdit", URLs: []string{"/tmp/x.txt"}}, "launch_app",
			map[string]any{"bundle_id": "com.apple.TextEdit", "urls": []string{"/tmp/x.txt"}}},
		{Request{Action: "status"}, "check_permissions", map[string]any{"prompt": false}},
		{Request{Action: "create_display", Width: f(1280), Height: f(800)}, "agent_display",
			map[string]any{"action": "create", "width": 1280, "height": 800}},
		{Request{Action: "kill_app", PID: 7}, "kill_app", map[string]any{"pid": int64(7)}},
		{Request{Action: "move_cursor", X: f(5), Y: f(6)}, "click", map[string]any{"scope": "desktop", "button": "none", "x": 5.0, "y": 6.0}},
		{Request{Action: "click", PID: 7, WindowID: 9, Element: n(5), AXAction: "show_alternate_ui"}, "click",
			map[string]any{"pid": int64(7), "window_id": int64(9), "element_token": "s0000002a:5", "action": "show_alternate_ui"}},
		{Request{Action: "scroll", PID: 7, WindowID: 9, Element: n(1), Direction: "down", By: "page"}, "scroll",
			map[string]any{"pid": int64(7), "window_id": int64(9), "element_token": "s0000002a:1", "direction": "down", "by": "page"}},
		// Role/label targets go through a single host-built run_steps step,
		// pinned to the checked pid and window.
		{Request{Action: "click", PID: 7, WindowID: 9, Role: "button", Label: "Save", Nth: n(1), TimeoutMS: 5000}, "run_steps",
			map[string]any{"pid": int64(7), "window_id": int64(9), "steps": []any{map[string]any{"tool": "click", "timeout_ms": 5000,
				"args": map[string]any{"role": "button", "name": "Save", "nth": 1}}}}},
		{Request{Action: "set_value", PID: 7, WindowID: 9, Role: "textfield", Label: "Name", Value: str("x")}, "run_steps",
			map[string]any{"pid": int64(7), "window_id": int64(9), "steps": []any{map[string]any{"tool": "set_value",
				"args": map[string]any{"role": "textfield", "name": "Name", "value": "x"}}}}},
		{Request{Action: "type", PID: 7, WindowID: 9, Label: "Search", Text: "hi", Foreground: true}, "run_steps",
			map[string]any{"pid": int64(7), "window_id": int64(9), "steps": []any{map[string]any{"tool": "type_text",
				"args": map[string]any{"name": "Search", "text": "hi", "delivery_mode": "foreground"}}}}},
	}
	for _, c := range cases {
		gotTool, gotArgs = "", nil
		if _, err := s.Execute(ctx, c.req); err != nil {
			t.Errorf("%s: %v", c.req.Action, err)
			continue
		}
		c.args["session"] = labelFor(fmt.Sprintf("%d/", os.Getpid()))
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

func TestKeyPresses(t *testing.T) {
	for _, c := range []struct {
		in   []string
		want [][]string
	}{
		{[]string{"return"}, [][]string{{"return"}}},
		{[]string{"cmd", "s"}, [][]string{{"cmd", "s"}}},                   // legacy chord
		{[]string{"cmd", "shift", "g"}, [][]string{{"cmd", "shift", "g"}}}, // legacy chord
		{[]string{"1", ".", "5", "+", "2", "="}, [][]string{{"1"}, {"."}, {"5"}, {"+"}, {"2"}, {"="}}},
		{[]string{"cmd+a", "delete"}, [][]string{{"cmd", "a"}, {"delete"}}},
		{[]string{"cmd++"}, [][]string{{"cmd", "+"}}},
		{[]string{"escape", "cmd+up"}, [][]string{{"escape"}, {"cmd", "up"}}},
	} {
		got, err := keyPresses(c.in)
		if err != nil || !reflect.DeepEqual(got, c.want) {
			t.Errorf("keyPresses(%q) = %q, %v; want %q", c.in, got, err, c.want)
		}
	}
	for _, bad := range [][]string{nil, {""}, {"cmd+"}, {"+cmd"}} {
		if _, err := keyPresses(bad); err == nil {
			t.Errorf("keyPresses(%q): want error", bad)
		}
	}
}

// A key sequence is sent press by press, in order, and stops at a refusal.
func TestKeySequenceAndStaleRowsAndBounds(t *testing.T) {
	s := NewSession("/nonexistent/cua-driver")
	png := make([]byte, 24)
	copy(png, "\x89PNG")
	png[19], png[23] = 200, 100 // 200 x 100 pixels
	var calls []string
	refuseAt, reads := "", 0
	s.callHook = func(tool string, args map[string]any) (*mcp.CallToolResult, error) {
		if tool == "get_window_state" {
			reads++
			return &mcp.CallToolResult{
				Content:           []mcp.Content{&mcp.ImageContent{MIMEType: "image/png", Data: png}},
				StructuredContent: map[string]any{"snapshot_id": fmt.Sprintf("s%08x", reads)},
			}, nil
		}
		name := fmt.Sprint(args["key"], args["modifiers"])
		calls = append(calls, tool+":"+name)
		if name == refuseAt {
			return &mcp.CallToolResult{IsError: true, Content: []mcp.Content{&mcp.TextContent{Text: "nope"}}}, nil
		}
		return &mcp.CallToolResult{StructuredContent: map[string]any{"effect": "unverifiable"}}, nil
	}
	ctx := context.Background()
	r, err := s.Execute(ctx, Request{Action: "key", PID: 1, WindowID: 2, Keys: []string{"1", "+", "cmd+a"}})
	want := []string{"press_key:1<nil>", "press_key:+<nil>", "press_key:a[cmd]"}
	if err != nil || r.Refused || !reflect.DeepEqual(calls, want) {
		t.Fatalf("sequence: %v %+v calls=%q", err, r, calls)
	}
	calls, refuseAt = nil, "+<nil>"
	r, _ = s.Execute(ctx, Request{Action: "key", PID: 1, Keys: []string{"1", "+", "2"}})
	if !r.Refused || len(calls) != 2 || !strings.Contains(r.Text, "press 2 of 3") {
		t.Fatalf("stop at refusal: %+v calls=%q", r, calls)
	}

	first, _ := s.Execute(ctx, Request{Action: "screenshot", PID: 1, WindowID: 2})
	s.Execute(ctx, Request{Action: "screenshot", PID: 1, WindowID: 2})
	if _, err := s.Execute(ctx, Request{Action: "click", PID: 1, WindowID: 2, Element: n(3), Snapshot: first.Snapshot}); err == nil || !strings.Contains(err.Error(), "stale row") {
		t.Errorf("stale snapshot: want refusal, got %v", err)
	}
	if _, err := s.Execute(ctx, Request{Action: "click", PID: 1, WindowID: 2, X: f(250), Y: f(10)}); err == nil || !strings.Contains(err.Error(), "200×100") {
		t.Errorf("out-of-bounds click: got %v", err)
	}
	if r, _ := s.Execute(ctx, Request{Action: "drag", PID: 1, WindowID: 2, X: f(10), Y: f(10), ToX: f(10), ToY: f(150)}); !r.Refused {
		t.Errorf("out-of-bounds drag: want refusal, got %+v", r)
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

func TestNewTargetsAndWait(t *testing.T) {
	s := NewSession("/nonexistent/cua-driver")
	var calls []string
	stepStatus := "ok"
	s.callHook = func(tool string, args map[string]any) (*mcp.CallToolResult, error) {
		calls = append(calls, tool)
		if tool == "run_steps" {
			return &mcp.CallToolResult{
				Content:           []mcp.Content{&mcp.TextContent{Text: "step 1: " + stepStatus}},
				StructuredContent: map[string]any{"steps": []any{map[string]any{"status": stepStatus}}},
			}, nil
		}
		return &mcp.CallToolResult{
			Content:           []mcp.Content{&mcp.TextContent{Text: "+ [9] AXStaticText \"Loaded\" snapshot_id=s0000002b"}},
			StructuredContent: map[string]any{"snapshot_id": "s0000002b"},
		}, nil
	}
	ctx := context.Background()
	bad := []Request{
		{Action: "click", PID: 7, WindowID: 9, Role: "button", Element: n(1)},           // two targets
		{Action: "click", PID: 7, Role: "button"},                                       // no window
		{Action: "click", PID: 7, WindowID: 9, X: f(1), Y: f(1), AXAction: "show_menu"}, // ax_action on pixels
		{Action: "click", PID: 7, WindowID: 9, Role: "button", Nth: n(-1)},
		{Action: "scroll", PID: 7, WindowID: 9, Role: "list", Direction: "down", By: "screen"},
		{Action: "key", PID: 7, WindowID: 9, Role: "textfield", Keys: []string{"a"}},
		{Action: "wait", DurationMS: 60000},
	}
	for _, r := range bad {
		if _, err := s.Execute(ctx, r); err == nil {
			t.Errorf("%+v: want error", r)
		}
	}
	if len(calls) != 0 {
		t.Fatalf("malformed requests reached the driver: %v", calls)
	}

	// A step that failed inside run_steps (element not found) is a refusal.
	stepStatus = "no element matches role=button name=Nope"
	res, err := s.Execute(ctx, Request{Action: "click", PID: 7, WindowID: 9, Role: "button", Label: "Nope"})
	if err != nil || !res.Refused {
		t.Fatalf("failed step: want refusal, got err=%v %+v", err, res)
	}
	stepStatus = "ok"
	if res, err := s.Execute(ctx, Request{Action: "click", PID: 7, WindowID: 9, Role: "button", Label: "Save"}); err != nil || res.Refused {
		t.Fatalf("named click: err=%v %+v", err, res)
	}

	// wait: R tier, no driver call by itself; after a screenshot the change
	// report says what changed meanwhile, without the "did not land" hint.
	if ActionTier("wait") != TierRead {
		t.Fatal("wait must be read-only")
	}
	calls = nil
	start := time.Now()
	res, err = s.Execute(ctx, Request{Action: "wait", DurationMS: 50})
	if err != nil || time.Since(start) < 50*time.Millisecond || len(calls) != 0 || !strings.Contains(res.Text, "Waited") {
		t.Fatalf("plain wait: err=%v calls=%v %+v", err, calls, res)
	}
	if _, err := s.Execute(ctx, Request{Action: "screenshot", PID: 7, WindowID: 9}); err != nil {
		t.Fatal(err)
	}
	res, err = s.Execute(ctx, Request{Action: "wait", PID: 7, WindowID: 9, DurationMS: 10})
	if err != nil || !strings.Contains(res.Text, "Loaded") || strings.Contains(res.Text, "did not land") {
		t.Fatalf("wait readback: err=%v %q", err, res.Text)
	}
	cctx, cancel := context.WithCancel(ctx)
	cancel()
	if _, err := s.Execute(cctx, Request{Action: "wait", DurationMS: 5000}); err == nil {
		t.Fatal("cancelled wait should return the context error")
	}
}

func TestCannotCompleteIsUncertainNotRefused(t *testing.T) {
	s := NewSession("/nonexistent/cua-driver")
	var calls []string
	s.callHook = func(tool string, args map[string]any) (*mcp.CallToolResult, error) {
		calls = append(calls, tool)
		if tool == "click" {
			return &mcp.CallToolResult{IsError: true, Content: []mcp.Content{&mcp.TextContent{Text: "AXPress failed: -25205"}}}, nil
		}
		return &mcp.CallToolResult{
			Content:           []mcp.Content{&mcp.TextContent{Text: "- [12] AXSheet snapshot_id=s0000002b"}},
			StructuredContent: map[string]any{"snapshot_id": "s0000002b"},
		}, nil
	}
	ctx := context.Background()
	if _, err := s.Execute(ctx, Request{Action: "screenshot", PID: 7, WindowID: 9}); err != nil {
		t.Fatal(err)
	}
	calls = nil
	res, err := s.Execute(ctx, Request{Action: "click", PID: 7, WindowID: 9, Element: n(4)})
	if err != nil || res.Refused || !strings.Contains(res.Text, "uncertain") || !strings.Contains(res.Text, "AXSheet") {
		t.Fatalf("want uncertain result with change report, got err=%v %+v", err, res)
	}
	if len(calls) != 2 || calls[1] != "get_window_state" {
		t.Fatalf("want click then readback, got %v", calls)
	}
	// Other refusals stay refusals.
	s.callHook = func(tool string, args map[string]any) (*mcp.CallToolResult, error) {
		return &mcp.CallToolResult{IsError: true, Content: []mcp.Content{&mcp.TextContent{Text: "AXShowAlternateUI failed: -25206"}}}, nil
	}
	if res, _ := s.Execute(ctx, Request{Action: "click", PID: 7, WindowID: 9, Element: n(4), AXAction: "show_alternate_ui"}); !res.Refused {
		t.Fatalf("-25206 must stay a refusal: %+v", res)
	}
}

func TestNamedActionOnUnreadWindowObserves(t *testing.T) {
	s := NewSession("/nonexistent/cua-driver")
	var calls []string
	var stepArgs map[string]any
	s.callHook = func(tool string, args map[string]any) (*mcp.CallToolResult, error) {
		calls = append(calls, tool)
		if tool == "run_steps" {
			stepArgs = args
			text := "run_steps: 1/1 steps ok\n1. click ok"
			if _, ok := args["observe"]; ok {
				text += "\nwindow_id=9 pid=7 snapshot_id=s0000003c\n~ AXStaticText = \"7\" (Edit field)"
			}
			return &mcp.CallToolResult{Content: []mcp.Content{&mcp.TextContent{Text: text}}}, nil
		}
		return &mcp.CallToolResult{
			Content:           []mcp.Content{&mcp.TextContent{Text: "~ [3] AXStaticText snapshot_id=s0000003d"}},
			StructuredContent: map[string]any{"snapshot_id": "s0000003d"},
		}, nil
	}
	ctx := context.Background()
	res, err := s.Execute(ctx, Request{Action: "click", PID: 7, WindowID: 9, Role: "button", Label: "7"})
	if err != nil || res.Refused || !strings.Contains(res.Text, "Edit field") || !strings.Contains(res.Text, "s0000003c") {
		t.Fatalf("first named click: err=%v %+v", err, res)
	}
	if _, ok := stepArgs["observe"]; !ok || len(calls) != 1 {
		t.Fatalf("want one run_steps with observe, got %v %v", calls, stepArgs)
	}
	// The observed snapshot is now the window's latest read: its rows work,
	// and the next named action uses the normal diff readback instead.
	if _, err := s.Execute(ctx, Request{Action: "click", PID: 7, WindowID: 9, Element: n(3), Snapshot: "s0000003c", NoReadback: true}); err != nil {
		t.Fatal(err)
	}
	calls = nil
	res, err = s.Execute(ctx, Request{Action: "click", PID: 7, WindowID: 9, Role: "button", Label: "6"})
	if _, ok := stepArgs["observe"]; ok || err != nil || len(calls) != 2 || calls[1] != "get_window_state" {
		t.Fatalf("second named click: want run_steps then readback, got %v observe=%v err=%v", calls, stepArgs["observe"], err)
	}
}
