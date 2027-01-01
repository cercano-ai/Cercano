package cua

import (
	"bytes"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"strconv"
	"unicode/utf8"
)

// ActionReportLimits are mandatory local bounds. Nesting counts container levels
// (the root object is level one); ListItems caps every array, including diagnostics.
// EvidenceItems additionally caps the evidence array before parsing its next item.
type ActionReportLimits struct{ JSONBytes, Nesting, ListItems, EvidenceItems int }

var (
	ErrActionReportLimits = errors.New("cua: positive action report limits required")
	ErrActionReportShape  = errors.New("cua: invalid structured action report")
	ErrActionReportBound  = errors.New("cua: action report exceeds local limits")
)

// These enums describe producer reports, not independently verified effects.
type ReportedEffect string

const (
	ReportedConfirmed     ReportedEffect = "confirmed"
	ReportedPartial       ReportedEffect = "partial"
	ReportedUnverifiable  ReportedEffect = "unverifiable"
	ReportedSuspectedNoop ReportedEffect = "suspected_noop"
	ReportedRefused       ReportedEffect = "refused"
)

type ReportedRoute string

const (
	ReportedAccessibility   ReportedRoute = "accessibility"
	ReportedSyntheticEvents ReportedRoute = "synthetic_events"
	ReportedGlobalInput     ReportedRoute = "global_input"
	ReportedSystemAPI       ReportedRoute = "system_api"
	ReportedDOM             ReportedRoute = "dom"
	ReportedTrustedInput    ReportedRoute = "trusted_input"
)

type ReportedDeliveryMode string

const (
	ReportedBackground    ReportedDeliveryMode = "background"
	ReportedForeground    ReportedDeliveryMode = "foreground"
	ReportedNotApplicable ReportedDeliveryMode = "not_applicable"
	ReportedUnknown       ReportedDeliveryMode = "unknown"
)

type ReportedEvidenceKind string

const (
	ReportedValueReadback ReportedEvidenceKind = "value_readback"
	ReportedWindowChange  ReportedEvidenceKind = "window_change"
)

// ActionReport retains only static enums and an optional uint32 count. Nil count
// means absent/null, distinct from explicit zero. Nil evidence means absent/null;
// a nonnil empty slice means an explicitly empty list. Nothing here authorizes an
// action or establishes target attribution, acceptance, or physical effect.
type ActionReport struct {
	Effect         ReportedEffect
	Route          ReportedRoute
	DeliveryMode   *ReportedDeliveryMode
	DeliveredCount *uint32
	EvidenceKinds  []ReportedEvidenceKind
}

func (ActionReport) Format(s fmt.State, _ rune) { io.WriteString(s, "cua.ActionReport[REDACTED]") }

