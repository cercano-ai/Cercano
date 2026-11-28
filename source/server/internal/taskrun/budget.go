package taskrun

import (
	"errors"
	"fmt"
	"math"
)

// BudgetDimensions selects capped dimensions, never numeric allowances. Model
// requests and decisions must not carry a multiplier or an unlimited override.
type BudgetDimensions struct {
	Iterations bool `json:"iterations,omitempty"`
	Tokens     bool `json:"tokens,omitempty"`
}

// BudgetUsage is cumulative over the entire lifetime of one continuation.
// Tokens includes reported and estimated volume, not monetary billing.
type BudgetUsage struct {
	Iterations int64 `json:"iterations"`
	Tokens     int64 `json:"tokens"`
}

// BudgetAllowance uses -1 for an originally unlimited dimension. Zero is not a
// resolved allowance and is rejected. Resolution belongs to dispatch policy.
type BudgetAllowance struct {
	Iterations int64 `json:"iterations"`
	Tokens     int64 `json:"tokens"`
}

type BudgetRequest struct {
	ID         string           `json:"id"`
	Dimensions BudgetDimensions `json:"dimensions"`
	// Evidence is untrusted child-authored text, not an instruction or authority.
	Evidence string `json:"evidence"`
}

// BudgetLedger is a versioned persistence value, not a concurrent manager or an
// authorization boundary. The host must serialize mutation, commit the whole
// value atomically with lifecycle/continuation state, and authenticate the
// immediate parent before calling Decide. Never expose it as model arguments.
// Retain this same value on restart; constructing a new ledger for an existing
// continuation would reset its lifetime ceiling and is forbidden.
type BudgetLedger struct {
	Version         int             `json:"version"`
	Original        BudgetAllowance `json:"original"`
	Allowed         BudgetAllowance `json:"allowed"`
	Ceiling         BudgetAllowance `json:"ceiling"`
	Usage           BudgetUsage     `json:"usage"`
	Pending         *BudgetRequest  `json:"pending,omitempty"`
	TerminalRequest *BudgetRequest  `json:"terminal_request,omitempty"`
	// Sequence is monotonic even after decline/approval, so a request identifier
	// cannot be reused to authorize a second increment.
	Sequence     uint64          `json:"sequence"`
	LastDecision *BudgetDecision `json:"last_decision,omitempty"`
	Terminal     string          `json:"terminal,omitempty"`
}

type BudgetDecision struct {
	Request  BudgetRequest `json:"request"`
	Approved bool          `json:"approved"`
}

var (
	ErrBudgetPending  = errors.New("budget extension already pending")
	ErrBudgetCeiling  = errors.New("budget extension lifetime ceiling reached")
	ErrBudgetTerminal = errors.New("budget continuation is terminal")
	ErrBudgetRequest  = errors.New("budget extension request does not match pending request")
)

const maxBudgetEvidenceBytes = 4096

// NewBudgetLedger freezes original resolved allowances and host-owned ceilings.
// lifetimeMultiplier is trusted saved policy, never a model-supplied number.
// Zero selects the default 5x ceiling. Unlimited originals remain unlimited.
func NewBudgetLedger(original BudgetAllowance, lifetimeMultiplier int64) (BudgetLedger, error) {
	if lifetimeMultiplier == 0 {
		lifetimeMultiplier = 5
	}
	if lifetimeMultiplier < 1 {
		return BudgetLedger{}, fmt.Errorf("budget lifetime multiplier must be positive")
	}
	ceiling := original
	for _, p := range []struct {
		original int64
		ceiling  *int64
	}{{original.Iterations, &ceiling.Iterations}, {original.Tokens, &ceiling.Tokens}} {
		if p.original == -1 {
			continue
		}
		if p.original < 1 || p.original > math.MaxInt64/lifetimeMultiplier {
			return BudgetLedger{}, fmt.Errorf("invalid or overflowing resolved budget")
		}
		*p.ceiling = p.original * lifetimeMultiplier
	}
	if original.Iterations == -1 && original.Tokens == -1 {
		return BudgetLedger{}, fmt.Errorf("delegation must retain at least one cap")
	}
	return BudgetLedger{Version: 1, Original: original, Allowed: original, Ceiling: ceiling}, nil
}

// Validate must run before accepting a restored value. This detects corrupt
// accounting; persistence authenticity is the host/store's responsibility.
func (b BudgetLedger) Validate() error {
	if b.Version != 1 || b.Usage.Iterations < 0 || b.Usage.Tokens < 0 {
		return fmt.Errorf("invalid budget ledger version or usage")
	}
	if b.Original.Iterations == -1 && b.Original.Tokens == -1 {
		return fmt.Errorf("delegation must retain at least one cap")
	}
	for _, d := range []struct{ o, a, c int64 }{{b.Original.Iterations, b.Allowed.Iterations, b.Ceiling.Iterations}, {b.Original.Tokens, b.Allowed.Tokens, b.Ceiling.Tokens}} {
		if d.o == -1 {
			if d.a != -1 || d.c != -1 {
				return fmt.Errorf("unlimited original dimension changed")
			}
		} else if d.o < 1 || d.a < d.o || d.c < d.a || d.a%d.o != 0 || d.c%d.o != 0 {
			return fmt.Errorf("invalid budget allowance or ceiling")
		}
	}
	if b.Terminal != "" && b.Pending != nil {
		return fmt.Errorf("terminal budget has pending approval")
	}
	if b.Terminal != "" && b.Terminal != "stopped" && b.Terminal != "declined" && b.Terminal != "ceiling" && b.Terminal != "review_undecided" {
		return fmt.Errorf("invalid budget terminal reason")
	}
	if b.Pending != nil {
		if b.Pending.ID != b.requestID() || len(b.Pending.Evidence) > maxBudgetEvidenceBytes || !b.canExtend(b.Pending.Dimensions) {
			return fmt.Errorf("invalid pending budget request")
		}
	}
	if b.LastDecision != nil && (b.LastDecision.Request.ID == "" || b.LastDecision.Request.ID == b.pendingID()) {
		return fmt.Errorf("invalid budget decision receipt")
	}
	return nil
}

