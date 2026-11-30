// Package cuabridge adapts bounded Cua observations to the internal broker.
// It supplies no transport, authentication, or native implementation.
package cuabridge

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"

	"cercano/source/computeruse/backend/cua"
	"cercano/source/computeruse/internal/broker"
)

// TargetResolver is trusted composition: map an opaque token to an explicitly
// bounded request. The token is NOT Cua syntax or authority. This lookup does
// not authenticate anything; broker authority and service identity are separate.
// Implementations must honor context, avoid logging sensitive data, and provide
// every request parameter without inferred driver defaults.
type TargetResolver func(context.Context, string) (cua.WindowObservationRequest, error)

type Config struct {
	ResultLimits     cua.ResultLimits
	MaxEnvelopeBytes int
}

var (
	ErrConfig      = errors.New("cuabridge: invalid configuration")
	ErrObservation = errors.New("cuabridge: observation unavailable")
)

type Bridge struct {
	exchange cua.Exchange
	resolve  TargetResolver
	config   Config
}

var _ broker.ObservationBackend = (*Bridge)(nil)

func (*Bridge) Format(s fmt.State, _ rune) { _, _ = io.WriteString(s, "cuabridge.Bridge[REDACTED]") }

func New(exchange cua.Exchange, resolve TargetResolver, config Config) (*Bridge, error) {
	if exchange == nil || resolve == nil || config.ResultLimits.Validate() != nil || config.MaxEnvelopeBytes <= 0 {
		return nil, ErrConfig
	}
	return &Bridge{exchange: exchange, resolve: resolve, config: config}, nil
}

// envelope is a Cercano-owned INTERNAL versioned sensitive JSON representation,
// not a shared wire contract. It intentionally excludes upstream text/root and
// target selectors. Even available data proves neither freshness nor authority.
type envelope struct {
	Version             string       `json:"version"`
	Availability        string       `json:"availability"`
	CoordinateSemantics string       `json:"coordinate_semantics"`
	Actionability       string       `json:"actionability"`
	Freshness           string       `json:"freshness"`
	Authorization       string       `json:"authorization"`
	Observation         *observation `json:"observation,omitempty"`
}
type observation struct {
	PNG                 []byte   `json:"png,omitempty"`
	Width               int64    `json:"width"`
	Height              int64    `json:"height"`
	ProducerScale       *float64 `json:"producer_scale,omitempty"`
	ProducerFrameValid  *bool    `json:"producer_frame_valid,omitempty"`
	CaptureID           string   `json:"capture_id,omitempty"`
	SnapshotID          string   `json:"snapshot_id,omitempty"`
	TreeMarkdown        string   `json:"tree_markdown,omitempty"`
	Degraded            *bool    `json:"degraded,omitempty"`
	Truncated           *bool    `json:"truncated,omitempty"`
	ElementsComplete    *bool    `json:"elements_complete,omitempty"`
	ScreenshotAvailable bool     `json:"screenshot_available"`
	TreeAvailable       bool     `json:"tree_available"`
}

func (envelope) Format(s fmt.State, _ rune) { _, _ = io.WriteString(s, "cuabridge.envelope[REDACTED]") }
func (observation) Format(s fmt.State, _ rune) {
	_, _ = io.WriteString(s, "cuabridge.observation[REDACTED]")
}

func (b *Bridge) Observe(ctx context.Context, request broker.Request) ([]byte, error) {
	result, err := b.ObserveResult(ctx, request)
	return result.Envelope, err
}

func (b *Bridge) ObserveResult(ctx context.Context, request broker.Request) (broker.ObservationResult, error) {
	if b == nil || ctx == nil || ctx.Err() != nil {
		return broker.ObservationResult{}, ErrObservation
	}
	r, err := b.resolve(ctx, request.Target)
	if err != nil || ctx.Err() != nil {
		return broker.ObservationResult{}, ErrObservation
	}
	result, err := cua.ExecuteWindowObservation(ctx, b.exchange, r, b.config.ResultLimits)
	if result.Observation != nil {
		defer clear(result.Observation.PNG)
	}
	if err != nil || result.Kind == cua.ResultRefused || ctx.Err() != nil {
		return broker.ObservationResult{}, ErrObservation
	}
	e := envelope{Version: "cercano.internal.window-observation.v1", Availability: "partial", CoordinateSemantics: "unknown", Actionability: "not_established", Freshness: "not_established", Authorization: "not_established"}
	if result.Kind == cua.ResultObservation {
		e.Availability = "available"
	}
	if o := result.Observation; o != nil {
		e.Observation = &observation{PNG: o.PNG, Width: o.Width, Height: o.Height, ProducerScale: o.ScreenshotScale, ProducerFrameValid: o.ScreenshotFrameValid, CaptureID: o.CaptureID, SnapshotID: o.SnapshotID, Degraded: o.Degraded, Truncated: o.Truncated, ElementsComplete: o.ElementsComplete, ScreenshotAvailable: o.ScreenshotAvailable, TreeAvailable: o.TreeAvailable}
		if r.IncludeAccessibilityTree {
			e.Observation.TreeMarkdown = o.TreeMarkdown
		}
	}
	// Input limits bound allocation (including JSON escaping/base64 expansion).
	// The independent envelope cap is checked before transferring ownership.
	data, err := json.Marshal(e)
	if err != nil || len(data) > b.config.MaxEnvelopeBytes {
		clear(data)
		return broker.ObservationResult{}, ErrObservation
	}
	var candidate *broker.ScreenshotCandidate
	// The decoder checks response target equality and screenshot structure. An
	// incomplete AX tree does not negate that screenshot evidence. Use the
	// resolved request's selectors/session, not the opaque token or envelope.
	if o := result.Observation; r.IncludeScreenshot && o != nil && o.ScreenshotAvailable {
		candidate = broker.NewScreenshotCandidate(o.CaptureID, r.SessionLabel, r.Target.ProcessID, r.Target.WindowID, o.Width, o.Height)
	}
	if ctx.Err() != nil {
		clear(data)
		return broker.ObservationResult{}, ErrObservation
	}
	return broker.ObservationResult{Envelope: data, Screenshot: candidate}, nil
}
