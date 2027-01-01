package desktop

import (
	"bytes"
	"context"
	"errors"
	"fmt"
	"image"
	"image/jpeg"
	_ "image/png" // decode driver screenshots
	"math"
	"strings"

	"github.com/modelcontextprotocol/go-sdk/mcp"
)

// windowRecord is one list_windows entry, as far as we use it.
type windowRecord struct {
	id, pid    int64
	app, title string
	kind       string
	onScreen   bool
	x, y, w, h float64
	hasFrame   bool
}

// windowRecords finds the per-window records in a list_windows reply: the
// first array of objects that carry a window_id, wherever it sits.
func windowRecords(res *mcp.CallToolResult) []windowRecord {
	var found []any
	var walk func(v any)
	walk = func(v any) {
		if found != nil {
			return
		}
		switch t := v.(type) {
		case map[string]any:
			for _, c := range t {
				walk(c)
			}
		case []any:
			if len(t) > 0 {
				if m, ok := t[0].(map[string]any); ok {
					if _, ok := m["window_id"]; ok {
						found = t
						return
					}
				}
			}
			for _, c := range t {
				walk(c)
			}
		}
	}
	m := structured(res)
	if m == nil {
		return nil
	}
	walk(m)
	var out []windowRecord
	for _, e := range found {
		m, ok := e.(map[string]any)
		if !ok {
			continue
		}
		w := windowRecord{id: toInt(m["window_id"]), pid: toInt(m["pid"])}
		w.app, _ = m["app_name"].(string)
		w.title, _ = m["title"].(string)
		w.kind, _ = m["kind"].(string)
		w.onScreen, _ = m["is_on_screen"].(bool)
		if b, ok := m["bounds"].(map[string]any); ok {
			w.x, w.y = toFloat(b["x"]), toFloat(b["y"])
			w.w, w.h = toFloat(b["width"]), toFloat(b["height"])
			w.hasFrame = true
		}
		out = append(out, w)
	}
	return out
}

func toFloat(v any) float64 {
	switch n := v.(type) {
	case float64:
		return n
	case int:
		return float64(n)
	case int64:
		return float64(n)
	}
	return 0
}

func toInt(v any) int64 { return int64(toFloat(v)) }

// formatWindows renders list_windows compactly: real windows first, with
// exact titles and frames; capture indicators and passive popups dropped;
// untitled windows (helpers, leftovers) summarised instead of listed one by
// one. ok is false when the reply has no records we understand.
func formatWindows(res *mcp.CallToolResult) (string, bool) {
	recs := windowRecords(res)
	if len(recs) == 0 {
		return "", false
	}
	var b strings.Builder
	untitled := map[string]int{}
	listed := 0
	for _, w := range recs {
		if w.kind == "window_sharing_indicator" || w.kind == "passive_popup" {
			continue
		}
		if strings.TrimSpace(w.title) == "" {
			untitled[fmt.Sprintf("%s (pid %d)", w.app, w.pid)]++
			continue
		}
		state := "on screen"
		if !w.onScreen {
			state = "off screen (minimized, hidden or another Space)"
		}
		fmt.Fprintf(&b, "pid=%d window_id=%d %s %q", w.pid, w.id, w.app, w.title)
		if w.hasFrame {
			fmt.Fprintf(&b, " at x=%.0f y=%.0f %.0f×%.0f", w.x, w.y, w.w, w.h)
		}
		fmt.Fprintf(&b, ", %s\n", state)
		listed++
	}
	for app, n := range untitled {
		fmt.Fprintf(&b, "(%d untitled window(s) of %s not listed: usually helper or leftover windows; list_windows with pid shows them)\n", n, app)
	}
	if listed == 0 && len(untitled) == 0 {
		b.WriteString("no windows\n")
	}
	b.WriteString("(frames are desktop points, the units set_window_frame takes)")
	return b.String(), true
}

