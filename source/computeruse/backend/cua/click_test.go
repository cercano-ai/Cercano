package cua

import (
	"encoding/json"
	"fmt"
	"math"
	"os"
	"reflect"
	"strings"
	"testing"
)

func validClick() WindowPixelClickRequest {
	return WindowPixelClickRequest{Target: WindowTarget{123, 456}, SessionLabel: "session", CaptureID: "capture", X: 12.5, Y: 23.25, ImageWidth: 100, ImageHeight: 80, Delivery: ClickBackground}
}

func TestWindowPixelClickExactAndSchema(t *testing.T) {
	for _, delivery := range []ClickDelivery{ClickBackground, ClickForeground} {
		r := validClick()
		r.Delivery = delivery
		got, err := buildWindowPixelClickRequest(r)
		if err != nil {
			t.Fatal(err)
		}
		want := `{"pid":123,"window_id":456,"session":"session","capture_id":"capture","x":12.5,"y":23.25,"delivery_mode":"` + string(delivery) + `","scope":"window","count":1,"button":"left"}`
		if got.name != "click" || string(got.arguments) != want {
			t.Fatal("unexpected request")
		}
		var args map[string]any
		if err := json.Unmarshal(got.arguments, &args); err != nil {
			t.Fatal(err)
		}
		keys := []string{"pid", "window_id", "session", "capture_id", "x", "y", "delivery_mode", "scope", "count", "button"}
		if len(args) != len(keys) {
			t.Fatal("unsupported fields")
		}
		data, err := os.ReadFile("testdata/click.schema-subset.json")
		if err != nil {
			t.Fatal(err)
		}
		var schema struct {
			Properties map[string]struct {
				Type string `json:"type"`
				Enum []any  `json:"enum"`
			}
			AdditionalProperties bool `json:"additionalProperties"`
		}
		if err := json.Unmarshal(data, &schema); err != nil {
			t.Fatal(err)
		}
		if schema.AdditionalProperties {
			t.Fatal("open schema")
		}
		for _, key := range keys {
			prop, ok := schema.Properties[key]
			if !ok {
				t.Fatalf("missing schema key %s", key)
			}
			v := args[key]
			switch prop.Type {
			case "string":
				if _, ok := v.(string); !ok {
					t.Fatal("wrong string type")
				}
			case "integer":
				n, ok := v.(float64)
				if !ok || n != math.Trunc(n) {
					t.Fatal("wrong integer type")
				}
			case "number":
				if _, ok := v.(float64); !ok {
					t.Fatal("wrong number type")
				}
			default:
				t.Fatal("unexpected schema type")
			}
			if len(prop.Enum) > 0 {
				found := false
				for _, e := range prop.Enum {
					found = found || reflect.DeepEqual(v, e)
				}
				if !found {
					t.Fatal("enum disagreement")
				}
			}
		}
	}
}

func TestWindowPixelClickInvalid(t *testing.T) {
	tests := []struct {
		name string
		edit func(*WindowPixelClickRequest)
		want error
	}{
		{"pid zero", func(r *WindowPixelClickRequest) { r.Target.ProcessID = 0 }, ErrInvalidTarget},
		{"pid negative", func(r *WindowPixelClickRequest) { r.Target.ProcessID = -1 }, ErrInvalidTarget},
		{"window zero", func(r *WindowPixelClickRequest) { r.Target.WindowID = 0 }, ErrInvalidTarget},
		{"window negative", func(r *WindowPixelClickRequest) { r.Target.WindowID = -1 }, ErrInvalidTarget},
		{"session empty", func(r *WindowPixelClickRequest) { r.SessionLabel = "" }, ErrInvalidSession},
		{"session blank", func(r *WindowPixelClickRequest) { r.SessionLabel = " \t\n\u2003" }, ErrInvalidSession},
		{"capture empty", func(r *WindowPixelClickRequest) { r.CaptureID = "" }, ErrInvalidClickCapture},
		{"capture blank", func(r *WindowPixelClickRequest) { r.CaptureID = " \t\n\u2003" }, ErrInvalidClickCapture},
	}
	for _, d := range []ClickDelivery{"", "auto", "FOREGROUND", " background", "desktop", "SECRET"} {
		d := d
		tests = append(tests, struct {
			name string
			edit func(*WindowPixelClickRequest)
			want error
		}{"delivery " + string(d), func(r *WindowPixelClickRequest) { r.Delivery = d }, ErrInvalidClickDelivery})
	}
	for _, axis := range []string{"x", "y"} {
		for _, v := range []float64{math.NaN(), math.Inf(1), math.Inf(-1), -0.1, 100, 101, math.MaxFloat64} {
			axis, v := axis, v
			tests = append(tests, struct {
				name string
				edit func(*WindowPixelClickRequest)
				want error
			}{fmt.Sprintf("%s %v", axis, v), func(r *WindowPixelClickRequest) {
				if axis == "x" {
					r.X = v
				} else {
					r.Y = v
				}
			}, ErrInvalidClickPoint})
		}
	}
	for _, edit := range []func(*WindowPixelClickRequest){func(r *WindowPixelClickRequest) { r.ImageWidth = 0 }, func(r *WindowPixelClickRequest) { r.ImageWidth = -1 }, func(r *WindowPixelClickRequest) { r.ImageHeight = 0 }, func(r *WindowPixelClickRequest) { r.ImageHeight = -1 }, func(r *WindowPixelClickRequest) { r.Y = 80 }} {
		tests = append(tests, struct {
			name string
			edit func(*WindowPixelClickRequest)
			want error
		}{"dimensions/boundary", edit, ErrInvalidClickPoint})
	}
	for _, tt := range tests {
		t.Run(tt.name, func(t *testing.T) {
			r := validClick()
			r.SessionLabel = "SECRET-session"
			r.CaptureID = "SECRET-capture"
			tt.edit(&r)
			if r.Validate() != tt.want {
				t.Fatal("wrong validation error")
			}
			got, err := buildWindowPixelClickRequest(r)
			if err != tt.want || got.name != "" || got.arguments != nil {
				t.Fatal("did not fail closed")
			}
			if strings.Contains(err.Error(), "SECRET") {
				t.Fatal("diagnostic leak")
			}
		})
	}
}

