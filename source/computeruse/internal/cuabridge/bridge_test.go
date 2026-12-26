package cuabridge

import (
	"bytes"
	"context"
	"encoding/base64"
	"encoding/json"
	"errors"
	"fmt"
	"image"
	"image/png"
	"strings"
	"testing"

	"cercano/source/computeruse/backend/cua"
	"cercano/source/computeruse/internal/broker"
)

type exchangeFunc func(context.Context, string, []byte, int) ([]byte, error)

func (f exchangeFunc) CallTool(c context.Context, n string, a []byte, m int) ([]byte, error) {
	return f(c, n, a, m)
}
func request() cua.WindowObservationRequest {
	return cua.WindowObservationRequest{Target: cua.WindowTarget{ProcessID: 7, WindowID: 9}, SessionLabel: "trusted-session", Limits: cua.ObservationLimits{ImageMaxDimension: 64, AXMaxNodes: 20, AXMaxDepth: 4, AXTimeoutMS: 100}, IncludeAccessibilityTree: true}
}
func config() Config {
	return Config{ResultLimits: cua.ResultLimits{JSONBytes: 4096, ContentBlocks: 4, ImageBytes: 1024, PixelWidth: 64, PixelHeight: 64, PixelArea: 4096}, MaxEnvelopeBytes: 4096}
}

const good = `{"content":[{"type":"text","text":"RAW-SECRET"}],"structuredContent":{"pid":7,"window_id":9,"snapshot_id":"snapshot-secret","capture_id":"capture-secret","tree_markdown":"tree-secret","elements_complete":true,"unknown":"UNKNOWN-SECRET"}}`

func resolver(_ context.Context, token string) (cua.WindowObservationRequest, error) {
	if token != "opaque" {
		return cua.WindowObservationRequest{}, errors.New("TOKEN-SECRET")
	}
	return request(), nil
}

const exact = `{"pid":7,"window_id":9,"session":"trusted-session","max_image_dimension":64,"max_elements":20,"max_depth":4,"timeout_ms":100,"include_screenshot":false,"include_accessibility_tree":true,"screenshot_format":"png","tree_format":"markdown","display_only":false,"full_output":false,"verbose":false}`

