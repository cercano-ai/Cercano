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

func backgroundTextExample() windowBackgroundTextRequest {
	return windowBackgroundTextRequest{Target: WindowTarget{ProcessID: 42, WindowID: 73}, SessionLabel: "session-secret", Text: "text-secret", DelayMS: 0}
}

func TestBackgroundTextExactWire(t *testing.T) {
	r := backgroundTextExample()
	got, err := buildWindowBackgroundTextRequest(r, len(r.Text))
	if err != nil {
		t.Fatal(err)
	}
	want := `{"pid":42,"window_id":73,"session":"session-secret","text":"text-secret","delay_ms":0,"scope":"window","delivery_mode":"background"}`
	if got.name != "type_text" || string(got.arguments) != want {
		t.Fatal("incorrect closed tool request")
	}
}

func TestBackgroundTextBounds(t *testing.T) {
	tests := []struct {
		name   string
		mutate func(*windowBackgroundTextRequest)
		cap    int
		want   error
	}{
		{"pid zero", func(r *windowBackgroundTextRequest) { r.Target.ProcessID = 0 }, 100, ErrInvalidTarget},
		{"pid negative", func(r *windowBackgroundTextRequest) { r.Target.ProcessID = -1 }, 100, ErrInvalidTarget},
		{"window zero", func(r *windowBackgroundTextRequest) { r.Target.WindowID = 0 }, 100, ErrInvalidTarget},
		{"window negative", func(r *windowBackgroundTextRequest) { r.Target.WindowID = -1 }, 100, ErrInvalidTarget},
		{"empty session", func(r *windowBackgroundTextRequest) { r.SessionLabel = "" }, 100, ErrInvalidSession},
		{"blank session", func(r *windowBackgroundTextRequest) { r.SessionLabel = " \n\t\u2003" }, 100, ErrInvalidSession},
		{"invalid session", func(r *windowBackgroundTextRequest) { r.SessionLabel = "session-secret\xff" }, 100, ErrInvalidSession},
		{"invalid text", func(r *windowBackgroundTextRequest) { r.Text = "text-secret\xff" }, 100, errInvalidText},
		{"zero cap", func(r *windowBackgroundTextRequest) {}, 0, errInvalidTextCap},
		{"negative cap", func(r *windowBackgroundTextRequest) {}, -1, errInvalidTextCap},
		{"below delay", func(r *windowBackgroundTextRequest) { r.DelayMS = -1 }, 100, errInvalidDelay},
		{"above delay", func(r *windowBackgroundTextRequest) { r.DelayMS = 201 }, 100, errInvalidDelay},
		{"min delay", func(r *windowBackgroundTextRequest) { r.DelayMS = math.MinInt64 }, 100, errInvalidDelay},
		{"max delay", func(r *windowBackgroundTextRequest) { r.DelayMS = math.MaxInt64 }, 100, errInvalidDelay},
		{"byte cap", func(r *windowBackgroundTextRequest) { r.Text = "aé🙂" }, 6, errInvalidText},
		{"exact byte cap", func(r *windowBackgroundTextRequest) { r.Text = "aé🙂" }, 7, nil},
		{"above byte cap", func(r *windowBackgroundTextRequest) { r.Text = "aé🙂" }, 8, nil},
		{"empty text", func(r *windowBackgroundTextRequest) { r.Text = "" }, 1, nil},
		{"positive maxima", func(r *windowBackgroundTextRequest) {
			r.Target = WindowTarget{math.MaxInt64, math.MaxInt64}
			r.DelayMS = 200
		}, 100, nil},
	}
	for _, tt := range tests {
		t.Run(tt.name, func(t *testing.T) {
			r := backgroundTextExample()
			tt.mutate(&r)
			got, err := buildWindowBackgroundTextRequest(r, tt.cap)
			if err != tt.want {
				t.Fatalf("unexpected error: %v", err)
			}
			if err != nil {
				if got.name != "" || len(got.arguments) != 0 {
					t.Fatal("request returned on error")
				}
				for _, verb := range []string{"%v", "%+v", "%#v", "%s", "%q"} {
					out := fmt.Sprintf(verb, err)
					if strings.Contains(out, "secret") || strings.Contains(out, r.Text) && r.Text != "" {
						t.Fatal("error leaked input")
					}
				}
			}
		})
	}
}