// DecodeActionReport accepts ONLY the pinned shared ActionResult structured
// record, not a click response, MCP result, or error envelope. It performs no I/O.
// Diagnostics are shape-checked then discarded, never exposed as instructions.
func DecodeActionReport(data []byte, l ActionReportLimits) (ActionReport, error) {
	fail := func(err error) (ActionReport, error) { return ActionReport{}, err }
	if l.JSONBytes <= 0 || l.Nesting <= 0 || l.ListItems <= 0 || l.EvidenceItems <= 0 {
		return fail(ErrActionReportLimits)
	}
	if len(data) > l.JSONBytes {
		return fail(ErrActionReportBound)
	}
	if !utf8.Valid(data) {
		return fail(ErrActionReportShape)
	}
	d := json.NewDecoder(bytes.NewReader(data))
	d.UseNumber()
	v, err := readActionReportValue(d, 0, l, false)
	if err != nil {
		return fail(err)
	}
	if _, err := d.Token(); err != io.EOF {
		return fail(ErrActionReportShape)
	}
	m, ok := v.(map[string]any)
	if !ok || !reportKeys(m, "effect", "route", "delivery", "evidence", "escalation", "summary", "error", "hint", "next_call", "fast_path") {
		return fail(ErrActionReportShape)
	}
	effect, ok := reportEnum(m["effect"], "confirmed", "partial", "unverifiable", "suspected_noop", "refused")
	if !ok {
		return fail(ErrActionReportShape)
	}
	route, ok := reportEnum(m["route"], "accessibility", "synthetic_events", "global_input", "system_api", "dom", "trusted_input")
	if !ok {
		return fail(ErrActionReportShape)
	}
	r := ActionReport{Effect: ReportedEffect(effect), Route: ReportedRoute(route)}
	if v := m["delivery"]; v != nil {
		obj, ok := v.(map[string]any)
		if !ok || !reportKeys(obj, "mode", "delivered_count") {
			return fail(ErrActionReportShape)
		}
		mode, ok := reportEnum(obj["mode"], "background", "foreground", "not_applicable", "unknown")
		if !ok {
			return fail(ErrActionReportShape)
		}
		typed := ReportedDeliveryMode(mode)
		r.DeliveryMode = &typed
		if v := obj["delivered_count"]; v != nil {
			n, ok := v.(json.Number)
			if !ok {
				return fail(ErrActionReportShape)
			}
			count, err := strconv.ParseUint(string(n), 10, 32)
			if err != nil {
				return fail(ErrActionReportShape)
			}
			c := uint32(count)
			r.DeliveredCount = &c
		}
	}
	if v := m["evidence"]; v != nil {
		items, ok := v.([]any)
		if !ok {
			return fail(ErrActionReportShape)
		}
		r.EvidenceKinds = make([]ReportedEvidenceKind, 0, len(items))
		for _, item := range items {
			obj, ok := item.(map[string]any)
			if !ok || !reportKeys(obj, "kind", "detail") || !reportOptionalString(obj["detail"]) {
				return fail(ErrActionReportShape)
			}
			kind, ok := reportEnum(obj["kind"], "value_readback", "window_change")
			if !ok {
				return fail(ErrActionReportShape)
			}
			r.EvidenceKinds = append(r.EvidenceKinds, ReportedEvidenceKind(kind))
		}
	}
	if !reportOptionalString(m["summary"]) || !reportOptionalString(m["hint"]) {
		return fail(ErrActionReportShape)
	}
	if v := m["error"]; v != nil {
		obj, ok := v.(map[string]any)
		if !ok || !reportKeys(obj, "code", "hint") || !reportString(obj["code"]) || !reportOptionalString(obj["hint"]) {
			return fail(ErrActionReportShape)
		}
	}
	if v := m["escalation"]; v != nil {
		obj, ok := v.(map[string]any)
		if !ok || !reportKeys(obj, "target", "reason") {
			return fail(ErrActionReportShape)
		}
		if _, ok := reportEnum(obj["target"], "pixel", "foreground", "page", "session"); !ok {
			return fail(ErrActionReportShape)
		}
		if _, ok := reportEnum(obj["reason"], "route_unavailable", "delivery_failed", "effect_unconfirmed", "suspected_noop", "permission_required"); !ok {
			return fail(ErrActionReportShape)
		}
	}
	if v := m["next_call"]; v != nil {
		obj, ok := v.(map[string]any)
		if !ok || !reportKeys(obj, "tool", "arguments") || !reportString(obj["tool"]) {
			return fail(ErrActionReportShape)
		}
		if _, ok := obj["arguments"].(map[string]any); !ok {
			return fail(ErrActionReportShape)
		}
	}
	if v := m["fast_path"]; v != nil {
		if _, ok := v.(map[string]any); !ok {
			return fail(ErrActionReportShape)
		}
	}
	if (r.Effect == ReportedConfirmed && len(r.EvidenceKinds) == 0) ||
		(r.Effect == ReportedPartial && r.DeliveredCount == nil) ||
		(r.Effect == ReportedRefused && (m["delivery"] != nil || m["evidence"] != nil)) ||
		(r.Effect != ReportedRefused && m["error"] != nil) {
		return fail(ErrActionReportShape)
	}
	return r, nil
}

func reportString(v any) bool         { _, ok := v.(string); return ok }
func reportOptionalString(v any) bool { return v == nil || reportString(v) }
func reportEnum(v any, allowed ...string) (string, bool) {
	s, ok := v.(string)
	if ok {
		for _, a := range allowed {
			if s == a {
				return a, true
			}
		}
	}
	return "", false
}
func reportKeys(m map[string]any, allowed ...string) bool {
	for k := range m {
		found := false
		for _, a := range allowed {
			if k == a {
				found = true
				break
			}
		}
		if !found {
			return false
		}
	}
	return true
}

// Like readResultValue, reject duplicate keys at every level before overwriting.
// Unlike the observation parser, all arrays and container depth have caller caps.
// Byte length is checked first, bounding even discarded object keys/string tokens.
func readActionReportValue(d *json.Decoder, depth int, l ActionReportLimits, evidence bool) (any, error) {
	t, err := d.Token()
	if err != nil {
		return nil, ErrActionReportShape
	}
	delim, ok := t.(json.Delim)
	if !ok {
		return t, nil
	}
	if depth >= l.Nesting {
		return nil, ErrActionReportBound
	}
	switch delim {
	case '{':
		m := make(map[string]any)
		for d.More() {
			key, err := d.Token()
			if err != nil {
				return nil, ErrActionReportShape
			}
			k, ok := key.(string)
			if !ok {
				return nil, ErrActionReportShape
			}
			if _, exists := m[k]; exists {
				return nil, ErrActionReportShape
			}
			v, err := readActionReportValue(d, depth+1, l, depth == 0 && k == "evidence")
			if err != nil {
				return nil, err
			}
			m[k] = v
		}
		if end, err := d.Token(); err != nil || end != json.Delim('}') {
			return nil, ErrActionReportShape
		}
		return m, nil
	case '[':
		a := make([]any, 0)
		for d.More() {
			if len(a) >= l.ListItems || (evidence && len(a) >= l.EvidenceItems) {
				return nil, ErrActionReportBound
			}
			v, err := readActionReportValue(d, depth+1, l, false)
			if err != nil {
				return nil, err
			}
			a = append(a, v)
		}
		if end, err := d.Token(); err != nil || end != json.Delim(']') {
			return nil, ErrActionReportShape
		}
		return a, nil
	default:
		return nil, ErrActionReportShape
	}
}
