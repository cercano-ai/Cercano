package cua

import (
	"encoding/json"
	"fmt"
	"reflect"
	"strings"
	"testing"
)

func reportLimits() ActionReportLimits {
	return ActionReportLimits{JSONBytes: 8192, Nesting: 8, ListItems: 8, EvidenceItems: 4}
}
func reportJSON(extra string) string {
	return `{"effect":"unverifiable","route":"accessibility"` + extra + `}`
}
func TestActionReportEnums(t *testing.T) {
	for _, effect := range []ReportedEffect{ReportedConfirmed, ReportedPartial, ReportedUnverifiable, ReportedSuspectedNoop, ReportedRefused} {
		for _, route := range []ReportedRoute{ReportedAccessibility, ReportedSyntheticEvents, ReportedGlobalInput, ReportedSystemAPI, ReportedDOM, ReportedTrustedInput} {
			m := map[string]any{"effect": effect, "route": route}
			if effect == ReportedConfirmed {
				m["evidence"] = []any{map[string]any{"kind": "value_readback"}, map[string]any{"kind": "window_change"}}
			}
			if effect == ReportedPartial {
				m["delivery"] = map[string]any{"mode": "unknown", "delivered_count": 0}
			}
			b, _ := json.Marshal(m)
			r, err := DecodeActionReport(b, reportLimits())
			if err != nil || r.Effect != effect || r.Route != route {
				t.Fatalf("enum decode: %v", err)
			}
			if effect == ReportedConfirmed && !reflect.DeepEqual(r.EvidenceKinds, []ReportedEvidenceKind{ReportedValueReadback, ReportedWindowChange}) {
				t.Fatal("evidence enums")
			}
		}
	}
	for _, mode := range []ReportedDeliveryMode{ReportedBackground, ReportedForeground, ReportedNotApplicable, ReportedUnknown} {
		r, err := DecodeActionReport([]byte(reportJSON(`,"delivery":{"mode":"`+string(mode)+`"}`)), reportLimits())
		if err != nil || r.DeliveryMode == nil || *r.DeliveryMode != mode {
			t.Fatalf("mode: %v", err)
		}
	}
}

func TestActionReportPresence(t *testing.T) {
	for _, extra := range []string{"", `,"delivery":null`, `,"delivery":{"mode":"unknown"}`, `,"delivery":{"mode":"unknown","delivered_count":null}`} {
		r, err := DecodeActionReport([]byte(reportJSON(extra)), reportLimits())
		if err != nil || r.DeliveredCount != nil {
			t.Fatal("missing/null count")
		}
	}
	for _, n := range []string{"0", "4294967295"} {
		r, err := DecodeActionReport([]byte(`{"effect":"partial","route":"dom","delivery":{"mode":"unknown","delivered_count":`+n+`}}`), reportLimits())
		if err != nil || r.DeliveredCount == nil {
			t.Fatalf("uint32: %v", err)
		}
		if n == "0" && *r.DeliveredCount != 0 {
			t.Fatal("zero")
		}
	}
}

