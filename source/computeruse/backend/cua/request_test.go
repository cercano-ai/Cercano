package cua

import (
	"encoding/json"
	"errors"
	"math"
	"os"
	"reflect"
	"strings"
	"testing"
)

func validRequest() WindowObservationRequest {
	return WindowObservationRequest{
		Target: WindowTarget{ProcessID: 123, WindowID: 456}, SessionLabel: "backend-public-session",
		Limits:            ObservationLimits{ImageMaxDimension: 800, AXMaxNodes: 200, AXMaxDepth: 20, AXTimeoutMS: 1000},
		IncludeScreenshot: true, IncludeAccessibilityTree: true,
	}
}

func TestExactWindowStateRequest(t *testing.T) {
	got, err := buildWindowStateRequest(validRequest())
	if err != nil {
		t.Fatal(err)
	}
	want := `{"pid":123,"window_id":456,"session":"backend-public-session","max_image_dimension":800,"max_elements":200,"max_depth":20,"timeout_ms":1000,"include_screenshot":true,"include_accessibility_tree":true,"screenshot_format":"png","tree_format":"markdown","display_only":false,"full_output":false,"verbose":false}`
	if got.name != "get_window_state" || string(got.arguments) != want {
		t.Fatalf("unexpected private request: %s %s", got.name, got.arguments)
	}
}

func TestInvalidBoundaries(t *testing.T) {
	tests := []struct {
		name string
		edit func(*WindowObservationRequest)
		want error
	}{
		{"zero pid", func(r *WindowObservationRequest) { r.Target.ProcessID = 0 }, ErrInvalidTarget},
		{"negative pid", func(r *WindowObservationRequest) { r.Target.ProcessID = -1 }, ErrInvalidTarget},
		{"zero window", func(r *WindowObservationRequest) { r.Target.WindowID = 0 }, ErrInvalidTarget},
		{"negative window", func(r *WindowObservationRequest) { r.Target.WindowID = -1 }, ErrInvalidTarget},
		{"empty session", func(r *WindowObservationRequest) { r.SessionLabel = "" }, ErrInvalidSession},
		{"blank session", func(r *WindowObservationRequest) { r.SessionLabel = " \t\n\u2003" }, ErrInvalidSession},
		{"native image", func(r *WindowObservationRequest) { r.Limits.ImageMaxDimension = 0 }, ErrInvalidLimits},
		{"negative image", func(r *WindowObservationRequest) { r.Limits.ImageMaxDimension = -1 }, ErrInvalidLimits},
		{"zero nodes", func(r *WindowObservationRequest) { r.Limits.AXMaxNodes = 0 }, ErrInvalidLimits},
		{"negative nodes", func(r *WindowObservationRequest) { r.Limits.AXMaxNodes = -1 }, ErrInvalidLimits},
		{"zero depth", func(r *WindowObservationRequest) { r.Limits.AXMaxDepth = 0 }, ErrInvalidLimits},
		{"negative depth", func(r *WindowObservationRequest) { r.Limits.AXMaxDepth = -1 }, ErrInvalidLimits},
		{"zero timeout", func(r *WindowObservationRequest) { r.Limits.AXTimeoutMS = 0 }, ErrInvalidLimits},
		{"negative timeout", func(r *WindowObservationRequest) { r.Limits.AXTimeoutMS = -1 }, ErrInvalidLimits},
		{"below timeout", func(r *WindowObservationRequest) { r.Limits.AXTimeoutMS = 99 }, ErrInvalidLimits},
		{"above timeout", func(r *WindowObservationRequest) { r.Limits.AXTimeoutMS = 120001 }, ErrInvalidLimits},
		{"no modalities", func(r *WindowObservationRequest) { r.IncludeScreenshot, r.IncludeAccessibilityTree = false, false }, ErrInvalidModalities},
	}
	for _, tt := range tests {
		t.Run(tt.name, func(t *testing.T) {
			r := validRequest()
			r.SessionLabel = "SECRET-SESSION-DO-NOT-ECHO"
			tt.edit(&r)
			if err := r.Validate(); !errors.Is(err, tt.want) {
				t.Fatalf("validation: %v", err)
			}
			got, err := buildWindowStateRequest(r)
			if !errors.Is(err, tt.want) || got.name != "" || got.arguments != nil {
				t.Fatal("invalid request did not fail closed")
			}
			if strings.Contains(err.Error(), "SECRET") || strings.Contains(err.Error(), r.SessionLabel) && strings.TrimSpace(r.SessionLabel) != "" {
				t.Fatal("error disclosed session")
			}
		})
	}
	if _, err := buildWindowStateRequest(WindowObservationRequest{}); err == nil {
		t.Fatal("zero request accepted")
	}
}

func TestValidBoundariesAndModalities(t *testing.T) {
	for _, n := range []int64{1, math.MaxInt64} {
		for _, timeout := range []int64{100, 120000} {
			for _, modalities := range [][2]bool{{true, true}, {false, true}, {true, false}} {
				r := validRequest()
				r.Target = WindowTarget{ProcessID: n, WindowID: n}
				r.Limits = ObservationLimits{n, n, n, timeout}
				r.IncludeScreenshot, r.IncludeAccessibilityTree = modalities[0], modalities[1]
				got, err := buildWindowStateRequest(r)
				if err != nil {
					t.Fatal(err)
				}
				var args windowStateArguments
				if err := json.Unmarshal(got.arguments, &args); err != nil {
					t.Fatal(err)
				}
				if args.PID != n || args.WindowID != n || args.MaxImageDimension != n || args.MaxElements != n || args.MaxDepth != n || args.TimeoutMS != timeout || args.IncludeScreenshot != modalities[0] || args.IncludeAccessibilityTree != modalities[1] {
					t.Fatal("bounds or explicit modalities changed")
				}
			}
		}
	}
}

