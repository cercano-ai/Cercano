package visioninspect

import (
	"context"
	"errors"
	"fmt"

	"cercano/source/server/internal/capabilities"
)

// FallbackInspector implements the vision-as-tool fallback policy over the
// configured provider set. Cloud vision is preferred because the local vision
// model lane is optional and may be unavailable or unvalidated; the local lane
// is the fallback. Both sides are always candidates — placement follows the
// configured provider set, with no mode knob involved.
//
// Fallback fires both when the preferred side is unavailable and when its call
// fails at request time, as long as the fallback side is configured.
type FallbackInspector struct {
	local capabilities.VisionService // open/local vision (may be nil)
	cloud capabilities.VisionService // cloud vision (may be nil)
}

var _ capabilities.VisionService = (*FallbackInspector)(nil)

// NewFallback builds the vision service. local and cloud may each be nil
// (e.g. no cloud provider configured). The sides are resolved live by their
// own resolvers, so a runtime provider swap is honored without rebuilding.
func NewFallback(local, cloud capabilities.VisionService) *FallbackInspector {
	return &FallbackInspector{local: local, cloud: cloud}
}

// Available reports whether ANY vision path is available: local, or cloud.
func (l *FallbackInspector) Available() bool {
	if l == nil {
		return false
	}
	if l.cloud != nil && l.cloud.Available() {
		return true
	}
	if l.local != nil && l.local.Available() {
		return true
	}
	return false
}

// Lookup reports presence via whichever service backs the current path. The
// attachment store is shared per-conversation, so local and cloud Lookup agree;
// checking local first (then cloud) covers deployments where only one side is
// wired.
func (l *FallbackInspector) Lookup(convID, imageID string) bool {
	if l == nil {
		return false
	}
	if l.cloud != nil && l.cloud.Lookup(convID, imageID) {
		return true
	}
	if l.local != nil && l.local.Lookup(convID, imageID) {
		return true
	}
	return false
}

// Inspect tries cloud vision first, then falls back to local/open vision when
// cloud is unavailable or fails. When cloud is not configured, the local
// outcome stands.
func (l *FallbackInspector) Inspect(ctx context.Context, convID, imageID, question string) (capabilities.VisionAnswer, error) {
	if l == nil {
		return capabilities.VisionAnswer{}, errNoInner
	}

	localUsable := l.local != nil && l.local.Available()
	cloudUsable := l.cloud != nil && l.cloud.Available()

	if cloudUsable {
		ans, err := l.cloud.Inspect(ctx, convID, imageID, question)
		if err == nil {
			return ans, nil
		}
		if !localUsable {
			return capabilities.VisionAnswer{}, err
		}
		localAnswer, localErr := l.local.Inspect(ctx, convID, imageID, question)
		if localErr != nil {
			return capabilities.VisionAnswer{}, errors.Join(
				fmt.Errorf("cloud image inspection failed: %w", err),
				fmt.Errorf("local image inspection fallback failed: %w", localErr),
			)
		}
		return localAnswer, nil
	}

	if localUsable {
		return l.local.Inspect(ctx, convID, imageID, question)
	}

	return capabilities.VisionAnswer{}, errors.New("no confirmed image-capable model is available; choose an image model under /config → Cloud → Model tiers, or configure local vision for local-only use")
}
