package cua

import (
	"bytes"
	"encoding/base64"
	"encoding/json"
	"fmt"
	"image"
	"image/png"
	"strings"
	"testing"
)

func resultLimits() ResultLimits { return ResultLimits{100000, 8, 10000, 100, 100, 10000} }
func sourceResult(t *testing.T) map[string]any {
	t.Helper()
	var b bytes.Buffer
	if err := png.Encode(&b, image.NewNRGBA(image.Rect(0, 0, 2, 3))); err != nil {
		t.Fatal(err)
	}
	return map[string]any{
		"content":           []any{map[string]any{"type": "image", "mimeType": "image/png", "data": base64.StdEncoding.EncodeToString(b.Bytes())}, map[string]any{"type": "text", "text": "sensitive text"}},
		"structuredContent": map[string]any{"pid": 123, "window_id": 456, "screenshot_width": 2, "screenshot_height": 3, "screenshot_scale": 2.0, "screenshot_frame_valid": true, "capture_id": "capture-secret", "snapshot_id": "snapshot-secret", "tree_markdown": "sensitive tree", "elements_complete": false},
	}
}
func wire(t *testing.T, v any) []byte {
	t.Helper()
	b, e := json.Marshal(v)
	if e != nil {
		t.Fatal(e)
	}
	return b
}
func TestResultSuccessAndRedaction(t *testing.T) {
	v := sourceResult(t)
	v["structuredContent"].(map[string]any)["future"] = map[string]any{"secret": "ignored"}
	r, e := DecodeWindowState(wire(t, v), validRequest(), resultLimits())
	if e != nil || r.Kind != ResultPartial || !r.Observation.ScreenshotAvailable || !r.Observation.TreeAvailable || r.Text[0] != "sensitive text" || r.Observation.TreeMarkdown != "sensitive tree" {
		t.Fatalf("unexpected result %v %v", r, e)
	}
	for _, x := range []any{r, &r, *r.Observation, r.Observation} {
		for _, f := range []string{"%v", "%+v", "%#v", "%s", "%q"} {
			if s := fmt.Sprintf(f, x); !strings.Contains(s, "REDACTED") || strings.Contains(s, "secret") || strings.Contains(s, "sensitive") {
				t.Fatal("format not redacted")
			}
		}
	}
}
func TestResultPartialAndRefused(t *testing.T) {
	for _, key := range []string{"capture_id", "screenshot_scale", "screenshot_frame_valid", "screenshot_width", "screenshot_height", "snapshot_id", "tree_markdown", "elements_complete"} {
		t.Run(key, func(t *testing.T) {
			v := sourceResult(t)
			delete(v["structuredContent"].(map[string]any), key)
			r, e := DecodeWindowState(wire(t, v), validRequest(), resultLimits())
			if e != nil || r.Kind != ResultPartial {
				t.Fatalf("%v %v", r, e)
			}
			if strings.HasPrefix(key, "screenshot") || key == "capture_id" {
				if r.Observation.ScreenshotAvailable {
					t.Fatal("missing metadata usable")
				}
			}
		})
	}
	for _, key := range []string{"degraded", "truncated", "screenshot_frame_valid"} {
		v := sourceResult(t)
		v["structuredContent"].(map[string]any)[key] = key != "screenshot_frame_valid"
		r, e := DecodeWindowState(wire(t, v), validRequest(), resultLimits())
		if e != nil || r.Kind != ResultPartial {
			t.Fatalf("%v %v", r, e)
		}
	}
	v := sourceResult(t)
	v["isError"] = true
	r, e := DecodeWindowState(wire(t, v), validRequest(), resultLimits())
	if e != nil || r.Kind != ResultRefused || r.Observation != nil {
		t.Fatalf("%v %v", r, e)
	}
	for _, raw := range []string{`{"content":[]}`, `{"content":[{"type":"text","text":"private refusal"}],"isError":true}`, `{"content":[{"type":"text","text":"partial"}],"structuredContent":{"pid":123,"window_id":456}}`} {
		if _, e := DecodeWindowState([]byte(raw), validRequest(), resultLimits()); e != nil {
			t.Fatal(e)
		}
	}
	v = sourceResult(t)
	v["content"] = v["content"].([]any)[1:]
	r, e = DecodeWindowState(wire(t, v), validRequest(), resultLimits())
	if e != nil || r.Kind != ResultPartial || r.Observation.ScreenshotAvailable {
		t.Fatal("missing screenshot")
	}
	req := validRequest()
	req.IncludeScreenshot = false
	r, e = DecodeWindowState(wire(t, v), req, resultLimits())
	if e != nil || r.Kind != ResultPartial || r.Observation.ScreenshotAvailable || len(r.Observation.PNG) != 0 {
		t.Fatalf("AX-only %v %v", r, e)
	}
}
func TestResultStrictParsing(t *testing.T) {
	for _, raw := range []string{
		``, `null`, `[]`, `{}`, `{"content":null}`, `{"content":[]} {}`, `{"content":[]} trailing`,
		`{"result":{"content":[]},"jsonrpc":"2.0"}`, `{"content":[],"isError":null}`,
		`{"content":[],"content":[]}`, `{"content":[],"isError":false,"isError":true}`,
		`{"content":[],"structuredContent":{"pid":123,"p\u0069d":123}}`,
		`{"content":[{"type":"text","text":"a","text":"b"}]}`,
		`{"content":[{"type":"resource"}]}`, `{"content":[{"type":"text","text":4}]}`,
		`{"content":[],"structuredContent":{"pid":123.0,"window_id":456}}`,
		`{"content":[],"structuredContent":{"pid":1e2,"window_id":456}}`,
		`{"content":[],"structuredContent":{"pid":9223372036854775808,"window_id":456}}`,
		`{"content":[],"structuredContent":{"pid":123,"window_id":457}}`,
		`{"content":[],"structuredContent":{"PID":123,"window_id":456}}`,
		`{"content":[],"structuredContent":{"pid":123,"window_id":456,"snapshot_id":42}}`,
		`{"content":[],"structuredContent":{"pid":123,"window_id":456,"screenshot_scale":1e400}}`,
	} {
		t.Run(raw, func(t *testing.T) {
			r, e := DecodeWindowState([]byte(raw), validRequest(), resultLimits())
			if e == nil || r.Observation != nil {
				t.Fatalf("accepted %v", r)
			}
		})
	}
}
func TestResultImageValidation(t *testing.T) {
	for _, edit := range []func(map[string]any){
		func(v map[string]any) { v["content"].([]any)[0].(map[string]any)["mimeType"] = "image/jpeg" },
		func(v map[string]any) { v["content"] = append(v["content"].([]any), v["content"].([]any)[0]) },
		func(v map[string]any) { v["structuredContent"].(map[string]any)["screenshot_width"] = 3 },
		func(v map[string]any) { v["structuredContent"].(map[string]any)["screenshot_scale"] = -1 },
	} {
		v := sourceResult(t)
		edit(v)
		if _, e := DecodeWindowState(wire(t, v), validRequest(), resultLimits()); e == nil {
			t.Fatal("accepted invalid image")
		}
	}
	for _, s := range []string{"", "!!!!", "A===", "====", "abc", "Zh==", "Zm9v\n", base64.StdEncoding.EncodeToString([]byte("not PNG"))} {
		v := sourceResult(t)
		v["content"].([]any)[0].(map[string]any)["data"] = s
		if _, e := DecodeWindowState(wire(t, v), validRequest(), resultLimits()); e == nil {
			t.Fatal("accepted malformed image")
		}
	}
}
func TestResultLimitsAndValidationOrder(t *testing.T) {
	b := wire(t, sourceResult(t))
	for _, edit := range []func(*ResultLimits){func(l *ResultLimits) { l.JSONBytes = len(b) - 1 }, func(l *ResultLimits) { l.ContentBlocks = 1 }, func(l *ResultLimits) { l.ImageBytes = 1 }, func(l *ResultLimits) { l.PixelWidth = 1 }, func(l *ResultLimits) { l.PixelHeight = 2 }, func(l *ResultLimits) { l.PixelArea = 5 }} {
		l := resultLimits()
		edit(&l)
		if _, e := DecodeWindowState(b, validRequest(), l); e != ErrResultBound {
			t.Fatalf("bound: %v", e)
		}
	}
	if _, e := DecodeWindowState(b, validRequest(), ResultLimits{}); e != ErrResultLimits {
		t.Fatal(e)
	}
	req := validRequest()
	req.Target.ProcessID = 0
	if _, e := DecodeWindowState(nil, req, ResultLimits{}); e != ErrInvalidTarget {
		t.Fatal(e)
	}
	req = validRequest()
	req.Limits.ImageMaxDimension = 1
	if _, e := DecodeWindowState(b, req, resultLimits()); e != ErrResultBound {
		t.Fatal(e)
	}
	deep := `{"content":[],"structuredContent":{"unknown":` + strings.Repeat("[", 70) + "0" + strings.Repeat("]", 70) + `}}`
	if _, e := DecodeWindowState([]byte(deep), validRequest(), resultLimits()); e != ErrResultBound {
		t.Fatal(e)
	}
}