func TestWindowPixelClickLargeIntegerDimensions(t *testing.T) {
	r := validClick()
	r.ImageWidth = 1<<53 + 1
	r.X = 1 << 53
	if err := r.Validate(); err != nil {
		t.Fatal("integer dimension rounded down")
	}
	r.ImageWidth = math.MaxInt64
	r.X = math.Nextafter(0x1p63, 0)
	if err := r.Validate(); err != nil {
		t.Fatal(err)
	}
	r.X = 0x1p63
	if err := r.Validate(); err != ErrInvalidClickPoint {
		t.Fatal("out of range conversion")
	}
}

func TestWindowPixelClickBoundariesEscapingAndRedaction(t *testing.T) {
	r := validClick()
	for _, xy := range [][2]float64{{0, 0}, {math.Copysign(0, -1), 0}, {math.Nextafter(100, 0), math.Nextafter(80, 0)}} {
		r.X, r.Y = xy[0], xy[1]
		if _, err := buildWindowPixelClickRequest(r); err != nil {
			t.Fatal(err)
		}
	}
	r.SessionLabel = " SECRET-session\"\\\n<&>\u2003 "
	r.CaptureID = " SECRET-capture\"\\\n<&>\u2003 "
	got, err := buildWindowPixelClickRequest(r)
	if err != nil {
		t.Fatal(err)
	}
	var decoded map[string]any
	if err := json.Unmarshal(got.arguments, &decoded); err != nil {
		t.Fatal(err)
	}
	if decoded["session"] != r.SessionLabel || decoded["capture_id"] != r.CaptureID {
		t.Fatal("opaque identifiers changed")
	}
	for _, v := range []any{r, &r} {
		for _, verb := range []string{"%v", "%+v", "%#v", "%s", "%q", "%x", "%d"} {
			if got := fmt.Sprintf(verb, v); got != "cua.WindowPixelClickRequest[REDACTED]" {
				t.Fatal("unredacted diagnostic")
			}
		}
	}
}

func TestWindowPixelClickInvalidUTF8Identity(t *testing.T) {
	for _, field := range []string{"session", "capture"} {
		for name, value := range invalidIdentityStrings() {
			t.Run(field+"/"+name, func(t *testing.T) {
				r := validClick()
				want := ErrInvalidSession
				if field == "session" {
					r.SessionLabel = value
				} else {
					r.CaptureID = value
					want = ErrInvalidClickCapture
				}
				validation := r.Validate()
				got, err := buildWindowPixelClickRequest(r)
				t.Logf("Validate=%v build=%v", validation, err)
				if err == nil {
					var args windowPixelClickArguments
					if e := json.Unmarshal(got.arguments, &args); e != nil {
						t.Fatal(e)
					}
					decoded := args.Session
					if field == "capture" {
						decoded = args.CaptureID
					}
					t.Logf("roundtrip equal=%t input=%q decoded=%q", decoded == value, value, decoded)
				}
				if validation != want || err != want || got.name != "" || got.arguments != nil {
					t.Fatal("invalid UTF-8 identity must fail closed with static field error")
				}
			})
		}
	}
}

func TestWindowPixelClickValidUTF8Identity(t *testing.T) {
	for _, value := range validIdentityStrings() {
		r := validClick()
		r.SessionLabel, r.CaptureID = value, value
		if err := r.Validate(); err != nil {
			t.Fatal(err)
		}
		got, err := buildWindowPixelClickRequest(r)
		if err != nil {
			t.Fatal(err)
		}
		var args windowPixelClickArguments
		if err := json.Unmarshal(got.arguments, &args); err != nil {
			t.Fatal(err)
		}
		if args.Session != value || args.CaptureID != value {
			t.Fatal("valid UTF-8 identity changed")
		}
	}
}