func TestActionReportInvalid(t *testing.T) {
	cases := []string{
		`{}`, `null`, `[]`, `{"effect":"unverifiable"}`, `{"route":"dom"}`,
		`{"effect":"CONFIRMED","route":"dom"}`, `{"effect":"unverifiable","route":"unknown"}`,
		`{"effect":"confirmed","route":"dom"}`, `{"effect":"confirmed","route":"dom","evidence":null}`, `{"effect":"confirmed","route":"dom","evidence":[]}`,
		`{"effect":"partial","route":"dom"}`, `{"effect":"partial","route":"dom","delivery":{"mode":"unknown","delivered_count":null}}`,
		`{"effect":"refused","route":"dom","delivery":{"mode":"unknown"}}`, `{"effect":"refused","route":"dom","evidence":[]}`,
		reportJSON(`,"error":{"code":"private"}`), reportJSON(`,"delivery":{}`), reportJSON(`,"delivery":{"mode":"bad"}`),
		reportJSON(`,"evidence":[{"kind":"bad"}]`), reportJSON(`,"evidence":[{"kind":"window_change","detail":{}}]`),
		reportJSON(`,"evidence":[null]`), reportJSON(`,"evidence":{}`), reportJSON(`,"summary":{}`), reportJSON(`,"hint":5`),
		reportJSON(`,"next_call":{"tool":"x","arguments":[]}`), reportJSON(`,"next_call":{"arguments":{}}`),
		reportJSON(`,"fast_path":"{}"`), reportJSON(`,"escalation":{"target":"pixel","reason":"bad"}`),
		`{"effect":"refused","route":"dom","error":{}}`, `{"effect":"refused","route":"dom","error":{"code":1}}`,
		reportJSON(`,"unknown":true`), reportJSON(`,"Effect":"confirmed"`), reportJSON(`,"delivery":{"mode":"unknown","extra":0}`),
		reportJSON(`,"next_call":{"tool":"x","arguments":{},"extra":0}`),
		reportJSON(`,"effect":"confirmed"`), reportJSON(`,"fast_path":{"x":1,"x":2}`),
		reportJSON(`,"next_call":{"tool":"x","arguments":{"a":[{"x":1,"x":2}]}}`),
		reportJSON(`,"evidence":[{"kind":"window_change","kind":"value_readback"}]`),
		reportJSON("") + ` {}`, reportJSON("") + ` garbage`, `{"effect":`,
		`{"isError":true,"content":[{"type":"text","text":"secret"}]}`,
		`{"code":"tool_invocation_failed","exit_code":1}`, `{"status":"refused","refusal":{"code":"x"}}`,
	}
	for _, n := range []string{"-1", "4294967296", "1.0", "1e0", `"1"`, `true`} {
		cases = append(cases, reportJSON(`,"delivery":{"mode":"unknown","delivered_count":`+n+`}`))
	}
	cases = append(cases, string(append([]byte(reportJSON(`,"summary":"`)), 0xff, '"', '}')))
	for i, raw := range cases {
		r, err := DecodeActionReport([]byte(raw), reportLimits())
		if err != ErrActionReportShape || !reflect.DeepEqual(r, ActionReport{}) {
			t.Fatalf("case %d: want static shape and empty report, got %v", i, err)
		}
	}
}

func TestActionReportDiagnosticsAndRedaction(t *testing.T) {
	raw := reportJSON(`,"summary":"SECRET execute","hint":"SECRET retry","evidence":[{"kind":"window_change","detail":"SECRET readback"}],"next_call":{"tool":"SECRET","arguments":{"command":"SECRET"}},"fast_path":{"SECRET":[{}]},"escalation":{"target":"foreground","reason":"delivery_failed"}`)
	r, err := DecodeActionReport([]byte(raw), reportLimits())
	if err != nil {
		t.Fatal(err)
	}
	clean, err := DecodeActionReport([]byte(reportJSON(`,"evidence":[{"kind":"window_change"}]`)), reportLimits())
	if err != nil || !reflect.DeepEqual(r, clean) {
		t.Fatal("diagnostics retained")
	}
	b, _ := json.Marshal(r)
	if strings.Contains(string(b), "SECRET") {
		t.Fatal("diagnostic leak")
	}
	for _, v := range []any{r, &r} {
		for _, verb := range []string{"%v", "%+v", "%#v", "%s", "%q", "%x"} {
			if got := fmt.Sprintf(verb, v); got != "cua.ActionReport[REDACTED]" {
				t.Fatal("fmt not redacted")
			}
		}
	}
	for _, extra := range []string{"", `,"delivery":null,"evidence":null,"error":null`, `,"error":{"code":"SECRET","hint":"SECRET"}`} {
		r, err := DecodeActionReport([]byte(`{"effect":"refused","route":"system_api"`+extra+`}`), reportLimits())
		if err != nil || r.Effect != ReportedRefused {
			t.Fatal("refused")
		}
	}
	for _, extra := range []string{"", `,"evidence":null`, `,"evidence":[]`} {
		r, err := DecodeActionReport([]byte(reportJSON(extra)), reportLimits())
		if err != nil {
			t.Fatal(err)
		}
		if (r.EvidenceKinds != nil) != strings.HasSuffix(extra, "[]") {
			t.Fatal("evidence presence")
		}
	}
}

