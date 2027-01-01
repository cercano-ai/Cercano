// Package capture validates capture metadata shape and exact consistency only.
// It does not establish freshness, liveness, authentication or authorization.
package capture

import (
	"errors"
	"fmt"
	"io"
	"math"
	"strings"
)

var (
	ErrShape    = errors.New("capture: invalid metadata shape")
	ErrMismatch = errors.New("capture: inconsistent metadata")
)

// Metadata is an internal typed value, not a transport contract. CaptureID and
// FrameID are opaque strings: nonblank values are preserved without normalization.
// ProcessID and WindowID are selectors, not proof of identity or ownership.
// Width and Height describe image dimensions; Scale has no conversion semantics
// here. No coordinate bounds, maximum dimensions or age policy are imposed.
type Metadata struct {
	CaptureID string
	ProcessID int64
	WindowID  int64
	Width     int64
	Height    int64
	Scale     float64
	FrameID   string
}

// Format redacts all fields for every fmt verb, like payloads.Key. Individually
// extracted fields remain sensitive and must not be logged by callers.
func (Metadata) Format(s fmt.State, _ rune) { _, _ = io.WriteString(s, "capture.Metadata{redacted}") }

// ValidateShape checks only nonblank IDs, positive selectors/dimensions and a
// finite positive scale. It neither mutates nor normalizes metadata.
func (m Metadata) ValidateShape() error {
	if strings.TrimSpace(m.CaptureID) == "" || strings.TrimSpace(m.FrameID) == "" ||
		m.ProcessID <= 0 || m.WindowID <= 0 || m.Width <= 0 || m.Height <= 0 ||
		m.Scale <= 0 || math.IsNaN(m.Scale) || math.IsInf(m.Scale, 0) {
		return ErrShape
	}
	return nil
}

// ValidateConsistency validates BOTH shapes before requiring exact field equality
// (including float64 equality, with no tolerance). Expected must be supplied by a
// trusted caller independently of untrusted wire labels; matching claims confer
// no trust. Success proves only shape and consistency, not freshness, liveness,
// authentication or authorization. There is no registry or execution side effect.
func ValidateConsistency(actual, expected Metadata) error {
	actualErr := actual.ValidateShape()
	expectedErr := expected.ValidateShape()
	if actualErr != nil || expectedErr != nil {
		return ErrShape
	}
	if actual != expected {
		return ErrMismatch
	}
	return nil
}