func TestBridge(t *testing.T) {
	for _, tc := range []struct {
		name, raw string
		fail      bool
		cap       int
	}{
		{"available", good, false, 4096},
		{"partial", strings.Replace(good, `"elements_complete":true`, `"elements_complete":false`, 1), false, 4096},
		{"text-only", `{"content":[{"type":"text","text":"RAW-SECRET"}]}`, false, 4096},
		{"mismatch", strings.Replace(good, `"pid":7`, `"pid":8`, 1), true, 4096},
		{"refusal", `{"content":[{"type":"text","text":"RAW-SECRET"}],"isError":true}`, true, 4096},
		{"oversize", strings.Repeat("x", 4097), true, 4096},
		{"envelope-size", good, true, 1},
		{"malformed", "RAW-SECRET", true, 4096},
	} {
		t.Run(tc.name, func(t *testing.T) {
			calls := 0
			var owned []byte
			x := exchangeFunc(func(_ context.Context, n string, a []byte, m int) ([]byte, error) {
				calls++
				if n != "get_window_state" || string(a) != exact || m != 4096 {
					t.Error("unexpected exchange request")
				}
				owned = []byte(tc.raw)
				return owned, nil
			})
			cfg := config()
			cfg.MaxEnvelopeBytes = tc.cap
			b, e := New(x, resolver, cfg)
			if e != nil {
				t.Fatal(e)
			}
			data, e := b.Observe(context.Background(), broker.Request{Target: "opaque"})
			if (e != nil) != tc.fail || calls != 1 {
				t.Fatalf("failure=%v calls=%d", e, calls)
			}
			if tc.fail && (data != nil || e != ErrObservation) {
				t.Fatal("unredacted failure")
			}
			for _, v := range owned {
				if v != 0 {
					t.Fatal("raw not cleared")
				}
			}
			if strings.Contains(string(data), "RAW-SECRET") || strings.Contains(string(data), "UNKNOWN-SECRET") || strings.Contains(string(data), "get_window_state") {
				t.Fatal("raw leak")
			}
			if !tc.fail {
				var got envelope
				if json.Unmarshal(data, &got) != nil {
					t.Fatal("JSON")
				}
				want := "partial"
				if tc.name == "available" {
					want = "available"
				}
				if got.Availability != want || got.CoordinateSemantics != "unknown" {
					t.Fatal("semantics")
				}
				if tc.name != "text-only" && (got.Observation.SnapshotID != "snapshot-secret" || got.Observation.TreeMarkdown != "tree-secret") {
					t.Fatal("lost selected data")
				}
			}
			if strings.Contains(fmt.Sprintf("%+v %#v", b, envelope{Observation: &observation{TreeMarkdown: "SECRET"}}), "SECRET") {
				t.Fatal("format leak")
			}
		})
	}
}
func TestPreflightAndCancellation(t *testing.T) {
	calls := 0
	x := exchangeFunc(func(context.Context, string, []byte, int) ([]byte, error) {
		calls++
		return []byte("RAW-SECRET"), errors.New("RAW-SECRET")
	})
	for i := 0; i < 7; i++ {
		cfg := config()
		switch i {
		case 0:
			cfg.ResultLimits.JSONBytes = 0
		case 1:
			cfg.ResultLimits.ContentBlocks = -1
		case 2:
			cfg.ResultLimits.ImageBytes = 0
		case 3:
			cfg.ResultLimits.PixelWidth = 0
		case 4:
			cfg.ResultLimits.PixelHeight = 0
		case 5:
			cfg.ResultLimits.PixelArea = 0
		case 6:
			cfg.MaxEnvelopeBytes = 0
		}
		if _, e := New(x, resolver, cfg); e != ErrConfig {
			t.Fatal("invalid config accepted")
		}
	}
	if _, e := New(nil, resolver, config()); e != ErrConfig {
		t.Fatal(e)
	}
	if _, e := New(x, nil, config()); e != ErrConfig {
		t.Fatal(e)
	}
	b, _ := New(x, resolver, config())
	c, cancel := context.WithCancel(context.Background())
	cancel()
	for _, ctx := range []context.Context{c, context.Background()} {
		if d, e := b.Observe(ctx, broker.Request{Target: "invalid"}); d != nil || e != ErrObservation {
			t.Fatal("preflight")
		}
	}
	bad, _ := New(x, func(context.Context, string) (cua.WindowObservationRequest, error) {
		r := request()
		r.Limits.AXMaxNodes = 0
		return r, nil
	}, config())
	_, _ = bad.Observe(context.Background(), broker.Request{})
	if calls != 0 {
		t.Fatal("preflight exchanged")
	}
	if d, e := b.Observe(context.Background(), broker.Request{Target: "opaque"}); d != nil || e != ErrObservation || calls != 1 {
		t.Fatal("raw error or retry")
	}
	c, cancel = context.WithCancel(context.Background())
	b, _ = New(exchangeFunc(func(context.Context, string, []byte, int) ([]byte, error) { cancel(); return []byte(good), nil }), resolver, config())
	if d, e := b.Observe(c, broker.Request{Target: "opaque"}); d != nil || e != ErrObservation {
		t.Fatal("late cancellation published")
	}
}

func TestPNGNormalization(t *testing.T) {
	var pngBytes bytes.Buffer
	if err := png.Encode(&pngBytes, image.NewRGBA(image.Rect(0, 0, 2, 3))); err != nil {
		t.Fatal(err)
	}
	raw := `{"content":[{"type":"image","mimeType":"image/png","data":"` + base64.StdEncoding.EncodeToString(pngBytes.Bytes()) + `"}],"structuredContent":{"pid":7,"window_id":9,"screenshot_width":2,"screenshot_height":3,"screenshot_scale":2,"screenshot_frame_valid":true,"capture_id":"capture","degraded":false,"truncated":false}}`
	resolve := func(context.Context, string) (cua.WindowObservationRequest, error) {
		r := request()
		r.IncludeScreenshot = true
		r.IncludeAccessibilityTree = false
		return r, nil
	}
	for _, small := range []bool{false, true} {
		cfg := config()
		if small {
			cfg.ResultLimits.ImageBytes = 1
		}
		b, _ := New(exchangeFunc(func(context.Context, string, []byte, int) ([]byte, error) { return []byte(raw), nil }), resolve, cfg)
		data, err := b.Observe(context.Background(), broker.Request{})
		if small {
			if err != ErrObservation || data != nil {
				t.Fatal("image bound")
			}
			continue
		}
		if err != nil {
			t.Fatal(err)
		}
		var e envelope
		if json.Unmarshal(data, &e) != nil {
			t.Fatal("JSON")
		}
		o := e.Observation
		if e.Availability != "available" || !bytes.Equal(o.PNG, pngBytes.Bytes()) || o.Width != 2 || o.Height != 3 || o.ProducerScale == nil || *o.ProducerScale != 2 || o.ProducerFrameValid == nil || !*o.ProducerFrameValid || o.Degraded == nil || *o.Degraded || o.Truncated == nil || *o.Truncated || o.CaptureID != "capture" || !o.ScreenshotAvailable {
			t.Fatal("lost PNG metadata")
		}
	}
}
