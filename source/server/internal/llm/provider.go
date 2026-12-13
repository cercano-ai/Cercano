package llm

type Capabilities struct {
	SupportsTools         bool
	SupportsParallelTools bool
	SupportsCaching       bool
	SupportsVision        bool
	MaxToolsPerCall       int
}

type ChatRequest struct {
	Model      string
	System     string
	Messages   []Message
	Tools      []Tool
	ToolChoice ToolChoice
	MaxTokens  int
	// DisableThinking opts a short task out of local model reasoning. Only
	// supporting adapters honor it; false preserves the model default.
	DisableThinking bool
	// ConversationID and RequestID are diagnostic-only correlation fields. They
	// are never sent to providers; adapters use them to connect model-loop logs
	// with provider-bound HTTP request/error logs.
	ConversationID string
	RequestID      string
	// Temperature is a pointer so 0 ("greedy decoding") is distinguishable
	// from unset (nil = the provider's default). Greedy matters: the
	// compaction summarizer requires it for reproducible, format-conforming
	// output (see compaction-bakeoff-findings.md).
	Temperature *float64
	// Tier is the capability-tier name (a config.Tier value, e.g.
	// "fast_light_text") the pinned Model was resolved FROM — routing
	// metadata, never sent on the wire. It exists so the failover composite
	// can re-resolve the same tier in the backup vendor's namespace instead
	// of degrading to the backup's default model (experience-preserving
	// failover; see docs/agent/cloud-failover-audit.md). Empty means "the
	// provider's default model" and needs no translation.
	Tier string
	// FallbackTier retains quality when an invocation override deliberately clears Tier.
	FallbackTier string
}

// ServingRoute is per-request attribution, never shared mutable provider state.
type ServingRoute struct {
	VisionKnown, SupportsVision           bool
	Provider, Profile, Destination, Model string
	ContextWindow                         int
	ContextWindowKnown                    bool
	// MaxOutputTokens is the served model's maximum supported OUTPUT tokens —
	// a provider-enforced output cap, distinct from ContextWindow (the total
	// input+output window) and never a substitute for it. It is set only by a
	// provider that positively knows the served model's output limit (e.g.
	// from the provider's model metadata exposing max_output_tokens); it must
	// NEVER be derived from the context window. Zero means unknown.
	MaxOutputTokens int
	// MaxOutputTokensKnown reports whether MaxOutputTokens was set from a
	// positive, output-specific source. MaxOutputTokens <= 0 with
	// MaxOutputTokensKnown true (or vice versa) is treated as unknown.
	MaxOutputTokensKnown bool
}

// SupportedOutputCap reports the served model's positively known maximum
// supported output tokens, from an output-specific source only. It fails
// closed: a nil route, a non-positive cap, or a cap that was not flagged
// MaxOutputTokensKnown is unknown. The context window is never an output
// cap, and no default per-turn budget is ever reported here — a route that
// cannot positively name the served model's output limit reports unknown.
func (r *ServingRoute) SupportedOutputCap() (cap int, known bool) {
	if r == nil || r.MaxOutputTokens <= 0 || !r.MaxOutputTokensKnown {
		return 0, false
	}
	return r.MaxOutputTokens, true
}

type ChatResponse struct {
	// Usage is normalized consumed-token accounting with explicit presence.
	// Legacy integer counters remain for existing context-meter consumers.
	Usage TokenUsage

	Route        *ServingRoute
	Blocks       []Block
	StopReason   string
	InputTokens  int
	OutputTokens int
	// Model is the model that actually served the call, from the provider's
	// response envelope (empty when the envelope doesn't carry one). On a
	// failed-over call this names the BACKUP's model — per-request records
	// must not claim the requested model served it.
	Model string
}

// The provider seam moved to internal/inference (inference.Provider) with
// methods Infer / Stream. Capabilities, ChatRequest, and ChatResponse remain
// here as the chat envelope/vocabulary the seam speaks (inference aliases them
// as Call / Result). context is still imported by nothing here now — see below.