func TestBackgroundTextPreservesBytes(t *testing.T) {
	texts := []string{"", " \t\n\r ", "\uFFFD", "é e\u0301", "\"\\<> &\u2028\u2029", "\x00\x01\b\f\x1f", "agent</tool_call>"}
	// Exercise every ASCII control byte as well as ordinary escapes and Unicode.
	var controls strings.Builder
	for i := 0; i < 32; i++ {
		controls.WriteByte(byte(i))
	}
	texts = append(texts, controls.String())
	for _, text := range texts {
		r := backgroundTextExample()
		r.Text = text
		r.SessionLabel = " \tpublic-�-é\n "
		r.DelayMS = 200
		cap := len(text)
		if cap == 0 {
			cap = 1
		}
		got, err := buildWindowBackgroundTextRequest(r, cap)
		if err != nil {
			t.Fatal(err)
		}
		var args map[string]any
		if err = json.Unmarshal(got.arguments, &args); err != nil {
			t.Fatal(err)
		}
		if args["text"] != text || args["session"] != r.SessionLabel || args["delay_ms"] != float64(200) {
			t.Fatal("bytes changed")
		}
	}
}

func TestBackgroundTextFormatterRedacts(t *testing.T) {
	r := backgroundTextExample()
	for _, value := range []any{r, &r} {
		for _, verb := range []string{"%v", "%+v", "%#v", "%s", "%q", "%x", "%X", "%d", "%f", "%20.3v"} {
			if got := fmt.Sprintf(verb, value); got != "cua.windowBackgroundTextRequest[REDACTED]" {
				t.Fatal("formatter did not redact")
			}
		}
	}
}

func TestBackgroundTextSchemaSubset(t *testing.T) {
	data, err := os.ReadFile("testdata/type_text.schema-subset.json")
	if err != nil {
		t.Fatal(err)
	}
	var schema struct {
		Type       string   `json:"type"`
		Required   []string `json:"required"`
		Properties map[string]struct {
			Type    string   `json:"type"`
			Minimum *int64   `json:"minimum"`
			Maximum *int64   `json:"maximum"`
			Enum    []string `json:"enum"`
			Default string   `json:"default"`
		} `json:"properties"`
		AdditionalProperties bool `json:"additionalProperties"`
	}
	if err = json.Unmarshal(data, &schema); err != nil {
		t.Fatal(err)
	}
	if schema.Type != "object" || schema.AdditionalProperties || !reflect.DeepEqual(schema.Required, []string{"text"}) || len(schema.Properties) != 7 {
		t.Fatal("schema contract changed")
	}
	if !reflect.DeepEqual(schema.Properties["scope"].Enum, []string{"window", "desktop"}) || schema.Properties["scope"].Default != "window" || !reflect.DeepEqual(schema.Properties["delivery_mode"].Enum, []string{"background", "foreground"}) {
		t.Fatal("schema modes changed")
	}
	delay := schema.Properties["delay_ms"]
	if delay.Minimum == nil || delay.Maximum == nil || *delay.Minimum != 0 || *delay.Maximum != 200 {
		t.Fatal("schema delay bounds changed")
	}
	if schema.Properties["text"].Minimum != nil {
		t.Fatal("invented text bound")
	}
	for _, delayMS := range []int64{0, 1, 199, 200} {
		r := backgroundTextExample()
		r.DelayMS = delayMS
		req, err := buildWindowBackgroundTextRequest(r, 100)
		if err != nil {
			t.Fatal(err)
		}
		var args map[string]json.RawMessage
		if err = json.Unmarshal(req.arguments, &args); err != nil {
			t.Fatal(err)
		}
		if len(args) != len(schema.Properties) {
			t.Fatal("wire/schema fields differ")
		}
		for key, value := range args {
			p, ok := schema.Properties[key]
			if !ok {
				t.Fatal("unknown property")
			}
			switch p.Type {
			case "integer":
				var v int64
				if json.Unmarshal(value, &v) != nil {
					t.Fatal("not integer")
				}
				if p.Minimum != nil && v < *p.Minimum || p.Maximum != nil && v > *p.Maximum {
					t.Fatal("out of schema range")
				}
			case "string":
				var v string
				if json.Unmarshal(value, &v) != nil {
					t.Fatal("not string")
				}
				if len(p.Enum) > 0 {
					found := false
					for _, e := range p.Enum {
						found = found || v == e
					}
					if !found {
						t.Fatal("out of enum")
					}
				}
			default:
				t.Fatal("unsupported property type")
			}
		}
	}
	// Exact consumed types, not merely whichever schema types happen to be present.
	for key, typ := range map[string]string{"pid": "integer", "window_id": "integer", "session": "string", "text": "string", "delay_ms": "integer", "scope": "string", "delivery_mode": "string"} {
		if schema.Properties[key].Type != typ {
			t.Fatal("schema type drift")
		}
	}
}