func TestResultScreenshotOnlyAndExactLargeIDs(t *testing.T) {
	v := sourceResult(t)
	req := validRequest()
	req.IncludeAccessibilityTree = false
	req.Target.ProcessID = 9007199254740993 // must not round through float64
	m := v["structuredContent"].(map[string]any)
	m["pid"] = req.Target.ProcessID
	r, err := DecodeWindowState(wire(t, v), req, resultLimits())
	if err != nil || r.Kind != ResultObservation || !r.Observation.ScreenshotAvailable {
		t.Fatalf("%v %v", r, err)
	}
	m["pid"] = req.Target.ProcessID - 1
	if _, err := DecodeWindowState(wire(t, v), req, resultLimits()); err != ErrResultTarget {
		t.Fatal(err)
	}
	// Product would overflow int64; division-based area comparison must reject.
	m["pid"] = req.Target.ProcessID
	m["screenshot_width"] = int64(1 << 62)
	m["screenshot_height"] = int64(1 << 62)
	limits := resultLimits()
	limits.PixelWidth, limits.PixelHeight, limits.PixelArea = 1<<63-1, 1<<63-1, 1<<63-1
	if _, err := DecodeWindowState(wire(t, v), req, limits); err != ErrResultBound {
		t.Fatal(err)
	}
}