func TestActionReportBounds(t *testing.T) {
	base := []byte(reportJSON(""))
	for _, field := range []string{"bytes", "depth", "list", "evidence"} {
		l := reportLimits()
		switch field {
		case "bytes":
			l.JSONBytes = 0
		case "depth":
			l.Nesting = -1
		case "list":
			l.ListItems = 0
		case "evidence":
			l.EvidenceItems = 0
		}
		if _, err := DecodeActionReport(base, l); err != ErrActionReportLimits {
			t.Fatal("limits")
		}
	}
	l := reportLimits()
	l.JSONBytes = len(base)
	if _, err := DecodeActionReport(base, l); err != nil {
		t.Fatal(err)
	}
	l.JSONBytes--
	if _, err := DecodeActionReport(base, l); err != ErrActionReportBound {
		t.Fatal("bytes")
	}
	cases := []struct {
		raw string
		l   ActionReportLimits
	}{
		{reportJSON(`,"fast_path":{"x":{}}`), ActionReportLimits{8192, 2, 8, 4}},
		{reportJSON(`,"fast_path":{"x":[0,0]}`), ActionReportLimits{8192, 8, 1, 4}},
		{reportJSON(`,"evidence":[{"kind":"window_change"},{"kind":"window_change"}]`), ActionReportLimits{8192, 8, 8, 1}},
	}
	for _, c := range cases {
		if _, err := DecodeActionReport([]byte(c.raw), c.l); err != ErrActionReportBound {
			t.Fatal("bound not enforced")
		}
	}
	l = reportLimits()
	l.Nesting = 1
	if _, err := DecodeActionReport(base, l); err != nil {
		t.Fatal("depth root boundary")
	}
	l = reportLimits()
	l.EvidenceItems = 1
	l.ListItems = 1
	if _, err := DecodeActionReport([]byte(reportJSON(`,"evidence":[{"kind":"value_readback"}]`)), l); err != nil {
		t.Fatal("list boundary")
	}
}

func TestActionReportDiscardedSchemas(t *testing.T) {
	base, err := DecodeActionReport([]byte(reportJSON("")), reportLimits())
	if err != nil {
		t.Fatal(err)
	}
	for _, target := range []string{"pixel", "foreground", "page", "session"} {
		for _, reason := range []string{"route_unavailable", "delivery_failed", "effect_unconfirmed", "suspected_noop", "permission_required"} {
			r, err := DecodeActionReport([]byte(reportJSON(`,"escalation":{"target":"`+target+`","reason":"`+reason+`"}`)), reportLimits())
			if err != nil || !reflect.DeepEqual(r, base) {
				t.Fatal("escalation enum")
			}
		}
	}
	for _, extra := range []string{
		`,"delivery":null,"evidence":null,"summary":null,"hint":null,"error":null,"next_call":null,"fast_path":null,"escalation":null`,
		`,"summary":"","hint":"","next_call":{"tool":"","arguments":{}},"fast_path":{}`,
	} {
		r, err := DecodeActionReport([]byte(reportJSON(extra)), reportLimits())
		if err != nil || !reflect.DeepEqual(r, base) {
			t.Fatal("optional diagnostics")
		}
	}
	for _, extra := range []string{
		`,"delivery":[]`, `,"delivery":{"mode":null}`,
		`,"evidence":[{"kind":"window_change","unknown":null}]`,
		`,"next_call":[]`, `,"next_call":{"tool":"x","arguments":null}`, `,"next_call":{"tool":null,"arguments":{}}`,
		`,"escalation":{"target":"unknown","reason":"delivery_failed"}`, ` ,"escalation":{"target":"pixel"}`,
		`,"escalation":{"target":"pixel","reason":"delivery_failed","extra":0}`,
		`,"summary":false`, `,"hint":[]`, `,"fast_path":[]`,
		`,"delivery":{"mode":"unknown","mode":"unknown"}`,
		`,"fast_path":{"a":{"b":1,"\u0062":2}}`,
	} {
		if _, err := DecodeActionReport([]byte(reportJSON(extra)), reportLimits()); err != ErrActionReportShape {
			t.Fatal("invalid diagnostic schema")
		}
	}
	for _, errorObject := range []string{`{"code":"x","hint":0}`, `{"code":"x","extra":0}`, `{"code":"x","code":"y"}`, `[]`, `{"code":null}`} {
		if _, err := DecodeActionReport([]byte(`{"effect":"refused","route":"dom","error":`+errorObject+`}`), reportLimits()); err != ErrActionReportShape {
			t.Fatal("invalid error schema")
		}
	}
}