func TestSessionJSONEscaping(t *testing.T) {
	r := validRequest()
	r.SessionLabel = "backend-\"\\\n\u2603"
	got, err := buildWindowStateRequest(r)
	if err != nil {
		t.Fatal(err)
	}
	var args windowStateArguments
	if err := json.Unmarshal(got.arguments, &args); err != nil || args.Session != r.SessionLabel {
		t.Fatal("session not encoded losslessly")
	}
}

// The captured source schema proves request field names/constraints only. It is
// deliberately not used to invent or validate a response parser.
func TestCapturedSourceSchema(t *testing.T) {
	version, err := os.ReadFile("testdata/cua-driver.version.txt")
	if err != nil || string(version) != "cua-driver 0.59.1\n" {
		t.Fatal("fixture must be from cua-driver 0.59.1")
	}
	text, err := os.ReadFile("testdata/get_window_state.describe.txt")
	if err != nil {
		t.Fatal(err)
	}
	_, schemaText, ok := strings.Cut(string(text), "input_schema:\n")
	if !ok || !strings.HasPrefix(string(text), "name: get_window_state\n") {
		t.Fatal("missing source schema")
	}
	var schema struct {
		AdditionalProperties bool     `json:"additionalProperties"`
		Type                 string   `json:"type"`
		Required             []string `json:"required"`
		Properties           map[string]struct {
			Type    string   `json:"type"`
			Minimum *int64   `json:"minimum"`
			Maximum *int64   `json:"maximum"`
			Enum    []string `json:"enum"`
		} `json:"properties"`
	}
	if err := json.Unmarshal([]byte(schemaText), &schema); err != nil {
		t.Fatal(err)
	}
	if schema.AdditionalProperties || schema.Type != "object" || !reflect.DeepEqual(schema.Required, []string{"pid", "window_id"}) {
		t.Fatal("source schema shape changed")
	}
	got, err := buildWindowStateRequest(validRequest())
	if err != nil {
		t.Fatal(err)
	}
	var fields map[string]json.RawMessage
	if err := json.Unmarshal(got.arguments, &fields); err != nil {
		t.Fatal(err)
	}
	for key, value := range fields {
		prop, ok := schema.Properties[key]
		if !ok {
			t.Fatalf("field absent from schema: %s", key)
		}
		switch prop.Type {
		case "integer":
			var n int64
			if err := json.Unmarshal(value, &n); err != nil || prop.Minimum != nil && n < *prop.Minimum || prop.Maximum != nil && n > *prop.Maximum {
				t.Fatalf("invalid integer: %s", key)
			}
		case "boolean":
			var b bool
			if err := json.Unmarshal(value, &b); err != nil {
				t.Fatal(err)
			}
		case "string":
			var s string
			if err := json.Unmarshal(value, &s); err != nil {
				t.Fatal(err)
			}
			if len(prop.Enum) > 0 {
				found := false
				for _, candidate := range prop.Enum {
					found = found || candidate == s
				}
				if !found {
					t.Fatalf("invalid enum: %s", key)
				}
			}
		default:
			t.Fatalf("unexpected type for %s", key)
		}
	}
	for key, min := range map[string]int64{"max_image_dimension": 0, "max_dimension": 1, "max_elements": 1, "max_depth": 1, "timeout_ms": 100} {
		prop := schema.Properties[key]
		if prop.Minimum == nil || *prop.Minimum != min {
			t.Fatalf("unexpected minimum: %s", key)
		}
		if key != "timeout_ms" && prop.Maximum != nil {
			t.Fatalf("unexpected maximum: %s", key)
		}
	}
	if max := schema.Properties["timeout_ms"].Maximum; max == nil || *max != 120000 {
		t.Fatal("unexpected timeout maximum")
	}
}

// Synthetic byte strings exercise identity preservation, not desktop policy.
func invalidIdentityStrings() map[string]string {
	return map[string]string{
		"leading": "\xffsession", "embedded": "ses\xffsion",
		"trailing": "session\xff", "truncated": "session\xe2\x82",
	}
}

func TestWindowObservationInvalidUTF8Identity(t *testing.T) {
	for name, value := range invalidIdentityStrings() {
		t.Run(name, func(t *testing.T) {
			r := validRequest()
			r.SessionLabel = value
			validation := r.Validate()
			got, err := buildWindowStateRequest(r)
			t.Logf("Validate=%v build=%v", validation, err)
			if err == nil {
				var args windowStateArguments
				if e := json.Unmarshal(got.arguments, &args); e != nil {
					t.Fatal(e)
				}
				t.Logf("roundtrip equal=%t input=%q decoded=%q", args.Session == value, value, args.Session)
			}
			if validation != ErrInvalidSession || err != ErrInvalidSession || got.name != "" || got.arguments != nil {
				t.Fatal("invalid UTF-8 session must fail closed with static session error")
			}
		})
	}
}

func validIdentityStrings() []string {
	return []string{"é日本語😀", "\ufffd", " before\t\n<&>\"\\e\u0301é\u2003after "}
}

func TestWindowObservationValidUTF8Identity(t *testing.T) {
	for _, value := range validIdentityStrings() {
		r := validRequest()
		r.SessionLabel = value
		if err := r.Validate(); err != nil {
			t.Fatal(err)
		}
		got, err := buildWindowStateRequest(r)
		if err != nil {
			t.Fatal(err)
		}
		var args windowStateArguments
		if err := json.Unmarshal(got.arguments, &args); err != nil {
			t.Fatal(err)
		}
		if args.Session != value {
			t.Fatal("valid UTF-8 session changed")
		}
	}
}