// frameReadback reports where the window actually is after set_window_frame,
// independently of the driver's verdict, and explains a mismatch. A frame
// that landed where asked is a success even if the driver said it did not
// settle in time. Caller holds s.mu.
func (s *Session) frameReadback(ctx context.Context, r Request, out *Result) {
	res, err := s.call(ctx, "list_windows", map[string]any{"pid": r.PID, "session": labelFor(r.Owner)}, defaultTimeout)
	if err != nil {
		return
	}
	for _, w := range windowRecords(res) {
		if w.id != r.WindowID || !w.hasFrame {
			continue
		}
		const tol = 4.0
		near := func(a, b float64) bool { return math.Abs(a-b) <= tol }
		posOK, sizeOK := near(w.x, *r.X) && near(w.y, *r.Y), near(w.w, *r.Width) && near(w.h, *r.Height)
		now := fmt.Sprintf("window is now at x=%.0f y=%.0f %.0f×%.0f (asked x=%.0f y=%.0f %.0f×%.0f)", w.x, w.y, w.w, w.h, *r.X, *r.Y, *r.Width, *r.Height)
		switch {
		case posOK && sizeOK:
			if out.Refused {
				out.Refused = false
				out.Text = "(done: the window reached the requested frame after the driver stopped waiting)\n" + out.Text
			}
			out.Text += "\n(after: " + now + ")"
		default:
			out.Refused = true
			why := "macOS keeps a window inside one display's visible area (below the menu bar, above the Dock) and moves or shrinks frames that do not fit; apps can also enforce minimum or stepped sizes"
			if sizeOK && !posOK {
				why = "the size applied but macOS moved the window: the frame probably crosses a display edge, the menu bar or the Dock, or the app was still animating. Make x+width and y+height fit inside one display (screen_size; list_displays for virtual ones) and retry once"
			}
			out.Text += "\n(after: " + now + ". " + why + ".)"
		}
		return
	}
}

// zoom crops a region of the window from a full-resolution capture. 0.86
// dropped the driver's zoom tool. x/y are pixels in the latest screenshot of
// the window; 20% padding is added on each side, as the old tool did.
// Caller holds s.mu and has checked the points.
func (s *Session) zoom(ctx context.Context, r Request) (Result, error) {
	f, ok := s.frames[s.key(r)]
	if !ok {
		return refused("zoom needs a screenshot of this window first: its corners are pixels in that screenshot"), nil
	}
	res, err := s.call(ctx, "get_window_state", map[string]any{
		"pid": r.PID, "window_id": r.WindowID, "session": labelFor(r.Owner),
		"include_accessibility_tree": false, "display_only": true, "max_image_dimension": 0,
	}, captureTimeout)
	if errors.Is(err, errTimedOut) {
		return refused("zoom timed out after %s capturing the window", captureTimeout), nil
	}
	if err != nil {
		return Result{}, err
	}
	if out := outcome(res); out.Refused {
		return out, nil
	}
	data, _ := imageOf(res)
	img, _, err := image.Decode(bytes.NewReader(data))
	if err != nil {
		return refused("zoom: the driver returned no readable image"), nil
	}
	full := img.Bounds()
	scale := float64(full.Dx()) / float64(f[0])
	x1, y1 := math.Min(*r.X, *r.ToX), math.Min(*r.Y, *r.ToY)
	x2, y2 := math.Max(*r.X, *r.ToX), math.Max(*r.Y, *r.ToY)
	padX, padY := (x2-x1)*0.2, (y2-y1)*0.2
	rect := image.Rect(
		int((x1-padX)*scale), int((y1-padY)*scale),
		int(math.Ceil((x2+padX)*scale)), int(math.Ceil((y2+padY)*scale)),
	).Intersect(full)
	if rect.Empty() {
		return refused("zoom: the region is empty"), nil
	}
	sub, ok := img.(interface {
		SubImage(image.Rectangle) image.Image
	})
	if !ok {
		return refused("zoom: cannot crop this image format"), nil
	}
	var buf bytes.Buffer
	if err := jpeg.Encode(&buf, sub.SubImage(rect), &jpeg.Options{Quality: 85}); err != nil {
		return Result{}, err
	}
	return Result{
		Image: buf.Bytes(), ImageType: "image/jpeg",
		Text: fmt.Sprintf("Zoomed region (%.0f,%.0f)–(%.0f,%.0f) of the screenshot plus 20%% padding, at %.1f× its resolution (%d×%d px). Act with coordinates from the screenshot, not this image.", x1, y1, x2, y2, scale, rect.Dx(), rect.Dy()),
	}, nil
}
