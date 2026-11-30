package broker

import (
	"context"
	"fmt"
	"io"
	"strings"
	"unicode/utf8"
)

// ObservationBackend optionally supplies typed evidence alongside the unchanged
// Backend envelope. The broker calls one method, not both. Envelope ownership
// and error handling are the same as for Backend.Observe.
type ObservationBackend interface {
	Backend
	ObserveResult(context.Context, Request) (ObservationResult, error)
}

// ObservationResult is sensitive, transient in-process data, not a wire or
// retention format. A nil Screenshot means no candidate was projected. Neither
// the envelope nor a candidate is authority to publish a click capture.
type ObservationResult struct {
	Envelope   []byte
	Screenshot *ScreenshotCandidate
}

func (ObservationResult) Format(s fmt.State, _ rune) {
	_, _ = io.WriteString(s, "broker.ObservationResult{redacted}")
}

// ScreenshotCandidate contains only structural screenshot evidence, not pixels,
// a frame, freshness, permission, or proof of native identity. Its selectors
// refer to the exact resolved backend request, not the caller's target token.
type ScreenshotCandidate struct {
	captureID, sessionLabel string
	processID, windowID     int64
	width, height           int64
}

func (ScreenshotCandidate) Format(s fmt.State, _ rune) {
	_, _ = io.WriteString(s, "broker.ScreenshotCandidate{redacted}")
}

// This projection-only bound is independent of envelope and click registry
// limits. It does not reject the observation or alter the original labels.
const maxScreenshotCandidateLabelBytes = 1024

// NewScreenshotCandidate copies exact, bounded labels without retaining their
// backing allocations. The backend must first validate its screenshot and
// target correlation; this constructor checks shape only. Nil means the
// evidence cannot be projected, not that the envelope should be rejected.
func NewScreenshotCandidate(captureID, sessionLabel string, processID, windowID, width, height int64) *ScreenshotCandidate {
	validLabel := func(s string) bool {
		return len(s) <= maxScreenshotCandidateLabelBytes && utf8.ValidString(s) && strings.TrimSpace(s) != ""
	}
	if !validLabel(captureID) || !validLabel(sessionLabel) || processID <= 0 || windowID <= 0 || width <= 0 || height <= 0 {
		return nil
	}
	return &ScreenshotCandidate{
		captureID: strings.Clone(captureID), sessionLabel: strings.Clone(sessionLabel),
		processID: processID, windowID: windowID, width: width, height: height,
	}
}

func observeEnvelope(ctx context.Context, backend Backend, req Request) ([]byte, error) {
	if typed, ok := backend.(ObservationBackend); ok {
		result, err := typed.ObserveResult(ctx, req)
		// There is no trusted consumer yet. Do not retain or publish the
		// candidate, including on successful observation completion.
		return result.Envelope, err
	}
	return backend.Observe(ctx, req)
}
