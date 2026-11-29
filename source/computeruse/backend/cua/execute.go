package cua

import (
	"context"
	"errors"
)

// Exchange is trusted injected transport. CallTool MUST enforce maxResponseBytes
// WHILE reading, not after an unbounded read, honor cancellation, and transfer
// exclusive ownership of returned bytes (even on error) to the caller. It must
// not log arguments/results/errors or retain buffers. No transport is supplied.
type Exchange interface {
	CallTool(ctx context.Context, name string, argsJSON []byte, maxResponseBytes int) ([]byte, error)
}

var ErrExchange = errors.New("cua: observation exchange failed")

// Validate checks explicit local bounds without performing an exchange.
func (l ResultLimits) Validate() error {
	if l.JSONBytes <= 0 || l.ContentBlocks <= 0 || l.ImageBytes <= 0 || l.PixelWidth <= 0 || l.PixelHeight <= 0 || l.PixelArea <= 0 {
		return ErrResultLimits
	}
	return nil
}

// ExecuteWindowObservation performs exactly one fixed allowlisted call. Raw
// response buffers are cleared best-effort; Go strings/copies are not erased.
// The caller owns any returned Observation.PNG and must dispose of it.
func ExecuteWindowObservation(ctx context.Context, exchange Exchange, request WindowObservationRequest, limits ResultLimits) (WindowResult, error) {
	if err := limits.Validate(); err != nil {
		return WindowResult{}, err
	}
	call, err := buildWindowStateRequest(request)
	if err != nil {
		return WindowResult{}, err
	}
	defer clear(call.arguments)
	if exchange == nil || ctx == nil {
		return WindowResult{}, ErrExchange
	}
	if ctx.Err() != nil {
		return WindowResult{}, ErrExchange
	}
	raw, err := exchange.CallTool(ctx, call.name, call.arguments, limits.JSONBytes)
	defer clear(raw)
	if err != nil || ctx.Err() != nil {
		return WindowResult{}, ErrExchange
	}
	if len(raw) > limits.JSONBytes {
		return WindowResult{}, ErrResultBound
	}
	return DecodeWindowState(raw, request, limits)
}
