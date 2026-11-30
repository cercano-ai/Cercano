package cuabridge

import (
	"bytes"
	"context"
	"encoding/base64"
	"encoding/json"
	"fmt"
	"image"
	"image/png"
	"strings"
	"testing"

	"cercano/source/computeruse/backend/cua"
	"cercano/source/computeruse/internal/broker"
)

func TestTypedObservationResult(t *testing.T) {
	const capture, session = " capture-秘密 ", " session-秘密 "
	var pixels bytes.Buffer
	if err := png.Encode(&pixels, image.NewRGBA(image.Rect(0, 0, 2, 3))); err != nil {
		t.Fatal(err)
	}
	imageBlock := `{"type":"image","mimeType":"image/png","data":"` + base64.StdEncoding.EncodeToString(pixels.Bytes()) + `"}`
	meta := `"pid":7,"window_id":9,"capture_id":"` + capture + `","session":"response-decoy","screenshot_width":2,"screenshot_height":3,"screenshot_scale":2,"screenshot_frame_valid":true,"elements_complete":false,"snapshot_id":"snapshot","tree_markdown":"tree"`
	raw := `{"content":[` + imageBlock + `],"structuredContent":{` + meta + `}}`
	withoutImage := strings.Replace(raw, imageBlock, "", 1)
	for _, tc := range []struct {
		name, raw                         string
		treeOnly, late, tiny, longSession bool
		wantCandidate, wantError          bool
	}{
		{name: "partial AX with screenshot", raw: raw, wantCandidate: true},
		{name: "tree only with lookalike metadata", raw: withoutImage, treeOnly: true},
		{name: "missing screenshot", raw: withoutImage},
		{name: "image without structured metadata", raw: `{"content":[` + imageBlock + `]}`},
		{name: "invalid capture ID type", raw: strings.Replace(raw, `"`+capture+`"`, `123`, 1), wantError: true},
		{name: "screenshot not requested", raw: raw, treeOnly: true, wantError: true},
		{name: "missing capture ID", raw: strings.Replace(raw, `"capture_id":"`+capture+`",`, "", 1)},
		{name: "frame validity not established", raw: strings.Replace(raw, `"screenshot_frame_valid":true`, `"screenshot_frame_valid":false`, 1)},
		{name: "malformed JSON", raw: raw[:len(raw)-1], wantError: true},
		{name: "invalid PNG dimensions", raw: strings.Replace(raw, `"screenshot_width":2`, `"screenshot_width":3`, 1), wantError: true},
		{name: "different process", raw: strings.Replace(raw, `"pid":7`, `"pid":8`, 1), wantError: true},
		{name: "different window", raw: strings.Replace(raw, `"window_id":9`, `"window_id":10`, 1), wantError: true},
		{name: "refused even with screenshot", raw: `{"isError":true,` + raw[1:], wantError: true},
		{name: "late screenshot", raw: raw, late: true, wantError: true},
		{name: "oversized envelope", raw: raw, tiny: true, wantError: true},
		{name: "oversized capture ID", raw: strings.Replace(raw, capture, strings.Repeat("é", 513), 1)},
		{name: "oversized session label", raw: raw, longSession: true},
	} {
		t.Run(tc.name, func(t *testing.T) {
			ctx, cancel := context.WithCancel(context.Background())
			defer cancel()
			r := request()
			r.SessionLabel, r.IncludeScreenshot = session, !tc.treeOnly
			if tc.longSession {
				r.SessionLabel = strings.Repeat("é", 513)
			}
			cfg := config()
			if tc.tiny {
				cfg.MaxEnvelopeBytes = 1
			}
			var resolves, exchanges int
			owned := []byte(tc.raw)
			b, err := New(exchangeFunc(func(_ context.Context, name string, args []byte, max int) ([]byte, error) {
				exchanges++
				var got struct {
					PID        int64  `json:"pid"`
					Window     int64  `json:"window_id"`
					Session    string `json:"session"`
					Screenshot bool   `json:"include_screenshot"`
				}
				if name != "get_window_state" || max != cfg.ResultLimits.JSONBytes || json.Unmarshal(args, &got) != nil || got.PID != 7 || got.Window != 9 || got.Session != r.SessionLabel || got.Screenshot != r.IncludeScreenshot {
					t.Error("unexpected request")
				}
				if tc.late {
					cancel()
				}
				return owned, nil
			}), func(_ context.Context, token string) (cua.WindowObservationRequest, error) {
				resolves++
				if token != "opaque-token" {
					t.Error("altered target token")
				}
				return r, nil
			}, cfg)
			if err != nil {
				t.Fatal(err)
			}
			got, err := b.ObserveResult(ctx, broker.Request{Target: "opaque-token"})
			if resolves != 1 || exchanges != 1 || !bytes.Equal(owned, make([]byte, len(owned))) {
				t.Fatal("extra work or response buffer not cleared")
			}
			if tc.wantError {
				if err != ErrObservation || got.Envelope != nil || got.Screenshot != nil {
					t.Fatal("failed observation exposed data")
				}
				return
			}
			if err != nil || len(got.Envelope) == 0 || (got.Screenshot != nil) != tc.wantCandidate {
				t.Fatal("unexpected projection or envelope")
			}
			if tc.wantCandidate {
				want := broker.NewScreenshotCandidate(capture, session, 7, 9, 2, 3)
				if want == nil || *got.Screenshot != *want {
					t.Fatal("lost or substituted exact values")
				}
				var e envelope
				if json.Unmarshal(got.Envelope, &e) != nil || e.Availability != "partial" || e.Observation == nil || !bytes.Equal(e.Observation.PNG, pixels.Bytes()) {
					t.Fatal("changed partial envelope or lost image ownership")
				}
				if strings.Contains(string(got.Envelope), session) || strings.Contains(string(got.Envelope), "response-decoy") || strings.Contains(string(got.Envelope), "opaque-token") {
					t.Fatal("new sensitive fields leaked into envelope")
				}
				if got := fmt.Sprintf("%v %+v %#v", got, got.Screenshot, *got.Screenshot); got != "broker.ObservationResult{redacted} broker.ScreenshotCandidate{redacted} broker.ScreenshotCandidate{redacted}" {
					t.Fatal("format not redacted")
				}
			}
		})
	}
}
