package cua

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"math"
	"strings"
	"unicode/utf8"
)

// ClickDelivery is an explicit per-request delivery choice, never an escalation policy.
type ClickDelivery string

const (
	ClickBackground ClickDelivery = "background"
	ClickForeground ClickDelivery = "foreground"
)

// WindowPixelClickRequest describes one left click in delivered screenshot pixels.
// ImageWidth and ImageHeight are caller-supplied local bounds, not wire fields.
// CaptureID is opaque here: only nonblank valid UTF-8 shape is checked, not driver syntax or
// admission. SessionLabel and CaptureID are preserved exactly, without trimming.
// No generic capture.Metadata is used: its FrameID/Scale semantics do not align.
// This value conveys no freshness, live identity, actionability or authorization.
// Exact target/capture provenance, grants and foreground approval remain trusted
// composition gates. There is deliberately no execution API for this request.
type WindowPixelClickRequest struct {
	Target                  WindowTarget
	SessionLabel            string
	CaptureID               string
	X, Y                    float64
	ImageWidth, ImageHeight int64
	Delivery                ClickDelivery
}

// Format redacts every fmt verb on both values and nonnil pointers. Direct field
// access/serialization remains sensitive and must not be logged.
func (WindowPixelClickRequest) Format(s fmt.State, _ rune) {
	_, _ = io.WriteString(s, "cua.WindowPixelClickRequest[REDACTED]")
}

var (
	ErrInvalidClickCapture  = errors.New("cua: nonblank click capture ID required")
	ErrInvalidClickDelivery = errors.New("cua: explicit background or foreground click delivery required")
	ErrInvalidClickPoint    = errors.New("cua: finite in-image click coordinates and positive image dimensions required")
)

// Validate checks construction shape only. Bounds do not authenticate the image,
// capture or target. No scale/frame conversion or permission/age policy occurs.
func (r WindowPixelClickRequest) Validate() error {
	if r.Target.ProcessID <= 0 || r.Target.WindowID <= 0 {
		return ErrInvalidTarget
	}
	if !utf8.ValidString(r.SessionLabel) || strings.TrimSpace(r.SessionLabel) == "" {
		return ErrInvalidSession
	}
	if !utf8.ValidString(r.CaptureID) || strings.TrimSpace(r.CaptureID) == "" {
		return ErrInvalidClickCapture
	}
	if r.Delivery != ClickBackground && r.Delivery != ClickForeground {
		return ErrInvalidClickDelivery
	}
	// For nonnegative finite points, truncation preserves the exclusive integer
	// bound without rounding large int64 dimensions through float64. Guard the
	// int64 conversion first; 2^63 is beyond every positive int64 dimension.
	if r.ImageWidth <= 0 || r.ImageHeight <= 0 || math.IsNaN(r.X) || math.IsNaN(r.Y) ||
		math.IsInf(r.X, 0) || math.IsInf(r.Y, 0) || r.X < 0 || r.Y < 0 ||
		r.X >= 0x1p63 || r.Y >= 0x1p63 ||
		int64(r.X) >= r.ImageWidth || int64(r.Y) >= r.ImageHeight {
		return ErrInvalidClickPoint
	}
	return nil
}

// Closed pinned ToolDef subset; dimensions are intentionally absent. No AX,
// modifiers, zoom, output path, desktop mode or caller-selected button/count.
type windowPixelClickArguments struct {
	PID       int64         `json:"pid"`
	WindowID  int64         `json:"window_id"`
	Session   string        `json:"session"`
	CaptureID string        `json:"capture_id"`
	X         float64       `json:"x"`
	Y         float64       `json:"y"`
	Delivery  ClickDelivery `json:"delivery_mode"`
	Scope     string        `json:"scope"`
	Count     int           `json:"count"`
	Button    string        `json:"button"`
}

func buildWindowPixelClickRequest(r WindowPixelClickRequest) (toolRequest, error) {
	if err := r.Validate(); err != nil {
		return toolRequest{}, err
	}
	args := windowPixelClickArguments{
		PID: r.Target.ProcessID, WindowID: r.Target.WindowID, Session: r.SessionLabel,
		CaptureID: r.CaptureID, X: r.X, Y: r.Y, Delivery: r.Delivery,
		Scope: "window", Count: 1, Button: "left",
	}
	arguments, err := json.Marshal(args)
	if err != nil {
		return toolRequest{}, errors.New("cua: cannot encode click request")
	}
	return toolRequest{name: "click", arguments: arguments}, nil
}
