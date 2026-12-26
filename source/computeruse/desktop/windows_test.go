package desktop

import (
	"bytes"
	"context"
	"image"
	"image/color"
	"image/jpeg"
	"image/png"
	"strings"
	"testing"

	"github.com/modelcontextprotocol/go-sdk/mcp"
)

func pngOf(t *testing.T, w, h int, fill func(x, y int) color.Color) []byte {
	t.Helper()
	img := image.NewRGBA(image.Rect(0, 0, w, h))
	for y := 0; y < h; y++ {
		for x := 0; x < w; x++ {
			img.Set(x, y, fill(x, y))
		}
	}
	var b bytes.Buffer
	if err := png.Encode(&b, img); err != nil {
		t.Fatal(err)
	}
	return b.Bytes()
}

func windowList(recs ...map[string]any) *mcp.CallToolResult {
	arr := make([]any, len(recs))
	for i, r := range recs {
		arr[i] = r
	}
	return &mcp.CallToolResult{
		Content:           []mcp.Content{&mcp.TextContent{Text: "raw"}},
		StructuredContent: map[string]any{"windows": arr},
	}
}

func TestZoomCropsFullResolutionCapture(t *testing.T) {
	s := NewSession("/nonexistent/cua-driver")
	small := pngOf(t, 100, 50, func(x, y int) color.Color { return color.White })
	// Full resolution is 4x; the target region is red there.
	big := pngOf(t, 400, 200, func(x, y int) color.Color {
		if x >= 200 && x < 280 && y >= 80 && y < 120 {
			return color.RGBA{255, 0, 0, 255}
		}
		return color.White
	})
	var zoomArgs map[string]any
	s.callHook = func(tool string, args map[string]any) (*mcp.CallToolResult, error) {
		img := small
		if args["display_only"] == true {
			zoomArgs, img = args, big
		}
		return &mcp.CallToolResult{
			Content:           []mcp.Content{&mcp.ImageContent{MIMEType: "image/png", Data: img}},
			StructuredContent: map[string]any{"snapshot_id": "s00000001"},
		}, nil
	}
	ctx := context.Background()
	x1, y1, x2, y2 := 50.0, 20.0, 70.0, 30.0
	if res, _ := s.Execute(ctx, Request{Action: "zoom", PID: 7, WindowID: 9, X: &x1, Y: &y1, ToX: &x2, ToY: &y2}); !res.Refused {
		t.Fatal("zoom before any screenshot must be refused")
	}
	if _, err := s.Execute(ctx, Request{Action: "screenshot", PID: 7, WindowID: 9}); err != nil {
		t.Fatal(err)
	}
	res, err := s.Execute(ctx, Request{Action: "zoom", PID: 7, WindowID: 9, X: &x1, Y: &y1, ToX: &x2, ToY: &y2})
	if err != nil || res.Refused || res.ImageType != "image/jpeg" {
		t.Fatalf("zoom: err=%v %+v", err, res.Text)
	}
	if zoomArgs["max_image_dimension"] != 0 || zoomArgs["include_accessibility_tree"] != false {
		t.Fatalf("zoom capture args: %v", zoomArgs)
	}
	img, err := jpeg.Decode(bytes.NewReader(res.Image))
	if err != nil {
		t.Fatal(err)
	}
	// Region 20x10 screenshot px, +20% padding each side = 28x14, x4 = 112x56.
	if b := img.Bounds(); b.Dx() != 112 || b.Dy() != 56 {
		t.Fatalf("crop size %v", b)
	}
	if r, g, _, _ := img.At(56, 28).RGBA(); r < 0xc000 || g > 0x4000 {
		t.Fatalf("crop centre should be red, got r=%x g=%x", r, g)
	}
}

