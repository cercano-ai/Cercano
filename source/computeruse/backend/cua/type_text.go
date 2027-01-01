package cua

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"strings"
	"unicode/utf8"
)

// windowBackgroundTextRequest constructs only a window/background type_text
// request. Target is an already selected pair of positive IDs, not verified
// identity. SessionLabel is preserved exactly. Text may be empty: the pinned
// require_str parser accepts every string, without a nonempty constraint.
// No content filtering, normalization, focus selection or delivery occurs here.
// Direct field access and serialization are sensitive; do not log them.
type windowBackgroundTextRequest struct {
	Target       WindowTarget
	SessionLabel string
	Text         string
	DelayMS      int64
}

// Format redacts ordinary fmt formatting on values and nonnil pointers.
// This is not a universal fmt-verb guarantee (e.g. %p bypasses Format).
func (windowBackgroundTextRequest) Format(s fmt.State, _ rune) {
	_, _ = io.WriteString(s, "cua.windowBackgroundTextRequest[REDACTED]")
}

var (
	errInvalidTextCap = errors.New("cua: positive caller-selected text byte cap required")
	errInvalidText    = errors.New("cua: valid UTF-8 text within caller-selected byte cap required")
	errInvalidDelay   = errors.New("cua: text delay must be 0..200 milliseconds")
)

// buildWindowBackgroundTextRequest is pure construction, not an execution API.
// maxTextBytes is mandatory and caller-selected, with no production default.
// The cap counts UTF-8 input bytes, not runes or JSON-escaped wire bytes.
func buildWindowBackgroundTextRequest(r windowBackgroundTextRequest, maxTextBytes int) (toolRequest, error) {
	if r.Target.ProcessID <= 0 || r.Target.WindowID <= 0 {
		return toolRequest{}, ErrInvalidTarget
	}
	if !utf8.ValidString(r.SessionLabel) || strings.TrimSpace(r.SessionLabel) == "" {
		return toolRequest{}, ErrInvalidSession
	}
	if maxTextBytes <= 0 {
		return toolRequest{}, errInvalidTextCap
	}
	if !utf8.ValidString(r.Text) || len(r.Text) > maxTextBytes {
		return toolRequest{}, errInvalidText
	}
	if r.DelayMS < 0 || r.DelayMS > 200 {
		return toolRequest{}, errInvalidDelay
	}
	// Closed consumed ToolDef subset: no coordinates, element token, clipboard,
	// arbitrary flags, or caller-selectable scope/delivery.
	args := struct {
		PID          int64  `json:"pid"`
		WindowID     int64  `json:"window_id"`
		Session      string `json:"session"`
		Text         string `json:"text"`
		DelayMS      int64  `json:"delay_ms"`
		Scope        string `json:"scope"`
		DeliveryMode string `json:"delivery_mode"`
	}{r.Target.ProcessID, r.Target.WindowID, r.SessionLabel, r.Text, r.DelayMS, "window", "background"}
	arguments, err := json.Marshal(args)
	if err != nil {
		return toolRequest{}, errors.New("cua: cannot encode background text request")
	}
	return toolRequest{name: "type_text", arguments: arguments}, nil
}
