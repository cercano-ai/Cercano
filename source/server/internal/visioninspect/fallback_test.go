package visioninspect

import (
	"context"
	"errors"
	"testing"

	"cercano/source/server/internal/capabilities"
)

// visionFrom builds a countingVision that answers with a source label so tests
// can tell which side (local/cloud) served.
func visionFrom(source string, available bool) *countingVision {
	return &countingVision{
		available: available,
		present:   map[string]bool{"c1|img_1": true},
		answer:    capabilities.VisionAnswer{Answer: "ans", Source: source},
	}
}

func TestFallback_CloudFirst(t *testing.T) {
	local := visionFrom("open:gemma", true)
	cloud := visionFrom("cloud:gpt", true)
	l := NewFallback(local, cloud)

	ans, err := l.Inspect(context.Background(), "c1", "img_1", "q?")
	if err != nil {
		t.Fatal(err)
	}
	if ans.Source != "cloud:gpt" {
		t.Fatalf("expected cloud to answer first, got source %q", ans.Source)
	}
	if local.calls != 0 {
		t.Fatalf("local must not be called when cloud succeeds, got %d", local.calls)
	}
}

func TestFallback_LookupCloudFirst(t *testing.T) {
	local := visionFrom("open:gemma", true)
	cloud := visionFrom("cloud:gpt", true)
	l := NewFallback(local, cloud)

	if !l.Lookup("c1", "img_1") {
		t.Fatal("lookup should find the image")
	}
	if cloud.lookups != 1 {
		t.Fatalf("cloud lookup should run first, got %d", cloud.lookups)
	}
	if local.lookups != 0 {
		t.Fatalf("local lookup should not run when cloud finds the image, got %d", local.lookups)
	}
}

func TestFallback_LocalUnavailable_CloudCalled(t *testing.T) {
	local := visionFrom("open:gemma", false) // no local vision
	cloud := visionFrom("cloud:gpt", true)
	l := NewFallback(local, cloud)

	ans, err := l.Inspect(context.Background(), "c1", "img_1", "q?")
	if err != nil {
		t.Fatal(err)
	}
	if ans.Source != "cloud:gpt" {
		t.Fatalf("expected cloud fallback, got source %q", ans.Source)
	}
	if local.calls != 0 {
		t.Fatalf("unavailable local must not be called, got %d", local.calls)
	}
	if cloud.calls != 1 {
		t.Fatalf("cloud should be called once, got %d", cloud.calls)
	}
}

func TestFallback_CloudUnavailable_LocalServes(t *testing.T) {
	// No cloud vision wired: the local lane serves on its own.
	local := visionFrom("open:gemma", true)
	l := NewFallback(local, nil)

	ans, err := l.Inspect(context.Background(), "c1", "img_1", "q?")
	if err != nil {
		t.Fatal(err)
	}
	if ans.Source != "open:gemma" {
		t.Fatalf("expected local vision, got source %q", ans.Source)
	}
}

func TestFallback_CloudFailure_FallsBackToLocal(t *testing.T) {
	local := visionFrom("open:gemma", true)
	cloud := visionFrom("cloud:gpt", true)
	cloud.err = errors.New("cloud backend down")
	l := NewFallback(local, cloud)

	ans, err := l.Inspect(context.Background(), "c1", "img_1", "q?")
	if err != nil {
		t.Fatalf("expected local to answer after cloud failure, got %v", err)
	}
	if ans.Source != "open:gemma" {
		t.Fatalf("expected local fallback, got source %q", ans.Source)
	}
	if local.calls != 1 || cloud.calls != 1 {
		t.Fatalf("expected cloud tried then local, got local=%d cloud=%d", local.calls, cloud.calls)
	}
}

func TestFallback_LocalOnly_NoCloud_FailureStands(t *testing.T) {
	local := visionFrom("open:gemma", true)
	local.err = errors.New("local backend down")
	l := NewFallback(local, nil)

	_, err := l.Inspect(context.Background(), "c1", "img_1", "q?")
	if err == nil || err.Error() != "local backend down" {
		t.Fatalf("local failure with no cloud lane must surface the local error, got %v", err)
	}
}

func TestFallback_CloudFallbackLabel(t *testing.T) {
	// A cloud fallback result must honestly carry the cloud source label so the
	// envelope reflects who answered.
	local := visionFrom("open:gemma", false)
	cloud := visionFrom("cloud:gpt-5", true)
	l := NewFallback(local, cloud)

	ans, _ := l.Inspect(context.Background(), "c1", "img_1", "q?")
	if ans.Source != "cloud:gpt-5" {
		t.Fatalf("cloud fallback envelope must name the cloud source, got %q", ans.Source)
	}
}

func TestFallback_Available(t *testing.T) {
	cases := []struct {
		name      string
		local     bool
		cloud     bool
		wantAvail bool
	}{
		{"local only", true, false, true},
		{"cloud only", false, true, true},
		{"neither", false, false, false},
		{"both", true, true, true},
	}
	for _, c := range cases {
		t.Run(c.name, func(t *testing.T) {
			l := NewFallback(visionFrom("l", c.local), visionFrom("c", c.cloud))
			if got := l.Available(); got != c.wantAvail {
				t.Fatalf("Available() = %v, want %v", got, c.wantAvail)
			}
		})
	}
}

func TestFallback_NilSides(t *testing.T) {
	// No local, cloud configured.
	l := NewFallback(nil, visionFrom("cloud", true))
	if !l.Available() {
		t.Fatal("cloud-only wiring should be available")
	}
	if _, err := l.Inspect(context.Background(), "c1", "img_1", "q?"); err != nil {
		t.Fatalf("cloud-only should answer, got %v", err)
	}

	// Both nil → unavailable, error.
	empty := NewFallback(nil, nil)
	if empty.Available() {
		t.Fatal("no sides wired should be unavailable")
	}
	if _, err := empty.Inspect(context.Background(), "c1", "img_1", "q?"); err == nil {
		t.Fatal("no sides wired Inspect must error")
	}
}

func TestFallbackPreservesBothInspectionFailures(t *testing.T) {
	local := visionFrom("open:gemma", true)
	cloud := visionFrom("cloud:astra", true)
	cloud.err = errors.New("cloud request failed")
	local.err = errors.New("local memory limit")
	l := NewFallback(local, cloud)
	_, err := l.Inspect(context.Background(), "c1", "img_1", "q?")
	if !errors.Is(err, cloud.err) || !errors.Is(err, local.err) {
		t.Fatalf("must preserve both failures, got %v", err)
	}
}