func TestListWindowsIsCompact(t *testing.T) {
	text, ok := formatWindows(windowList(
		map[string]any{"window_id": 11.0, "pid": 5.0, "app_name": "Preview", "title": "Employee Handbook.pdf – Page 16 of 238", "is_on_screen": true,
			"bounds": map[string]any{"x": 0.0, "y": 25.0, "width": 800.0, "height": 600.0}},
		map[string]any{"window_id": 12.0, "pid": 6.0, "app_name": "Google Chrome", "title": "", "is_on_screen": true},
		map[string]any{"window_id": 13.0, "pid": 6.0, "app_name": "Google Chrome", "title": "", "is_on_screen": false},
		map[string]any{"window_id": 14.0, "pid": 1.0, "app_name": "Control Center", "title": "x", "kind": "window_sharing_indicator"},
	))
	if !ok || !strings.Contains(text, `"Employee Handbook.pdf – Page 16 of 238" at x=0 y=25 800×600`) ||
		!strings.Contains(text, "2 untitled window(s) of Google Chrome") || strings.Contains(text, "Control Center") {
		t.Fatalf("list:\n%s", text)
	}
	if _, ok := formatWindows(&mcp.CallToolResult{Content: []mcp.Content{&mcp.TextContent{Text: "plain"}}}); ok {
		t.Fatal("unknown shape must fall back to the driver's text")
	}
}

func TestSetWindowFrameReportsWhereItLanded(t *testing.T) {
	s := NewSession("/nonexistent/cua-driver")
	at := map[string]any{"x": 947.0, "y": 25.0, "width": 1152.0, "height": 700.0}
	settle := true
	s.callHook = func(tool string, args map[string]any) (*mcp.CallToolResult, error) {
		switch tool {
		case "set_window_frame":
			if settle {
				return &mcp.CallToolResult{IsError: true, Content: []mcp.Content{&mcp.TextContent{Text: "the window frame did not settle at the requested geometry"}}}, nil
			}
			return &mcp.CallToolResult{Content: []mcp.Content{&mcp.TextContent{Text: "ok"}}}, nil
		case "list_windows":
			return windowList(map[string]any{"window_id": 9.0, "pid": 7.0, "title": "w", "bounds": at}), nil
		}
		return &mcp.CallToolResult{Content: []mcp.Content{&mcp.TextContent{Text: "ok"}}}, nil
	}
	ctx := context.Background()
	x, y, w, h := 1152.0, 25.0, 1152.0, 700.0
	req := Request{Action: "set_window_frame", PID: 7, WindowID: 9, X: &x, Y: &y, Width: &w, Height: &h}
	res, _ := s.Execute(ctx, req)
	if !res.Refused || !strings.Contains(res.Text, "now at x=947") || !strings.Contains(res.Text, "display") {
		t.Fatalf("moved window: %+v", res)
	}
	// Driver gave up waiting but the window did arrive: success.
	at["x"] = 1152.0
	res, _ = s.Execute(ctx, req)
	if res.Refused || !strings.Contains(res.Text, "reached the requested frame") {
		t.Fatalf("late settle: %+v", res)
	}
	// Driver says ok but the window is elsewhere: refused with the truth.
	settle, at["x"] = false, 900.0
	if res, _ = s.Execute(ctx, req); !res.Refused {
		t.Fatalf("silent misplacement: %+v", res)
	}
}

func TestBringToFrontUnverifiedIsNotAFailure(t *testing.T) {
	s := NewSession("/nonexistent/cua-driver")
	s.callHook = func(tool string, args map[string]any) (*mcp.CallToolResult, error) {
		return &mcp.CallToolResult{IsError: true, Content: []mcp.Content{&mcp.TextContent{Text: "app activated but window not verified as the frontmost window"}}}, nil
	}
	res, err := s.Execute(context.Background(), Request{Action: "bring_to_front", PID: 7, WindowID: 9})
	if err != nil || res.Refused || !strings.Contains(res.Text, "activated") {
		t.Fatalf("%v %+v", err, res)
	}
}
