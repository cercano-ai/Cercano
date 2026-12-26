package capture

import (
	"fmt"
	"math"
	"strings"
	"testing"
)

func validMetadata() Metadata {
	return Metadata{CaptureID: " private-capture ", ProcessID: 12, WindowID: 34, Width: 800, Height: 600, Scale: 1.5, FrameID: " private-frame "}
}

// Compare float bits so even NaN inputs can be checked for mutation.
func unchanged(a, b Metadata) bool {
	as, bs := math.Float64bits(a.Scale), math.Float64bits(b.Scale)
	a.Scale, b.Scale = 0, 0
	return a == b && as == bs
}

func TestMalformedShapes(t *testing.T) {
	cases := map[string]func(*Metadata){
		"capture empty":           func(m *Metadata) { m.CaptureID = "" },
		"capture blank":           func(m *Metadata) { m.CaptureID = " \t\n\u2003" },
		"frame empty":             func(m *Metadata) { m.FrameID = "" },
		"frame blank":             func(m *Metadata) { m.FrameID = " \t\n\u2003" },
		"process zero":            func(m *Metadata) { m.ProcessID = 0 },
		"process negative":        func(m *Metadata) { m.ProcessID = -1 },
		"window zero":             func(m *Metadata) { m.WindowID = 0 },
		"window negative":         func(m *Metadata) { m.WindowID = -1 },
		"width zero":              func(m *Metadata) { m.Width = 0 },
		"width negative":          func(m *Metadata) { m.Width = -1 },
		"height zero":             func(m *Metadata) { m.Height = 0 },
		"height negative":         func(m *Metadata) { m.Height = -1 },
		"scale zero":              func(m *Metadata) { m.Scale = 0 },
		"scale negative":          func(m *Metadata) { m.Scale = -1 },
		"scale NaN":               func(m *Metadata) { m.Scale = math.NaN() },
		"scale positive infinity": func(m *Metadata) { m.Scale = math.Inf(1) },
		"scale negative infinity": func(m *Metadata) { m.Scale = math.Inf(-1) },
	}
	for name, change := range cases {
		t.Run(name, func(t *testing.T) {
			good, bad := validMetadata(), validMetadata()
			change(&bad)
			before := bad
			if bad.ValidateShape() != ErrShape {
				t.Fatal("accepted invalid shape")
			}
			for _, pair := range [][2]Metadata{{bad, good}, {good, bad}, {bad, bad}, {bad, {}}} {
				a, e := pair[0], pair[1]
				if ValidateConsistency(a, e) != ErrShape {
					t.Fatal("invalid side did not produce shape error")
				}
				if !unchanged(a, pair[0]) || !unchanged(e, pair[1]) {
					t.Fatal("consistency mutated inputs")
				}
			}
			if !unchanged(before, bad) {
				t.Fatal("shape validation mutated input")
			}
		})
	}
	if (Metadata{}).ValidateShape() != ErrShape {
		t.Fatal("accepted zero value")
	}
}

func TestExactConsistency(t *testing.T) {
	good := validMetadata()
	before := good
	if good.ValidateShape() != nil || ValidateConsistency(good, good) != nil {
		t.Fatal("rejected exact valid match")
	}
	if good != before {
		t.Fatal("mutated valid metadata")
	}
	cases := map[string]func(*Metadata){
		"capture":                func(m *Metadata) { m.CaptureID += "x" },
		"capture not normalized": func(m *Metadata) { m.CaptureID = strings.TrimSpace(m.CaptureID) },
		"process":                func(m *Metadata) { m.ProcessID++ },
		"window":                 func(m *Metadata) { m.WindowID++ },
		"width":                  func(m *Metadata) { m.Width++ },
		"height":                 func(m *Metadata) { m.Height++ },
		"scale":                  func(m *Metadata) { m.Scale = math.Nextafter(m.Scale, 2) },
		"frame":                  func(m *Metadata) { m.FrameID += "x" },
		"frame not normalized":   func(m *Metadata) { m.FrameID = strings.TrimSpace(m.FrameID) },
	}
	for name, change := range cases {
		t.Run(name, func(t *testing.T) {
			other := good
			change(&other)
			before := other
			if other.ValidateShape() != nil {
				t.Fatal("invalid mismatch fixture")
			}
			if ValidateConsistency(good, other) != ErrMismatch || ValidateConsistency(other, good) != ErrMismatch {
				t.Fatal("accepted mismatch")
			}
			if other != before {
				t.Fatal("mutated mismatched metadata")
			}
		})
	}
	for _, scale := range []float64{math.SmallestNonzeroFloat64, math.MaxFloat64} {
		m := good
		m.Scale = scale
		if ValidateConsistency(m, m) != nil {
			t.Fatal("imposed extra scale bounds")
		}
	}
}

func TestRedactedDiagnostics(t *testing.T) {
	m := validMetadata()
	for _, format := range []string{"%v", "%+v", "%#v", "%s", "%q", "%x"} {
		for _, value := range []any{m, &m} {
			if got := fmt.Sprintf(format, value); got != "capture.Metadata{redacted}" {
				t.Fatalf("format %s was not redacted", format)
			}
		}
	}
	bad := m
	bad.Width = 0
	other := m
	other.FrameID += "other"
	for _, err := range []error{bad.ValidateShape(), ValidateConsistency(m, bad), ValidateConsistency(bad, m), ValidateConsistency(m, other)} {
		for _, format := range []string{"%v", "%+v", "%#v", "%s", "%q"} {
			text := fmt.Sprintf(format, err)
			for _, secret := range []string{"private-capture", "private-frame"} {
				if strings.Contains(text, secret) {
					t.Fatal("identifier disclosed")
				}
			}
		}
	}
}