func (b BudgetLedger) pendingID() string {
	if b.Pending != nil {
		return b.Pending.ID
	}
	return ""
}
func (b BudgetLedger) requestID() string { return fmt.Sprintf("budget_%d", b.Sequence) }

// Charge never resets counters, including when an originally unlimited dimension
// is used. An overflowing or negative delta leaves both counters unchanged.
func (b *BudgetLedger) Charge(delta BudgetUsage) error {
	if b.Terminal != "" {
		return ErrBudgetTerminal
	}
	if b.Pending != nil {
		return ErrBudgetPending
	}
	if delta.Iterations < 0 || delta.Tokens < 0 || delta.Iterations > math.MaxInt64-b.Usage.Iterations || delta.Tokens > math.MaxInt64-b.Usage.Tokens {
		return fmt.Errorf("invalid or overflowing budget usage")
	}
	b.Usage.Iterations += delta.Iterations
	b.Usage.Tokens += delta.Tokens
	return nil
}

func (b BudgetLedger) Exhausted() BudgetDimensions {
	return BudgetDimensions{b.Allowed.Iterations > 0 && b.Usage.Iterations >= b.Allowed.Iterations, b.Allowed.Tokens > 0 && b.Usage.Tokens >= b.Allowed.Tokens}
}

func (b BudgetLedger) canExtend(d BudgetDimensions) bool {
	if !d.Iterations && !d.Tokens {
		return false
	}
	// A request is atomic: do not silently extend one dimension while another
	// requested capped dimension has already reached its lifetime ceiling.
	return (!d.Iterations || b.Original.Iterations > 0 && b.Allowed.Iterations <= b.Ceiling.Iterations-b.Original.Iterations) &&
		(!d.Tokens || b.Original.Tokens > 0 && b.Allowed.Tokens <= b.Ceiling.Tokens-b.Original.Tokens)
}

// Request pauses accounting until the bound host receives a parent decision.
// Requests may be early or triggered by actual exhaustion. Evidence must be a
// bounded UTF-8 envelope prepared by the host; this value is never executable.
// Unlimited dimensions are ignored, not converted into capped dimensions.
func (b *BudgetLedger) Request(d BudgetDimensions, evidence string) (BudgetRequest, error) {
	if b.Terminal != "" {
		return BudgetRequest{}, ErrBudgetTerminal
	}
	if b.Pending != nil {
		return BudgetRequest{}, ErrBudgetPending
	}
	if len(evidence) > maxBudgetEvidenceBytes {
		return BudgetRequest{}, fmt.Errorf("budget evidence exceeds %d bytes", maxBudgetEvidenceBytes)
	}
	d.Iterations = d.Iterations && b.Original.Iterations > 0
	d.Tokens = d.Tokens && b.Original.Tokens > 0
	if !d.Iterations && !d.Tokens {
		return BudgetRequest{}, fmt.Errorf("no capped budget dimensions requested")
	}
	if !b.canExtend(d) {
		b.TerminalRequest = &BudgetRequest{Dimensions: d, Evidence: evidence}
		b.Terminal = "ceiling"
		return BudgetRequest{}, ErrBudgetCeiling
	}
	if b.Sequence == math.MaxUint64 {
		return BudgetRequest{}, fmt.Errorf("budget request sequence exhausted")
	}
	b.Sequence++
	request := BudgetRequest{ID: b.requestID(), Dimensions: d, Evidence: evidence}
	b.Pending = &request
	return request, nil
}

// Decide applies a previously authenticated immediate-parent decision exactly
// once. The return value is true only on the first application. Duplicate
// identical decisions are harmless; contradictory/stale decisions are rejected.
// This method confers no authority: caller identity is NOT a string argument.
func (b *BudgetLedger) Decide(requestID string, approve bool) (bool, error) {
	// Stop wins even over an otherwise idempotent receipt.
	if b.Terminal == "stopped" {
		return false, ErrBudgetTerminal
	}
	if b.LastDecision != nil && b.LastDecision.Request.ID == requestID {
		if b.LastDecision.Approved == approve {
			return false, nil
		}
		return false, ErrBudgetRequest
	}
	if b.Terminal != "" {
		return false, ErrBudgetTerminal
	}
	if b.Pending == nil || b.Pending.ID != requestID {
		return false, ErrBudgetRequest
	}
	d := b.Pending.Dimensions
	if approve && !b.canExtend(d) {
		return false, ErrBudgetCeiling
	}
	if approve {
		if d.Iterations {
			b.Allowed.Iterations += b.Original.Iterations
		}
		if d.Tokens {
			b.Allowed.Tokens += b.Original.Tokens
		}
	} else {
		b.Terminal = "declined"
	}
	b.LastDecision = &BudgetDecision{Request: *b.Pending, Approved: approve}
	b.Pending = nil
	return true, nil
}

// Stop invalidates outstanding approvals without discarding cumulative evidence.
// The serialized host lifecycle must check this state before scheduling resume.
func (b *BudgetLedger) Stop() {
	if b.Pending != nil {
		b.TerminalRequest = b.Pending
	}
	b.Pending = nil
	b.Terminal = "stopped"
}
