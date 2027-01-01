// Package cua contains private Cua request translation and bounded result decoding.
// It implements no transport, native calls or authorization. Execution uses only
// an explicitly injected trusted Exchange.
package cua

import (
	"encoding/json"
	"errors"
	"strings"
	"unicode/utf8"
)

// WindowTarget identifies an already selected window. Both IDs must be positive.
// These numbers are selectors, not authenticated identity or proof of ownership.
type WindowTarget struct {
	ProcessID int64
	WindowID  int64
}

// ObservationLimits are mandatory caller-selected bounds, including when a
// modality is disabled. No production quotas or driver defaults are adopted.
// ImageMaxDimension is a positive long-edge pixel cap (never native/unbounded).
// AXMaxNodes and AXMaxDepth must be positive; AXTimeoutMS is 100..120000 inclusive.
// The driver's schema specifies no upper bound on dimension, nodes or depth.
type ObservationLimits struct {
	ImageMaxDimension int64
	AXMaxNodes        int64
	AXMaxDepth        int64
	AXTimeoutMS       int64
}

// WindowObservationRequest is client-neutral input for a full window snapshot.
// SessionLabel must be a nonempty valid UTF-8 backend-owned public label, repeated within
// its intended session. The trusted backend supplies it; it grants no authority.
// At least one modality must be enabled. This type is not a wire/API contract.
type WindowObservationRequest struct {
	Target                   WindowTarget
	SessionLabel             string
	Limits                   ObservationLimits
	IncludeScreenshot        bool
	IncludeAccessibilityTree bool
}

var (
	ErrInvalidTarget     = errors.New("cua: positive process and window IDs required")
	ErrInvalidSession    = errors.New("cua: nonempty backend session label required")
	ErrInvalidLimits     = errors.New("cua: explicit valid observation limits required")
	ErrInvalidModalities = errors.New("cua: at least one observation modality required")
)

// Validate checks request shape only. It does not validate a live window,
// authenticate the session label, check grants, or dispatch an observation.
// Errors are static and contain no caller values.
func (r WindowObservationRequest) Validate() error {
	if r.Target.ProcessID <= 0 || r.Target.WindowID <= 0 {
		return ErrInvalidTarget
	}
	if !utf8.ValidString(r.SessionLabel) || strings.TrimSpace(r.SessionLabel) == "" {
		return ErrInvalidSession
	}
	if r.Limits.ImageMaxDimension <= 0 || r.Limits.AXMaxNodes <= 0 || r.Limits.AXMaxDepth <= 0 ||
		r.Limits.AXTimeoutMS < 100 || r.Limits.AXTimeoutMS > 120000 {
		return ErrInvalidLimits
	}
	if !r.IncludeScreenshot && !r.IncludeAccessibilityTree {
		return ErrInvalidModalities
	}
	return nil
}

// toolRequest and its fixed tool name are private backend implementation details.
// There is deliberately no raw-argument input or arbitrary execution method.
type toolRequest struct {
	name      string
	arguments json.RawMessage
}

// windowStateArguments is an allowlist, not an open-ended Cua argument map.
// No since means full snapshot (not full_output, which expands representations).
// max_image_dimension explicitly overrides session/global settings; zero (native
// resolution) is forbidden here. No output file, query, or foreground action.
type windowStateArguments struct {
	PID                      int64  `json:"pid"`
	WindowID                 int64  `json:"window_id"`
	Session                  string `json:"session"`
	MaxImageDimension        int64  `json:"max_image_dimension"`
	MaxElements              int64  `json:"max_elements"`
	MaxDepth                 int64  `json:"max_depth"`
	TimeoutMS                int64  `json:"timeout_ms"`
	IncludeScreenshot        bool   `json:"include_screenshot"`
	IncludeAccessibilityTree bool   `json:"include_accessibility_tree"`
	ScreenshotFormat         string `json:"screenshot_format"`
	TreeFormat               string `json:"tree_format"`
	DisplayOnly              bool   `json:"display_only"`
	FullOutput               bool   `json:"full_output"`
	Verbose                  bool   `json:"verbose"`
}

func buildWindowStateRequest(r WindowObservationRequest) (toolRequest, error) {
	if err := r.Validate(); err != nil {
		return toolRequest{}, err
	}
	args := windowStateArguments{
		PID: r.Target.ProcessID, WindowID: r.Target.WindowID, Session: r.SessionLabel,
		MaxImageDimension: r.Limits.ImageMaxDimension, MaxElements: r.Limits.AXMaxNodes,
		MaxDepth: r.Limits.AXMaxDepth, TimeoutMS: r.Limits.AXTimeoutMS,
		IncludeScreenshot: r.IncludeScreenshot, IncludeAccessibilityTree: r.IncludeAccessibilityTree,
		ScreenshotFormat: "png", TreeFormat: "markdown",
		DisplayOnly: false, FullOutput: false, Verbose: false,
	}
	// This closed struct contains only JSON-supported scalar types.
	arguments, err := json.Marshal(args)
	if err != nil {
		return toolRequest{}, errors.New("cua: cannot encode observation request")
	}
	return toolRequest{name: "get_window_state", arguments: arguments}, nil
}
