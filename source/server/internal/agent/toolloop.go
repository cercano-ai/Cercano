package agent

import (
	"cercano/source/server/internal/invocationapproval"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"log"
	"strings"

	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/compaction"
	"cercano/source/server/internal/dispatchhistory"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
	"cercano/source/server/pkg/config"
)

type LoopEventKind string

const (
	LoopToolUseStart     LoopEventKind = "tool_use_start"
	LoopToolUseStop      LoopEventKind = "tool_use_stop"
	LoopToolExecStart    LoopEventKind = "tool_exec_start"
	LoopToolExecComplete LoopEventKind = "tool_exec_complete"
	LoopProgress         LoopEventKind = "progress"
	// LoopNotice carries a resilience-engine narration line ("anthropic quota
	// reached — switching to openai") in Summary. Display-only: it reaches the
	// user via the progress channel and is never part of the transcript.
	LoopNotice LoopEventKind = "notice"
	// LoopRequestAccounting carries safe numeric request-budget estimates for the
	// provider call about to be made. It intentionally excludes prompt text, tool
	// args, API keys, and response bodies.
	LoopRequestAccounting  LoopEventKind = "request_accounting"
	LoopPermissionRequired LoopEventKind = "permission_required"
	LoopWatchdogChallenge  LoopEventKind = "watchdog_challenge"
	LoopWatchdogEscalate   LoopEventKind = "watchdog_escalate"
	LoopWatchdogEcho       LoopEventKind = "watchdog_echo"
	LoopWatchdogBlock      LoopEventKind = "watchdog_block"
)

type LoopEvent struct {
	Model             string
	Provider          string
	RuntimeInstanceID string
	Kind              LoopEventKind
	ToolUseID         string
	ToolName          string
	ArgsJSON          string
	Tier              string
	Destructive       bool // display-only ⚠ hint (MCP destructiveHint); never affects gating
	Summary           string
	Detail            string
	IsError           bool
	// StartLine mirrors Result.StartLine on tool_exec_complete events: the
	// 1-based line where a file edit/write began (0 = not applicable).
	StartLine int

	TaskChangeKind string
	TaskSnapshot   agenttools.TaskProgressSnapshot

	SubAgentID       string
	SubAgentParentID string
	SubAgentTitle    string
	SubAgentKind     string
	GrantedTools     []string
	IgnoredTools     []string

	MessageTokens          int
	SystemTokens           int
	ToolSchemaTokens       int
	OutputReserveTokens    int
	EstimatedRequestTokens int
	ContextWindow          int
	ContextWindowKnown     bool
}

func loopProgressEvent(defaultToolUseID, defaultToolName string, progress agenttools.ProgressEvent) LoopEvent {
	ev := LoopEvent{
		Kind:             LoopProgress,
		ToolUseID:        defaultToolUseID,
		ToolName:         defaultToolName,
		Summary:          progress.Text,
		ArgsJSON:         progress.ArgsJSON,
		Detail:           progress.Detail,
		IsError:          progress.IsError,
		StartLine:        progress.StartLine,
		TaskChangeKind:   progress.TaskChangeKind,
		TaskSnapshot:     progress.TaskSnapshot,
		SubAgentID:       progress.SubAgentID,
		SubAgentParentID: progress.SubAgentParentID,
		SubAgentTitle:    progress.SubAgentTitle,
		SubAgentKind:     progress.Kind,
		GrantedTools:     append([]string(nil), progress.GrantedTools...),
		IgnoredTools:     append([]string(nil), progress.IgnoredTools...),
	}
	if progress.ToolUseID != "" {
		ev.ToolUseID = progress.ToolUseID
	}
	if progress.ToolName != "" {
		ev.ToolName = progress.ToolName
	}
	if progress.Summary != "" {
		ev.Summary = progress.Summary
	}
	if ev.Summary == "" {
		ev.Summary = progress.Text
	}
	return ev
}

type ToolLoopInput struct {
	// Resumable opts into nonterminal safe-boundary pauses. Resume is an opaque
	// checkpoint from a previous pause, never reconstructed from persisted turns.
	// MaxIterations and TokenBudget remain absolute cumulative ceilings on resume;
	// only the trusted caller may grant larger ceilings after approval.
	Resumable bool
	Resume    *LoopCheckpoint
	// PauseRequested is a thread-safe, nonblocking early-request seam. It must
	// remain true until a pause is returned. Only this loop is affected. Already
	// admitted parallel reads drain before the checkpoint is returned.
	PauseRequested func() bool

	DebugMode   bool
	Provider    inference.Provider
	Registry    *agenttools.Registry
	Permissions *PermissionStore

	// Profile is a capability fence layered on top of the permission mode (see
	// profile.go). The zero value restricts nothing. A read-only Profile (e.g.
	// PlanProfile) both hides forbidden tools from the model and denies them at
	// the gate. It is orthogonal to Permissions.Mode(), which planning still
	// honors for the reads it allows.
	Profile Profile

	// CurrentProfile reads authoritative session state before queued execution and after approval.
	// Errors fail closed; nil retains the loop-local profile.
	CurrentProfile func(context.Context) (Profile, error)

	// Autonomy reads durable host context, never continuation or tool authority.
	Autonomy    AutonomyContextReader
	ConvHistory []llm.Message
	UserInput   string

	// PinUserInput retains the original delegated task verbatim as the first
	// user message. Only execution history is compactable or trimmable.
	// Dispatch enables this; ordinary conversation turns keep their existing policy.
	PinUserInput bool
	Images       []InlineImage
	Model        string
	// Tier is the capability-tier name Model was resolved from (empty for the
	// provider's default). Rides every ChatRequest as routing metadata so the
	// cloud failover composite can re-resolve the tier in the backup vendor's
	// namespace (dispatch sub-agents pin tier-resolved models).
	Tier         string
	FallbackTier string
	System       string

	// PermissionRequester is the callback the loop uses to surface a
	// confirm prompt to the active client. Nil means the loop cannot ask; any
	// tool that still gates will be returned to the model as a permission error.
	PermissionRequester func(ctx context.Context, toolUseID, name string, args json.RawMessage, tier llm.Permission, destructive bool) (allow bool, err error)

	// PreauthorizedTools names tools whose normal permission prompt was already
	// approved by an enclosing operation, such as dispatch/workflow. This is an
	// exact-name allowlist; it is narrower than ModeBypass and intentionally can
	// cover X-tier tools without weakening the global rule that X normally gates.
	PreauthorizedTools []string

	// EventSink receives lifecycle events as the loop runs. Nil-safe.
	EventSink func(ev LoopEvent)

	// WatchdogGate, when set, is a protocol-supervision gate consulted before
	// each W/X tool call, independent of permission mode. nil = disabled.
	WatchdogGate WatchdogGate

	// WatchdogTurnEnd supervises the model's final reply text at turn boundaries.
	// nil = disabled.
	WatchdogTurnEnd WatchdogTurnEnd

	// OnTextDelta, when set, receives assistant text deltas as they stream from
	// the provider, so the server can forward them to the client for live
	// token-by-token rendering. Nil-safe.
	OnTextDelta func(string)

	// OnTurnComplete, when set, is called with each assistant / tool-result
	// message as soon as it's appended to the history — so the host can persist
	// turns incrementally (crash resilience) instead of only at end-of-turn. It
	// is NOT called for the leading user message (the host persists that up front
	// before the loop runs). Nil-safe.
	OnTurnComplete func(m llm.Message)

	// ChildResults drains completed immediate children. With join=true it waits
	// for an outcome when children remain. Only delegated loops install it;
	// main-chat independent tasks never delay finalization.
	ChildResults func(ctx context.Context, join bool) (string, error)

	// MaxIterations caps the number of LLM round-trips this call may make.
	// 0 means use config.DefaultToolLoopMaxIterations; -1 means unlimited.
	MaxIterations int

	// LoopCompactor, when set, compacts in-memory history between iterations
	// using the production compaction algorithm. Sub-agent dispatches set this;
	// main turns leave it nil and use the store-backed background generator.
	LoopCompactor LoopCompactor

	// TokenBudget caps cumulative provider-reported input+output tokens for
	// the whole loop. 0 disables (main turns); >0 makes the loop stop with
	// llm.ErrTokenBudgetExhausted after the response that crosses it, without
	// executing that response's tool calls. See agent.TokenBudget.
	TokenBudget int
	// DetectNonProgress enables conservative repeated-evidence notices for dispatches.
	DetectNonProgress bool

	// MaxTokensPerTurn sets the MaxTokens field on each llm.ChatRequest.
	// 0 means use config.DefaultToolLoopMaxTokensPerTurn.
	MaxTokensPerTurn int

	// ContextWindow is the resolved model's input context size in tokens. When
	// >0, RunToolLoop budgets the exact provider request before each model call
	// and fails fast with a classified llm.ErrContextOverflow if even the
	// minimally trimmed request cannot fit. 0 disables the check — the caller
	// could not resolve a window, so the provider's own overflow error stays the
	// only backstop.
	ContextWindow int

	// ContextWindowKnown is true when ContextWindow came from known model metadata
	// or an explicit runtime target rather than a conservative default.
	ContextWindowKnown bool

	// TightContextFallback marks a retry into a smaller context after the primary
	// route overflowed. The loop may use more conservative catalog/history policy
	// in this mode, but it must still intersect with the active permission fence.
	TightContextFallback bool

	// Temperature, when non-nil, is forwarded to the provider for every model
	// turn. A pointer to 0 requests greedy decoding; sub-agent dispatch uses
	// this because local tool-call compliance is extremely temperature-sensitive.
	Temperature *float64

	// FlattenToolResults feeds tool results back as ordinary user text instead of
	// provider-native tool-result messages. Some local OpenAI-compatible runtimes
	// (qwen via mistral.rs) can emit tool calls but derail when consuming
	// role:"tool" result history; this compatibility mode preserves tool use
	// while giving the model plain text evidence for the final answer.
	FlattenToolResults bool
	// FlattenToolResultsFor, when set, overrides FlattenToolResults. It is
	// evaluated after each provider response so a local-to-cloud startup
	// fallback stops flattening newly generated tool history immediately.
	// Previously recorded history remains unchanged; completed tools are not replayed.
	FlattenToolResultsFor func() bool

	// ConversationID names the conversation this loop serves. Threaded onto
	// ctx so tools that spawn linked work (dispatch) can record lineage.
	ConversationID string

	// WorkDir is the turn's working directory. Threaded onto ctx so tools
	// resolve relative paths against it — never via process cwd.
	WorkDir string

	// VisionStore, when non-nil, is the per-conversation image attachment store
	// backing the vision-as-tool path. When set (and ConversationID is
	// non-empty), the leading user turn's image blocks are rewritten to text
	// placeholders and registered in the store under ConversationID, so the
	// reasoning model never receives raw image bytes — it sees a placeholder and
	// can call inspect_image to ask the vision model focused questions. Nil means
	// vision-as-tool is not configured; image blocks pass through untouched and
	// the provider capability gate still strips them for text-only backends.
	VisionStore VisionAttachStore
}

type ToolLoopResult struct {
	// Pause is non-nil only at a drained safe boundary; err is nil and
	// Termination is "budget_pause". It is not a completed task or final answer.
	Pause                                         *LoopCheckpoint
	CumulativeTokens                              TokenBudget
	CumulativeInputTokens, CumulativeOutputTokens int

	// Termination describes why execution ended, independently of usable final text.
	Termination  string
	Route        *llm.ServingRoute
	FinalText    string
	FinalBlocks  []llm.Block
	Iterations   int
	History      []llm.Message
	InputTokens  int // last LLM call's provider-reported input tokens (context occupancy)
	OutputTokens int // last LLM call's provider-reported output tokens
	// LastRequestBudget is the privacy-safe token budget estimate for the
	// provider-facing request that failed or most recently ran. It deliberately
	// contains counts only: no prompt text, tool arguments, or request bodies.
	LastRequestBudget RequestBudgetResult
	// CalledTools is the set of tool names the loop actually invoked, in first-
	// seen order. It is recorded directly from each turn's BlockToolUse blocks,
	// BEFORE any lean/flatten rewrite of the model-facing history — so callers
	// (e.g. the dispatch low-signal / suspicious-no-op detectors) can tell what
	// ran without re-deriving it from History, which in the sub-agent flatten
	// path no longer carries BlockToolUse blocks.
	CalledTools []string
	// ToolCallCount is the total number of tool calls the model emitted across
	// the whole loop, counting every BlockToolUse block (duplicates included,
	// unlike the deduplicated CalledTools names). Distinct from invocations that
	// completed: malformed or truncated calls are rejected before execution and
	// still count here, so terminal-failure reporting can truthfully separate
	// "the model asked for N calls" from "N tools actually ran".
	ToolCallCount int
}

// MaxToolLoopIterations caps the LLM round-trips per turn when no explicit
// ToolLoopInput.MaxIterations is supplied. Kept as an alias for older tests and
// callers; the config package owns the single source of truth.
const MaxToolLoopIterations = config.DefaultToolLoopMaxIterations

// toolResultBlocks builds the model-facing blocks for one completed tool call.
// The tool_result block always comes first. Images are preserved as sibling
// BlockImages when they can be rewritten to inspect_image placeholders or sent
// directly to a vision provider. Otherwise a stub explains their omission.
func toolResultBlocks(out llm.Block, res *agenttools.Result, preserveImages bool) []llm.Block {
	if res == nil || len(res.Images) == 0 {
		return []llm.Block{out}
	}
	if !preserveImages {
		stub := fmt.Sprintf("[%d image(s) omitted: the active model has no vision support]", len(res.Images))
		if out.Content == "" {
			out.Content = stub
		} else {
			out.Content += "\n" + stub
		}
		return []llm.Block{out}
	}
	blocks := make([]llm.Block, 0, 1+len(res.Images))
	blocks = append(blocks, out)
	blocks = append(blocks, res.Images...)
	return blocks
}

func summarizeResult(res *agenttools.Result) string {
	if res == nil {
		return ""
	}
	// Prefer the curated one-line Note (e.g. Bash's "exit 1 · 2ms", or a
	// truncation/fallback caveat). It's purpose-built for a glance; the raw
	// result text is not.
	if res.Note != "" {
		return truncateRunes(res.Note, 80)
	}
	switch res.Type {
	case agenttools.ResultText:
		// First line only, truncated rune-safely (the old text[:80] sliced
		// bytes and could split a multibyte rune into invalid UTF-8).
		return truncateRunes(firstLine(res.Text), 80)
	case agenttools.ResultRows:
		return fmt.Sprintf("rows: %d", len(res.Rows))
	case agenttools.ResultJSON:
		return fmt.Sprintf("json: %d bytes", len(res.JSON))
	}
	return ""
}

// firstLine returns s up to the first newline.
func firstLine(s string) string {
	if i := strings.IndexByte(s, '\n'); i >= 0 {
		return s[:i]
	}
	return s
}

// truncateRunes caps s to max runes, appending an ellipsis when it cuts. It
// counts runes (not bytes), so it never splits a multibyte character.
func truncateRunes(s string, max int) string {
	r := []rune(s)
	if len(r) <= max {
		return s
	}
	return string(r[:max]) + "…"
}

func toolPreauthorized(granted []string, name string) bool {
	for _, g := range granted {
		if g == name {
			return true
		}
	}
	return false
}

func toolNamesForLog(tools []llm.Tool) []string {
	names := make([]string, 0, len(tools))
	for _, tool := range tools {
		if tool.Name != "" {
			names = append(names, tool.Name)
		}
	}
	return names
}

func temperatureForLog(t *float64) string {
	if t == nil {
		return "<nil>"
	}
	return fmt.Sprintf("%g", *t)
}

func systemHasLeanSubagentMarker(system string) bool {
	return strings.Contains(system, "bounded Cercano sub-agent")
}

func flattenToolUseSummary(calls []llm.Block) string {
	if len(calls) == 0 {
		return "I used the granted tools."
	}
	var b strings.Builder
	b.WriteString("I used the granted tools: ")
	for i, call := range calls {
		if i > 0 {
			b.WriteString(", ")
		}
		b.WriteString(call.ToolName)
	}
	b.WriteString(".")
	return b.String()
}

func flattenToolResultsForModel(calls, results []llm.Block) string {
	var b strings.Builder
	b.WriteString("Tool results from the granted tools follow. Use only these results and the original user request to continue.\n\n")
	byID := make(map[string]llm.Block, len(calls))
	for _, call := range calls {
		byID[call.ToolUseID] = call
	}
	for i, result := range results {
		// Skip sibling image blocks (BlockImage) that a vision-capable tool
		// result may have appended; the flattened text view carries no images.
		if result.Type != llm.BlockToolResult {
			continue
		}
		call := byID[result.ToolUseRef]
		if i > 0 {
			b.WriteString("\n\n")
		}
		name := call.ToolName
		if name == "" {
			name = "tool"
		}
		fmt.Fprintf(&b, "Tool result from %s(%s):\n", name, string(call.ToolInput))
		if result.IsError {
			b.WriteString("ERROR: ")
		}
		b.WriteString(result.Content)
	}
	b.WriteString("\n\nUsing only the tool results above, answer the original request. If the original request asked for citations, include exact file:line citations from the tool output.")
	return b.String()
}

// fenceDenialMessage renders the tool_result content when the active capability
// profile forbids a tool. It special-cases suggest_plan under the plan profile:
// a model that re-reaches for suggest_plan while already planning would otherwise
// get the generic "read-only … unavailable while planning" text, which reads as
// a self-contradiction (it was TRYING to plan). Instead tell it plainly that it
// is already in planning mode and what to do next (FU-1a).
func fenceDenialMessage(profileName, toolName string, tier llm.Permission) string {
	if profileName == "plan" && toolName == "suggest_plan" {
		return "already in planning mode — no need to call suggest_plan again. You are in the read-only planning fence now: investigate the codebase and author the effort's spec.md and plan.md. When the plan is ready call request_plan_approval with the effort — in a Git repository, approval commits the effort's spec.md and plan.md to git on the current branch (only those files) before leaving planning mode, and a failed commit keeps the session in planning mode; outside a Git repository approval simply leaves planning mode. To abandon planning call plan_exit."
	}
	return fmt.Sprintf("blocked: the %q profile is read-only — the tool %q (%s) is unavailable. Only read and plan actions are permitted while planning.", profileName, toolName, tier)
}

func RunToolLoop(ctx context.Context, in ToolLoopInput) (returned ToolLoopResult, returnErr error) {
	iterationExhausted := false
	tokenExhausted := false
	defer func() {
		returned.Termination = "completed"
		var le *llm.Error
		switch {
		case errors.Is(returnErr, context.Canceled), errors.Is(returnErr, context.DeadlineExceeded):
			returned.Pause = nil
			returned.Termination = "cancellation"
		case returned.Pause != nil:
			returned.Termination = "budget_pause"
		case errors.As(returnErr, &le) && le.Class == llm.ErrTokenBudgetExhausted:
			returned.Termination = "cumulative_token_exhaustion"
		case returnErr != nil:
			returned.Termination = "execution_failure"
		case tokenExhausted:
			returned.Termination = "cumulative_token_exhaustion"
		case iterationExhausted:
			returned.Termination = "iteration_exhaustion"
		}
	}()
	if in.Resume != nil && !in.Resumable {
		return ToolLoopResult{}, fmt.Errorf("resume requires Resumable")
	}
	requestedModel := in.Model
	var actualRoute *llm.ServingRoute
	defer func() {
		returned.Route = actualRoute
		if actualRoute != nil && actualRoute.ContextWindowKnown {
			returned.LastRequestBudget.Limit = actualRoute.ContextWindow
		}
	}()

	capacity, err := llm.ResolveRuntimeContext(ctx, in.Provider, in.Model, true)
	if err != nil {
		return ToolLoopResult{}, err
	}
	if capacity.Window > 0 {
		in.ContextWindow = capacity.Window
		in.ContextWindowKnown = true
		ctx = llm.WithRuntimeContext(ctx, capacity)
	}
	ctx = agenttools.WithWorkDir(ctx, in.WorkDir)
	ctx = agenttools.WithConversationID(ctx, in.ConversationID)
	if !in.Provider.Capabilities().SupportsTools {
		return ToolLoopResult{}, fmt.Errorf("provider %s does not support tools", in.Provider.Name())
	}

	emit := func(ev LoopEvent) {
		if in.EventSink != nil {
			in.EventSink(ev)
		}
	}

	maxIters, unlimitedIters := config.EffectiveMaxIterations(in.MaxIterations)
	tokenBudget := TokenBudget{Limit: in.TokenBudget}
	progress := &executionProgress{detect: in.DetectNonProgress}
	defer func() {
		tokenExhausted = tokenBudget.Exhausted()
		if (returnErr != nil || iterationExhausted || tokenExhausted) && returned.FinalText == "" {
			returned.FinalText = progress.handoff(nil)
		}
	}()
	defer func() { returned.CumulativeTokens = tokenBudget }()
	// initialContextWindow backstops the per-request clamp: the loop's target
	// resolution replaces in.ContextWindow each iteration, and a managed local
	// route reports Destination "local" with NO window (local runtime providers
	// carry no scoped metadata), which would otherwise silently lift the
	// small-window clamp that the caller's resolved window imposed.
	initialContextWindow := in.ContextWindow
	// This pre-loop value feeds only paths that reach a request without the
	// loop's own per-iteration recompute (the resumed-pending branch and the
	// post-loop final-answer requests); every ordinary iteration recomputes
	// from the freshly resolved target below.
	maxTokens := perRequestOutputCap(in, inference.TargetForContext(ctx, in.Provider, inference.Call{Model: in.Model, Tier: in.Tier, FallbackTier: in.FallbackTier}), initialContextWindow)

	userMessage := llm.Message{Role: llm.RoleUser, Blocks: buildUserBlocks(in.UserInput, in.Images)}
	hist := []llm.Message(nil)
	protectedPrefix := 0
	priorHistoryCount := 0
	if in.Resume == nil {
		hist = append(hist, in.ConvHistory...)
		if in.PinUserInput {
			// Keep the task at user priority, separate from generated summaries.
			hist = append([]llm.Message{userMessage}, hist...)
			protectedPrefix = 1
		} else {
			hist = append(hist, userMessage)
		}

		// Vision-as-tool: replace raw image blocks with text placeholders and
		// register each image in the per-conversation store, so the reasoning model
		// sees an inspect_image affordance instead of pixels. No-op when the store is
		// nil (vision-as-tool unconfigured) or ConversationID is empty. Copy-on-write:
		// leaves non-image history untouched.
		hist = RewriteImagesToPlaceholders(in.VisionStore, in.ConversationID, hist)
		priorHistoryCount = len(hist) - 1
		if priorHistoryCount < 0 {
			priorHistoryCount = 0
		}

	}

	// Advertisement half of the capability profile (see profile.go): when the
	// profile restricts, forbidden tools are filtered out of the catalog so the
	// model never reaches for a tool it can't have. Enforcement is separate,
	// below at the gate — filtering is ergonomics, not the fence.
	// The catalog is conversation-scoped: per-conversation presence (a paused
	// child with a budget request) is re-evaluated on every rebuild.
	hydratedTools := map[string]bool{}
	catalog := buildCompactToolCatalog(in.Registry, in.Profile, in.TightContextFallback, hydratedTools, in.ConversationID, in.DebugMode)
	if in.TightContextFallback {
		log.Printf("[tool-loop] compact fallback catalog: conv=%s provider=%s model=%s tools=%d names=%v", in.ConversationID, in.Provider.Name(), in.Model, len(catalog), toolNamesForLog(catalog))
	}

	// calledTools accumulates the tool names invoked across every iteration, in
	// first-seen order, recorded from the raw BlockToolUse blocks before any
	// flatten rewrite. Surfaced on ToolLoopResult.CalledTools.
	var calledTools []string
	calledSeen := map[string]bool{}
	// toolCallCount counts EVERY BlockToolUse the model emitted (deduplicated
	// only by nothing — every call counts), including malformed or truncated
	// calls that are rejected before execution. Surfaced on
	// ToolLoopResult.ToolCallCount so callers can distinguish requested calls
	// from executed ones without re-deriving from History.
	toolCallCount := 0
	recordCalled := func(blocks []llm.Block) {
		for _, b := range blocks {
			if b.Type != llm.BlockToolUse {
				continue
			}
			toolCallCount++
			if b.ToolName != "" && !calledSeen[b.ToolName] {
				calledSeen[b.ToolName] = true
				calledTools = append(calledTools, b.ToolName)
			}
		}
	}

	// appendTurn records a new (this-turn) assistant or tool-result message into
	// the model-facing history and notifies the host (OnTurnComplete) so it can
	// persist it immediately. The leading user message above is intentionally NOT
	// routed through here — the host persists it up front before the loop runs.
	appendTurn := func(m llm.Message) {
		hist = append(hist, m)
		if in.OnTurnComplete != nil {
			in.OnTurnComplete(redactInputOperationArgs(m))
		}
	}
	// appendModelTurn records only the next model's view of history. It is used
	// by FlattenToolResults so local providers see plain text while persistence
	// still records the original structured tool_use/tool_result transcript.
	appendModelTurn := func(m llm.Message) { hist = append(hist, m) }
	persistTurn := func(m llm.Message) {
		if in.OnTurnComplete != nil {
			in.OnTurnComplete(redactInputOperationArgs(m))
		}
	}

	consecutiveErrors := 0
	// consecutiveTruncationErrors mirrors consecutiveErrors but only counts
	// iterations whose every error result was a length-truncation rejection
	// (no generic tool failure among them). At the terminal abort it lets
	// the loop tell "the model kept emitting oversized calls" apart from
	// "the tools themselves kept failing".
	consecutiveTruncationErrors := 0
	var lastIn, lastOut int
	var cumulativeIn, cumulativeOut int
	defer func() { returned.CumulativeInputTokens, returned.CumulativeOutputTokens = cumulativeIn, cumulativeOut }()
	addUsage := func(resp llm.ChatResponse) {
		input, output := resp.InputTokens, resp.OutputTokens
		if resp.Usage.Input.Known {
			input = int(resp.Usage.Input.Value)
		}
		if resp.Usage.Output.Known {
			output = int(resp.Usage.Output.Value)
		}
		cumulativeIn += max(0, input)
		cumulativeOut += max(0, output)
	}

	// seenToolUse tracks every tool_use id already emitted in this conversation
	// (seeded from prior turns). A well-formed stream never reuses a tool_use id
	// across turns, so a re-emitted id means the model turn replays earlier
	// content — the fabricated-turn fingerprint the framing guard cannot see.
	seenToolUse := map[string]bool{}
	for _, m := range in.ConvHistory {
		for _, b := range m.Blocks {
			if b.Type == llm.BlockToolUse && b.ToolUseID != "" {
				seenToolUse[b.ToolUseID] = true
			}
		}
	}

	startIter := 0
	var pending *loopPending
	var lastBudget RequestBudgetResult
	if in.Resume != nil {
		cp := in.Resume.clone()
		hist, protectedPrefix, priorHistoryCount = cp.history, cp.protectedPrefix, cp.priorHistoryCount
		startIter, pending = cp.iterations, cp.pending
		tokenBudget.Spent, tokenBudget.Estimated = cp.tokens.Spent, cp.tokens.Estimated
		*progress = cp.progress
		consecutiveErrors, consecutiveTruncationErrors = cp.errors, cp.truncationErrors
		lastIn, lastOut, lastBudget = cp.lastIn, cp.lastOut, cp.lastBudget
		cumulativeIn, cumulativeOut = cp.cumulativeIn, cp.cumulativeOut
		calledTools, toolCallCount, seenToolUse = cp.calledTools, cp.toolCallCount, cp.seenToolUse
		hydratedTools, in.Profile, actualRoute = cp.hydratedTools, cp.profile, cp.route
		// Pending tool outcomes must use the same serving capacity as the
		// original response, not the caller's configured pre-fallback route.
		in.ContextWindow, in.ContextWindowKnown = cp.contextWindow, cp.contextWindowKnown
		for _, name := range calledTools {
			calledSeen[name] = true
		}
	}
	pauseRequested := func() bool { return in.Resumable && in.PauseRequested != nil && in.PauseRequested() }
	pause := func(reason string, iterations int, batch *loopPending) (ToolLoopResult, error) {
		// Cancellation is terminal, even when a safe pause was also requested.
		// Keep drained outcomes in the transcript, but never offer a checkpoint
		// that would let a canceled task resume its remaining calls.
		if err := ctx.Err(); err != nil {
			if batch != nil && len(batch.results) > 0 {
				appendTurn(llm.Message{Role: llm.RoleUser, Blocks: batch.results})
			}
			return ToolLoopResult{History: hist, Iterations: iterations,
				InputTokens: lastIn, OutputTokens: lastOut, CalledTools: append([]string(nil), calledTools...),
				ToolCallCount: toolCallCount, LastRequestBudget: lastBudget}, err
		}
		cp := (&LoopCheckpoint{Reason: reason, history: hist, protectedPrefix: protectedPrefix,
			priorHistoryCount: priorHistoryCount, iterations: iterations, pending: batch,
			cumulativeIn: cumulativeIn, cumulativeOut: cumulativeOut, tokens: tokenBudget, progress: *progress, errors: consecutiveErrors,
			truncationErrors: consecutiveTruncationErrors, lastIn: lastIn, lastOut: lastOut,
			lastBudget: lastBudget, calledTools: calledTools, toolCallCount: toolCallCount,
			seenToolUse: seenToolUse, hydratedTools: hydratedTools, profile: in.Profile, route: actualRoute,
			contextWindow: in.ContextWindow, contextWindowKnown: in.ContextWindowKnown}).clone()
		partialText := ""
		if batch != nil {
			partialText = batch.finalText
		}
		if partialText == "" {
			var calls []llm.Block
			if batch != nil {
				calls = batch.calls
			}
			partialText = progress.handoff(calls)
		}
		return ToolLoopResult{Pause: cp, FinalText: partialText, History: cp.clone().history, Iterations: iterations,
			InputTokens: lastIn, OutputTokens: lastOut, CalledTools: append([]string(nil), calledTools...),
			ToolCallCount: toolCallCount, LastRequestBudget: lastBudget}, nil
	}
	if in.Resumable {
		if tokenBudget.Exhausted() {
			return pause("tokens", startIter, pending)
		}
		if !unlimitedIters && (startIter > maxIters || (startIter == maxIters && pending == nil)) {
			return pause("iterations", startIter, pending)
		}
		if pauseRequested() {
			return pause("requested", startIter, pending)
		}
	}
	if pending != nil {
		startIter--
	} // finish the already-accounted response first
	// Scoped diagnostic trace for this loop: nil (all records no-ops) unless
	// the dispatch front door enabled one via ctx (internal/dispatchhistory).
	// Main turns and un-traced dispatches pay one context lookup and nothing
	// else; ordinary logs stay metadata-only by design.
	tr := dispatchhistory.From(ctx)

	// A stopped batch may still contain unexecuted calls. Before the child-only
	// continuation, close their tool-use records without executing any of them.
	joinStoppedBatch := func(calls, results []llm.Block) (bool, error) {
		if in.ChildResults == nil {
			return false, nil
		}
		note, err := in.ChildResults(ctx, true)
		if err != nil || note == "" {
			return false, err
		}
		completed := make(map[string]bool, len(results))
		for _, result := range results {
			completed[result.ToolUseRef] = true
		}
		var skipped []llm.Block
		for _, call := range calls {
			if !completed[call.ToolUseID] {
				skipped = append(skipped, llm.Block{Type: llm.BlockToolResult, ToolUseRef: call.ToolUseID, Content: "not executed: tool batch stopped at a permission or session-control boundary", IsError: true})
			}
		}
		if len(skipped) > 0 {
			appendTurn(llm.Message{Role: llm.RoleUser, Blocks: skipped})
		}
		appendTurn(llm.Message{Role: llm.RoleUser, Blocks: []llm.Block{{Type: llm.BlockText, Text: note}}})
		return true, nil
	}
	// A permission/control stop remains a stop: child evidence may require a
	// final model continuation, but must not reopen tool execution past it.
	earlyCompletion := false
	baseSystem := in.System
	for iter := startIter; unlimitedIters || iter < maxIters; iter++ {
		if pauseRequested() {
			count := iter
			if pending != nil {
				count++
			}
			return pause("requested", count, pending)
		}
		var resp llm.ChatResponse
		var toolCalls []llm.Block
		var finalText string
		var budget RequestBudgetResult
		flattenToolResults := in.flattenToolResults()
		var priorResults []llm.Block
		priorTruncRejections := 0
		priorWatchdogIntervened := false
		if pending != nil {
			resp, toolCalls, finalText = pending.response, pending.calls, pending.finalText
			flattenToolResults = pending.flatten
			priorResults, priorTruncRejections = pending.results, pending.truncRejections
			priorWatchdogIntervened = pending.watchdogIntervened
			budget = lastBudget
			pending = nil
		} else {
			if in.ChildResults != nil {
				note, err := in.ChildResults(ctx, false)
				if err != nil {
					return ToolLoopResult{History: hist}, err
				}
				if note != "" {
					appendTurn(llm.Message{Role: llm.RoleUser, Blocks: []llm.Block{{Type: llm.BlockText, Text: note}}})
				}
			}
			target := inference.TargetForContext(ctx, in.Provider, inference.Call{Model: requestedModel, Tier: in.Tier, FallbackTier: in.FallbackTier})
			if target.Profile != "" || target.Destination == "local" {
				in.Model = target.Model
				in.ContextWindow = target.ContextWindow
				in.ContextWindowKnown = target.ContextWindowKnown
			}
			// Authentication can select Local at a live inference boundary. Prepare
			// that actual serving instance before budgeting the next iteration.
			if in.Provider.Name() == "llama_server" {
				capacity, err := llm.ResolveRuntimeContext(ctx, in.Provider, in.Model, true)
				if err != nil {
					return ToolLoopResult{}, err
				}
				in.ContextWindow, in.ContextWindowKnown = capacity.Window, true
				ctx = llm.WithRuntimeContext(ctx, capacity)
			}
			// The output cap follows the route, request by request: a failover
			// leg switch re-resolves the target above, and the backup's request
			// must be budgeted against the BACKUP's supported output cap (or the
			// default when it reports none) — never the primary's. Runs after
			// the runtime-context refresh so a local model's clamp uses its
			// runtime-confirmed window, and falls back to the loop's initial
			// window when the resolved target reports none.
			maxTokens = perRequestOutputCap(in, target, initialContextWindow)

			// Tool results can add image blocks after the initial user/history rewrite.
			// Re-apply the vision-as-tool transform before every provider request so a
			// screenshot returned by a tool cannot be replayed as raw base64 on the next
			// iteration.
			hist = RewriteImagesToPlaceholders(in.VisionStore, in.ConversationID, hist)
			catalog = buildCompactToolCatalog(in.Registry, in.Profile, in.TightContextFallback, hydratedTools, in.ConversationID, in.DebugMode)
			// Compact BEFORE estimating the request budget so a compaction pass can
			// actually relieve pressure, rather than running after mechanical
			// trimming has already dropped messages. Sub-agent dispatches keep
			// history only in memory, so this synchronous pass is their only
			// compaction opportunity (the store-backed generator serves main turns).
			if iter == 0 {
				log.Printf("[loop-compaction] dispatch: conv=%s configured=%t", in.ConversationID, in.LoopCompactor != nil)
			}
			if in.LoopCompactor != nil {
				beforeCompact := len(hist)
				// Trace-only copy of the pre-compaction history; skipped entirely
				// (no allocation) when tracing is off.
				var beforeForTrace []llm.Message
				spentBeforeTrace := 0
				estimatedBeforeTrace := 0
				if tr != nil {
					beforeForTrace = dispatchhistory.Snapshot(hist)
					spentBeforeTrace = tokenBudget.Spent
					estimatedBeforeTrace = tokenBudget.Estimated
				}
				// Stamp dispatch correlation so the compactor's metadata telemetry
				// names the conversation and iteration every pass belongs to.
				compactCtx := WithLoopCompactionScope(ctx, LoopCompactionScope{ConversationID: in.ConversationID, Iteration: iter + 1, ContextWindow: in.ContextWindow, ContextWindowKnown: in.ContextWindowKnown})
				// Reaching here means a dispatch: LoopCompactor is set only by the
				// dispatch path, where UserInput is spec.Task. Main chat compaction is
				// background-only (compactiongen) and never enters this loop.
				compactCtx = compaction.WithTaskReference(compactCtx, in.UserInput)
				working := compactLoopHistory(compactCtx, in.LoopCompactor, hist[protectedPrefix:], &tokenBudget)
				// A capacity-limited prefix prevents append from overwriting history
				// retained by observers. The task is reference context, never input to freeze.
				hist = append(hist[:protectedPrefix:protectedPrefix], working...)
				if len(hist) != beforeCompact {
					// priorHistoryCount indexes into hist for tail preservation; a
					// compacted view invalidates it, so clamp instead of letting a
					// stale count mispreserve (or over-preserve) the tail.
					if priorHistoryCount > len(hist) {
						priorHistoryCount = len(hist)
					}
					log.Printf("[tool-loop] compacted loop history: conv=%s model=%s iter=%d before_messages=%d after_messages=%d", in.ConversationID, in.Model, iter+1, beforeCompact, len(hist))
				}
				// Include no-op/failing passes and same-size rewrites as well.
				tr.Compaction(iter+1, beforeForTrace, hist, tokenBudget.Spent-spentBeforeTrace, dispatchhistory.CompactionAccounting{ReportedTokens: tokenBudget.Spent - spentBeforeTrace - (tokenBudget.Estimated - estimatedBeforeTrace), EstimatedTokens: tokenBudget.Estimated - estimatedBeforeTrace})
			}
			// Refresh after synchronous compaction, which may update the scoped ledger.
			in.System = baseSystem + autonomyContext(ctx, in.Autonomy, in.ConversationID)
			effectiveSystem := in.System
			if in.TightContextFallback {
				effectiveSystem += compactToolDirectory(in.Registry, in.Profile, hydratedTools, in.ConversationID, in.DebugMode)
				log.Printf("[tool-loop] compact fallback catalog: conv=%s provider=%s model=%s iter=%d tools=%d hydrated=%d names=%v", in.ConversationID, in.Provider.Name(), in.Model, iter+1, len(catalog), len(hydratedTools), toolNamesForLog(catalog))
			}
			preserveTail := preservedLoopTail(hist, priorHistoryCount, protectedPrefix)
			beforeTrim := len(hist)
			if tokenBudget.Exhausted() {
				if in.Resumable {
					return pause("tokens", iter, nil)
				}
				return ToolLoopResult{FinalText: progress.handoff(nil), Iterations: iter, History: hist, InputTokens: lastIn, OutputTokens: lastOut, CalledTools: calledTools, ToolCallCount: toolCallCount}, tokenBudget.Err()
			}
			trimmed, computedBudget := TrimMessagesToBudget(RequestBudgetInput{
				System:          effectiveSystem,
				Messages:        hist,
				ProtectedPrefix: protectedPrefix,
				Tools:           catalog,
				MaxTokens:       maxTokens,
				ContextWindow:   in.ContextWindow,
			}, preserveTail)
			budget = computedBudget
			if budget.TrimmedMessages > 0 {
				hist = trimmed
				priorHistoryCount -= budget.TrimmedMessages
				if priorHistoryCount < 0 {
					priorHistoryCount = 0
				}
				log.Printf("[tool-loop] context budget trimmed history: conv=%s provider=%s model=%s iter=%d before_messages=%d after_messages=%d estimated_tokens=%d tool_tokens=%d output_reserve=%d limit=%d budget=%d", in.ConversationID, in.Provider.Name(), in.Model, iter+1, beforeTrim, len(hist), budget.EstimatedUsed, budget.ToolTokens, budget.OutputReserve, budget.Limit, budget.PromptBudget)
				if in.EventSink != nil {
					in.EventSink(LoopEvent{Kind: LoopNotice, Summary: "Conversation exceeds the model’s input budget — older messages were omitted from this request. Saved conversation history is unchanged."})
				}
			}
			if !budget.Fits {
				log.Printf("[tool-loop] context budget overflow before provider call: conv=%s provider=%s model=%s iter=%d estimated_tokens=%d tool_tokens=%d output_reserve=%d limit=%d budget=%d messages=%d tools=%d", in.ConversationID, in.Provider.Name(), in.Model, iter+1, budget.EstimatedUsed, budget.ToolTokens, budget.OutputReserve, budget.Limit, budget.PromptBudget, len(hist), len(catalog))
				return ToolLoopResult{Iterations: iter + 1, History: hist, InputTokens: lastIn, OutputTokens: lastOut, LastRequestBudget: budget, CalledTools: calledTools, ToolCallCount: toolCallCount}, budget.OverflowError()
			}
			emit(LoopEvent{
				Kind:  LoopRequestAccounting,
				Model: in.Model, Provider: in.Provider.Name(), RuntimeInstanceID: llm.ExpectedRuntimeContext(ctx).InstanceID,
				MessageTokens:          budget.MessageTokens,
				SystemTokens:           budget.SystemTokens,
				ToolSchemaTokens:       budget.ToolTokens,
				OutputReserveTokens:    budget.OutputReserve,
				EstimatedRequestTokens: budget.EstimatedUsed,
				ContextWindow:          budget.Limit,
				ContextWindowKnown:     in.ContextWindowKnown,
			})

			req := llm.ChatRequest{
				Model:          in.Model,
				Tier:           in.Tier,
				FallbackTier:   in.FallbackTier,
				System:         effectiveSystem,
				Messages:       hist,
				Tools:          catalog,
				MaxTokens:      maxTokens,
				Temperature:    in.Temperature,
				ConversationID: in.ConversationID,
				RequestID:      fmt.Sprintf("%s:%d", in.ConversationID, iter+1),
			}
			log.Printf("[tool-loop] model request: conv=%s provider=%s model=%s iter=%d stream=true temp=%s max_tokens=%d tools=%v lean_subagent_prompt=%t flatten_tool_results=%t system_prefix=%q user_prefix=%q history=%d message_tokens=%d system_tokens=%d tool_schema_tokens=%d output_reserve_tokens=%d estimated_request_tokens=%d context_window=%d context_window_known=%t prompt_budget=%d",
				in.ConversationID, in.Provider.Name(), in.Model, iter+1, temperatureForLog(req.Temperature), req.MaxTokens, toolNamesForLog(req.Tools), systemHasLeanSubagentMarker(req.System), in.flattenToolResults(), truncateRunes(strings.TrimSpace(req.System), 120), truncateRunes(strings.TrimSpace(in.UserInput), 120), len(req.Messages), budget.MessageTokens, budget.SystemTokens, budget.ToolTokens, budget.OutputReserve, budget.EstimatedUsed, budget.Limit, in.ContextWindowKnown, budget.PromptBudget)
			// The exact model-facing request (post-compaction, post-trim, pre
			// provider serialization) plus the budget accounting that produced it.
			tr.ModelRequest(iter+1, in.Provider.Name(), req, dispatchhistory.BudgetView{
				MessageTokens:          budget.MessageTokens,
				SystemTokens:           budget.SystemTokens,
				ToolTokens:             budget.ToolTokens,
				OutputReserve:          budget.OutputReserve,
				EstimatedRequestTokens: budget.EstimatedUsed,
				ContextWindow:          budget.Limit,
				ContextWindowKnown:     in.ContextWindowKnown,
				PromptBudget:           budget.PromptBudget,
				TrimmedMessages:        budget.TrimmedMessages,
			})
			rdr, err := in.Provider.StreamChat(ctx, req)
			if err != nil {
				tr.ModelResponse(iter+1, in.Provider.Name(), in.Model, llm.ChatResponse{}, err)
				return ToolLoopResult{Iterations: iter + 1, History: hist, InputTokens: lastIn, OutputTokens: lastOut, LastRequestBudget: budget, CalledTools: calledTools, ToolCallCount: toolCallCount}, err
			}
			resp, err = collectStreamFrom(ctx, in.Provider.Name(), rdr, in.OnTextDelta, noticeSink(in))
			rdr.Close()
			if resp.Route != nil {
				actualRoute = resp.Route
				in.ContextWindow = resp.Route.ContextWindow
				in.ContextWindowKnown = resp.Route.ContextWindowKnown
			}
			// The aggregated provider response: finish/stop reason, normalized
			// usage, actual serving route, and the exact returned blocks (partial
			// responses and stream errors are recorded too, with safe error codes).
			tr.ModelResponse(iter+1, in.Provider.Name(), resp.Model, resp, err)
			// Collection retains known usage even on an interrupted read. Charge
			// this physical response once, without making it resumable.
			addUsage(resp)
			tokenBudget.AddUsage(resp.Usage, resp.InputTokens, resp.OutputTokens)
			if err != nil {
				providerInput := lastIn
				if resp.InputTokens > 0 {
					providerInput = resp.InputTokens
				}
				providerOutput := lastOut
				if resp.OutputTokens > 0 {
					providerOutput = resp.OutputTokens
				}
				return ToolLoopResult{Iterations: iter + 1, History: hist, InputTokens: providerInput, OutputTokens: providerOutput, LastRequestBudget: budget, CalledTools: calledTools, ToolCallCount: toolCallCount}, err
			}
			lastIn, lastOut = resp.InputTokens, resp.OutputTokens
			noteAssembledTurn(in.ConversationID, resp.Blocks, seenToolUse)

			for _, b := range resp.Blocks {
				if b.Type == llm.BlockToolUse {
					toolCalls = append(toolCalls, b)
				}
				if b.Type == llm.BlockText {
					finalText += b.Text
				}
			}
			recordCalled(toolCalls)
			if len(toolCalls) > 0 && flattenToolResults {
				persistTurn(llm.Message{Role: llm.RoleAssistant, Blocks: resp.Blocks})
				appendModelTurn(llm.Message{Role: llm.RoleAssistant, Blocks: []llm.Block{{Type: llm.BlockText, Text: flattenToolUseSummary(toolCalls)}}})
			} else {
				appendTurn(llm.Message{Role: llm.RoleAssistant, Blocks: resp.Blocks})
			}
			log.Printf("[tool-loop] model response: conv=%s provider=%s model=%s iter=%d stop_reason=%q tool_calls=%d text_len=%d tokens_in=%d tokens_out=%d text_prefix=%q",
				in.ConversationID, in.Provider.Name(), in.Model, iter+1, resp.StopReason, len(toolCalls), len([]rune(finalText)), lastIn, lastOut, truncateRunes(strings.TrimSpace(finalText), 160))
			lastBudget = budget
			if tokenBudget.Exhausted() && len(toolCalls) > 0 {
				if in.Resumable {
					return pause("tokens", iter+1, &loopPending{response: resp, calls: toolCalls, finalText: finalText, flatten: flattenToolResults})
				}
				// The crossing response is kept (already billed and recorded above),
				// but its tool calls never run: each executed call invites another
				// model round-trip, and the budget exists to stop exactly that.
				// A final no-tool-call answer is allowed to complete normally —
				// failing a finished dispatch would waste the whole spend.
				log.Printf("[tool-loop] token budget exhausted: conv=%s provider=%s model=%s iter=%d spent=%d budget=%d pending_tool_calls=%d",
					in.ConversationID, in.Provider.Name(), in.Model, iter+1, tokenBudget.Spent, tokenBudget.Limit, len(toolCalls))
				emit(LoopEvent{Kind: LoopNotice, Summary: fmt.Sprintf("dispatch stopped: token budget exhausted (~%d of %d tokens)", tokenBudget.Spent, tokenBudget.Limit)})
				return ToolLoopResult{FinalText: progress.handoff(toolCalls), Iterations: iter + 1, History: hist, InputTokens: lastIn, OutputTokens: lastOut, CalledTools: calledTools, ToolCallCount: toolCallCount, LastRequestBudget: budget}, tokenBudget.Err()
			}
		} // provider phase; a resumed batch must not request or record this response again
		if len(toolCalls) == 0 {
			// A safety refusal arrives as a SUCCESSFUL stream (200, stop reason
			// "refusal", usually no content) — without this check it would end
			// the turn as a silent empty reply. Surface it typed, keep whatever
			// text arrived before the decline, and never retry: the trigger
			// rides the conversation history, so the same request would be
			// declined again.
			if llm.IsRefusal(resp.StopReason) {
				emit(LoopEvent{Kind: LoopNotice, Summary: "The provider's safety classifier declined this request — no reply was produced."})
				return ToolLoopResult{
						FinalText: finalText, FinalBlocks: resp.Blocks,
						Iterations: iter + 1, History: hist,
						InputTokens: lastIn, OutputTokens: lastOut,
						LastRequestBudget: budget,
						CalledTools:       calledTools, ToolCallCount: toolCallCount,
					}, &llm.Error{
						Class:    llm.ErrRefusal,
						Provider: in.Provider.Name(),
						Err: fmt.Errorf("the model declined this request (stop reason %q): the provider's safety classifier produced no reply — the trigger usually rides the conversation history, so this conversation will keep being declined; start a fresh conversation or trim the history",
							resp.StopReason),
					}
			}
			if in.ChildResults != nil {
				note, err := in.ChildResults(ctx, true)
				if err != nil {
					return ToolLoopResult{History: hist}, err
				}
				if note != "" {
					appendTurn(llm.Message{Role: llm.RoleUser, Blocks: []llm.Block{{Type: llm.BlockText, Text: note}}})
					continue // A join is evidence for another model turn, not a terminal-status delay.
				}
			}
			if in.WatchdogTurnEnd != nil && strings.TrimSpace(finalText) != "" {
				wd := in.WatchdogTurnEnd(ctx, finalText, hist)
				switch wd.Action {
				case "challenge", "block":
					revise := wd.Revise
					if revise == "" {
						revise = "Address the issue and revise your reply"
					}
					var note string
					if wd.Action == "block" {
						note = "Blocked — comply required. watchdog (" + wd.Protocol + "): " + wd.Challenge + ". " + revise + " (required — no override)."
					} else {
						note = "Challenge — comply or justify. watchdog (" + wd.Protocol + "): " + wd.Challenge + ". " + revise + ", or call `justify` with a reason."
					}
					emit(LoopEvent{Kind: LoopWatchdogChallenge, Detail: wd.Protocol, Summary: wd.Challenge})
					// The assistant turn was already appended above (line 201); append
					// only the revise user message so the assistant reply appears once.
					appendTurn(llm.Message{Role: llm.RoleUser, Blocks: []llm.Block{{Type: llm.BlockText, Text: note}}})
					continue
				case "escalate":
					// v1: give up gracefully — surface the escalation and return the
					// reply (a human-confirm for turn_end is a follow-on).
					emit(LoopEvent{Kind: LoopWatchdogEscalate, Detail: wd.Protocol, Summary: wd.Challenge})
				case "allow", "":
					// fall through to return
				}
			}
			// A final reply that hit the output-token cap is explicitly
			// incomplete: return everything gathered (text, blocks, history,
			// usage, call accounting) but classify the turn as
			// ErrOutputTruncated so callers never mistake a severed answer
			// for a completed one.
			if llm.IsLengthTruncation(resp.StopReason) {
				// A confirmed length stop is recoverable exactly once, with
				// tools disabled so only prose is recovered — the
				// continuation's tool calls are never executed, and a second
				// cutoff or an unsafe continuation still returns explicitly
				// incomplete.
				//
				// Partial final prose: the answer was severed mid-sentence by
				// the per-turn output cap, so the model gets ONE continuation
				// to finish what it was writing, at the same cap.
				//
				// Empty reply: the cap was exhausted before any text was
				// produced, so repeating the request at the same cap would
				// reproduce the same cut. The model gets ONE retry at a
				// strictly larger output cap — but only when the ACTUAL
				// serving route positively reports a supported output limit
				// that large (see lengthStopRetryCap): the default per-turn
				// budget alone is not evidence of a larger supported cap, the
				// context window is never used as an output cap, and missing
				// or stale route metadata fails closed instead of retrying.
				contCap := maxTokens
				contNote := "Your reply was cut off at the output-token limit. Continue exactly where your text stopped and complete the answer in plain prose. Do not repeat the text you already wrote. Tools are disabled for this continuation."
				contSummary := "Reply hit the output-token limit — continuing once with tools disabled to finish the answer."
				emptyReply := strings.TrimSpace(finalText) == ""
				if emptyReply {
					retryCap := lengthStopRetryCap(in, maxTokens, budget, resp.Route)
					if retryCap <= maxTokens {
						// No strictly larger supported cap: honest incomplete,
						// not a doomed replay of the same request.
						//
						// Thinking counts against the output limit. When the
						// provider reports it, say so: "no text" with the whole
						// limit spent on thinking is a too-small limit for this
						// model, not an empty answer.
						thinking := ""
						if r := resp.Usage.Reasoning; r.Known && r.Value > 0 {
							thinking = fmt.Sprintf("; the provider reported %d of the %d-token limit as thinking", r.Value, maxTokens)
						}
						return ToolLoopResult{
								FinalText: finalText, FinalBlocks: resp.Blocks,
								Iterations: iter + 1, History: hist,
								InputTokens: lastIn, OutputTokens: lastOut,
								CalledTools: calledTools, ToolCallCount: toolCallCount,
							}, &llm.Error{
								Class:    llm.ErrOutputTruncated,
								Provider: in.Provider.Name(),
								Err: fmt.Errorf("the final reply was cut off at the output-token limit before any text was produced (stop reason %q) and no larger supported output cap is available%s — the text is explicitly incomplete",
									resp.StopReason, thinking),
							}
					}
					contCap = retryCap
					contNote = lengthStopRetryNote
					contSummary = "Reply hit the output-token limit with no text — retrying once with a larger output cap and tools disabled."
				}
				emit(LoopEvent{Kind: LoopNotice, Summary: contSummary})
				appendTurn(llm.Message{Role: llm.RoleUser, Blocks: []llm.Block{{Type: llm.BlockText, Text: contNote}}})
				contReq := llm.ChatRequest{
					Model:          in.Model,
					Tier:           in.Tier,
					FallbackTier:   in.FallbackTier,
					System:         in.System,
					Messages:       hist,
					MaxTokens:      contCap,
					Temperature:    in.Temperature,
					ConversationID: in.ConversationID,
					RequestID:      fmt.Sprintf("%s:%d:length", in.ConversationID, iter+1),
				}
				log.Printf("[tool-loop] length-stop continuation: conv=%s provider=%s model=%s iter=%d prefix_len=%d tools_disabled=true max_tokens=%d",
					in.ConversationID, in.Provider.Name(), in.Model, iter+1, len([]rune(finalText)), contReq.MaxTokens)
				cRdr, cErr := in.Provider.StreamChat(ctx, contReq)
				if cErr != nil {
					tr.ModelResponse(iter+1, in.Provider.Name(), in.Model, llm.ChatResponse{}, cErr)
					return ToolLoopResult{
						FinalText: finalText, FinalBlocks: resp.Blocks,
						Iterations: iter + 1, History: hist,
						InputTokens: lastIn, OutputTokens: lastOut,
						CalledTools: calledTools, ToolCallCount: toolCallCount,
					}, cErr
				}
				cresp, cErr := collectStreamFrom(ctx, in.Provider.Name(), cRdr, in.OnTextDelta, noticeSink(in))
				cRdr.Close()
				tr.ModelResponse(iter+1, in.Provider.Name(), cresp.Model, cresp, cErr)
				// Aggregate usage across the severed answer and its
				// continuation: charge this physical response once.
				addUsage(cresp)
				tokenBudget.AddUsage(cresp.Usage, cresp.InputTokens, cresp.OutputTokens)
				if cErr != nil {
					return ToolLoopResult{
						FinalText: finalText, FinalBlocks: resp.Blocks,
						Iterations: iter + 1, History: hist,
						InputTokens: lastIn, OutputTokens: lastOut,
						CalledTools: calledTools, ToolCallCount: toolCallCount,
					}, cErr
				}
				var contCalls []llm.Block
				contText := ""
				for _, b := range cresp.Blocks {
					if b.Type == llm.BlockToolUse {
						contCalls = append(contCalls, b)
					}
					if b.Type == llm.BlockText {
						contText += b.Text
					}
				}
				// Truthful accounting: the tools-disabled continuation's
				// calls are recorded as emitted but never executed.
				recordCalled(contCalls)
				noteAssembledTurn(in.ConversationID, cresp.Blocks, seenToolUse)
				appendTurn(llm.Message{Role: llm.RoleAssistant, Blocks: cresp.Blocks})
				contResult := ToolLoopResult{
					FinalText: mergeLengthSeveredPrefix(finalText, contText),
					FinalBlocks: append(append([]llm.Block(nil), resp.Blocks...),
						cresp.Blocks...),
					Iterations: iter + 1, History: hist,
					InputTokens: cresp.InputTokens, OutputTokens: cresp.OutputTokens,
					CalledTools: calledTools, ToolCallCount: toolCallCount,
				}
				if len(contCalls) > 0 {
					// Unsafe continuation: the model reached for a tool
					// despite the disabled catalog. Nothing is executed.
					log.Printf("[tool-loop] unsafe length-stop continuation: conv=%s provider=%s model=%s iter=%d rejected_tool_calls=%d (never executed)",
						in.ConversationID, in.Provider.Name(), in.Model, iter+1, len(contCalls))
					return contResult, &llm.Error{
						Class:    llm.ErrOutputTruncated,
						Provider: in.Provider.Name(),
						Err: fmt.Errorf("the tools-disabled continuation after a length stop attempted %d tool call(s); none were executed and the reply is explicitly incomplete",
							len(contCalls)),
					}
				}
				if llm.IsLengthTruncation(cresp.StopReason) {
					return contResult, &llm.Error{
						Class:    llm.ErrOutputTruncated,
						Provider: in.Provider.Name(),
						Err: fmt.Errorf("the reply was cut off at the output-token limit again on the tools-disabled continuation (stop reason %q) — the text is explicitly incomplete",
							cresp.StopReason),
					}
				}
				if llm.IsRefusal(cresp.StopReason) {
					return contResult, &llm.Error{
						Class:    llm.ErrRefusal,
						Provider: in.Provider.Name(),
						Err:      fmt.Errorf("the tools-disabled continuation was declined by the provider's safety classifier (stop reason %q) — the text is explicitly incomplete", cresp.StopReason),
					}
				}
				// Completed: the merged prose spans both responses, and
				// usage was aggregated above.
				return contResult, nil
			}
			return ToolLoopResult{
				FinalText: finalText, FinalBlocks: resp.Blocks,
				Iterations: iter + 1, History: hist,
				InputTokens: lastIn, OutputTokens: lastOut,
				CalledTools: calledTools, ToolCallCount: toolCallCount,
			}, nil
		}

		if pauseRequested() {
			return pause("requested", iter+1, &loopPending{response: resp, calls: toolCalls, finalText: finalText, flatten: flattenToolResults, results: priorResults, truncRejections: priorTruncRejections, watchdogIntervened: priorWatchdogIntervened})
		}
		for _, tc := range toolCalls {
			emit(LoopEvent{Kind: LoopToolUseStart, ToolUseID: tc.ToolUseID, ToolName: tc.ToolName})
			emit(LoopEvent{Kind: LoopToolUseStop, ToolUseID: tc.ToolUseID, ToolName: tc.ToolName, ArgsJSON: visibleToolArgs(tc)})
		}

		results := append([]llm.Block(nil), priorResults...)
		// truncRejections counts this iteration's tool calls rejected before
		// execution because length truncation sliced their arguments mid-JSON.
		// It feeds the consecutive-error abort below, which classifies a run of
		// truncation rejections distinctly from generic tool failures.
		truncRejections := priorTruncRejections

		type pendingCall struct {
			block llm.Block
			tool  agenttools.Tool
			tier  llm.Permission
		}
		// Re-read the live host fence before classifying pending work, including
		// a resumed response. Reads still execute in parallel after this fence.
		if in.CurrentProfile != nil {
			current, err := in.CurrentProfile(ctx)
			if err != nil {
				return ToolLoopResult{}, err
			}
			in.Profile = current
		}
		var rCalls, wxCalls []pendingCall
		completed := map[string]bool{}
		for _, r := range priorResults {
			if r.Type == llm.BlockToolResult {
				completed[r.ToolUseRef] = true
			}
		}
		for _, tc := range toolCalls {
			if completed[tc.ToolUseID] {
				continue
			}
			// Ordered exactly as the model requested the calls, with the raw
			// arguments it emitted — the trace's tool-call record.
			tr.ToolCall(iter+1, tc.ToolUseID, tc.ToolName, string(tc.ToolInput))
			// A wrapped malformed input never reaches the tool: answer with
			// the raw text so the model can see exactly what it emitted.
			if raw, malformed := llm.MalformedToolInput(tc.ToolInput); malformed {
				// Distinguish a genuine authoring mistake from a size-limit
				// truncation. When the response was cut off at the output-token
				// cap (StopReason "length"/"max_tokens"), the arguments were
				// sliced off mid-JSON — the input is not "invalid", it is
				// incomplete because the payload was too large to emit in one
				// call. Telling the model to "resend valid JSON" here makes it
				// resend the same oversized call and truncate again (an infinite
				// retry). Instead, name the truncation and tell it to chunk.
				truncatedInput := llm.IsLengthTruncation(resp.StopReason)
				if truncatedInput {
					truncRejections++
				}
				var content string
				if truncatedInput {
					content = fmt.Sprintf("this tool call was cut off at the output-token limit — the arguments are incomplete because the payload was too large to emit in one call, not because the JSON was malformed. Do NOT resend the same call. If you are writing a file, split it into several smaller Write/Edit calls (write part, then append the rest with additional Edit calls). Raw (truncated) input received: %s", truncateForError(raw))
				} else {
					content = fmt.Sprintf("tool input was not valid JSON — resend the call with arguments as a single valid JSON object. Raw input received: %s", truncateForError(raw))
				}
				results = append(results, llm.Block{
					Type: llm.BlockToolResult, ToolUseRef: tc.ToolUseID,
					Content: content,
					IsError: true,
				})
				continue
			}
			if in.TightContextFallback && tc.ToolName == enableToolsName {
				content, isErr := handleEnableTools(tc.ToolInput, in.Registry, in.Profile, hydratedTools)
				log.Printf("[tool-loop] compact fallback hydration: conv=%s requested=%s result=%q", in.ConversationID, string(tc.ToolInput), content)
				results = append(results, llm.Block{Type: llm.BlockToolResult, ToolUseRef: tc.ToolUseID, Content: content, IsError: isErr})
				continue
			}
			tool, ok := in.Registry.Get(tc.ToolName)
			if !ok {
				results = append(results, llm.Block{
					Type: llm.BlockToolResult, ToolUseRef: tc.ToolUseID,
					Content: "unknown tool: " + tc.ToolName, IsError: true,
				})
				continue
			}
			perm := tool.Permission()
			if ap, ok := tool.(agenttools.ArgsPermissioner); ok {
				perm = ap.PermissionFor(tc.ToolInput)
			}
			tier := agenttools.PermissionToLLM(perm)
			// Enforcement half of the capability profile (see profile.go): the
			// fence. A tool the active profile forbids is denied outright here,
			// before it can be run (R path) or confirmed (W/X path) — there is
			// no "yes" available. This is not the same as the catalog filter
			// above: filtering only shapes what the model is offered; this
			// catches a forbidden tool that arrives by any other route
			// (hallucinated name, replayed turn, future code path).
			if !in.Profile.Allows(tier, tc.ToolName) {
				emit(LoopEvent{Kind: LoopToolExecComplete, ToolUseID: tc.ToolUseID, ToolName: tc.ToolName, Summary: "blocked by " + in.Profile.Name + " profile", IsError: true})
				results = append(results, llm.Block{
					Type: llm.BlockToolResult, ToolUseRef: tc.ToolUseID,
					Content: fenceDenialMessage(in.Profile.Name, tc.ToolName, tier),
					IsError: true,
				})
				continue
			}
			if in.TightContextFallback && !compactFallbackAllows(tier, tc.ToolName) && !hydratedTools[tc.ToolName] {
				results = append(results, llm.Block{
					Type: llm.BlockToolResult, ToolUseRef: tc.ToolUseID,
					Content: fmt.Sprintf("tool %q is not enabled in compact fallback mode; call enable_tools first if it appears in the compact tool directory", tc.ToolName),
					IsError: true,
				})
				continue
			}
			pc := pendingCall{block: tc, tool: tool, tier: tier}
			if tier == llm.PermR {
				rCalls = append(rCalls, pc)
			} else {
				wxCalls = append(wxCalls, pc)
			}
		}

		// Preserve tool images for vision-as-tool even when the reasoning provider
		// is text-only. The next iteration rewrites them to inspect_image
		// placeholders before sending history to the provider.
		preserveImages := (in.VisionStore != nil && in.ConversationID != "") || in.Provider.Capabilities().SupportsVision
		type rr struct {
			idx    int
			blocks []llm.Block
		}
		rChan := make(chan rr, len(rCalls))
		admitted := 0
		for i, pc := range rCalls {
			if pauseRequested() {
				break
			}
			admitted++
			go func(i int, pc pendingCall) {
				execCtx := agenttools.WithProgressEmitter(ctx, func(progress agenttools.ProgressEvent) {
					emit(loopProgressEvent(pc.block.ToolUseID, pc.block.ToolName, progress))
				})

				emit(LoopEvent{Kind: LoopToolExecStart, ToolUseID: pc.block.ToolUseID, ToolName: pc.block.ToolName})
				res, err := pc.tool.Execute(agenttools.WithInputCallID(execCtx, pc.block.ToolUseID), pc.block.ToolInput)
				out := llm.Block{Type: llm.BlockToolResult, ToolUseRef: pc.block.ToolUseID}
				var blocks []llm.Block
				if err != nil {
					// Errors bypass the result constructors, so their content
					// gets the same ceilings here as successful results below.
					out.Content = boundToolError(err, in.ContextWindow)
					out.IsError = true
					tr.ToolResult(iter+1, pc.block.ToolUseID, pc.block.ToolName, out.Content, true, 0, false)
					blocks = []llm.Block{out}
					emit(LoopEvent{Kind: LoopToolExecComplete, ToolUseID: pc.block.ToolUseID, ToolName: pc.block.ToolName, Summary: truncateRunes(out.Content, 200), IsError: true})
				} else {
					// Same window ceiling as the sequential path below. R-tier
					// reads run here, and this is the path the production
					// incident took: one unscoped Grep returning ~346 KB into a
					// 32k window. See capToolResultForWindow.
					orig := res.LLMContent()
					content, capped := capToolResultForWindow(orig, in.ContextWindow)
					if capped {
						log.Printf("[tool-loop] tool result capped to window: conv=%s tool=%s window=%d final_bytes=%d",
							in.ConversationID, pc.block.ToolName, in.ContextWindow, len(content))
					}
					// Exact model-facing result content (truncation marker
					// included) plus the cap evidence.
					tr.ToolResult(iter+1, pc.block.ToolUseID, pc.block.ToolName, content, false, len(orig), capped)
					out.Content = content
					out.StartLine = res.StartLine
					blocks = toolResultBlocks(out, res, preserveImages)
					emit(LoopEvent{Kind: LoopToolExecComplete, ToolUseID: pc.block.ToolUseID, ToolName: pc.block.ToolName, Summary: summarizeResult(res), Detail: res.Detail, StartLine: res.StartLine, IsError: false})
				}
				rChan <- rr{idx: i, blocks: blocks}
			}(i, pc)
		}
		rResults := make([][]llm.Block, admitted)
		for range admitted {
			r := <-rChan
			rResults[r.idx] = r.blocks
		}
		for i, blocks := range rResults {
			if len(blocks) > 0 {
				progress.observe(rCalls[i].block, blocks[0])
			}
			results = append(results, blocks...)
		}

		if ctx.Err() != nil || pauseRequested() {
			return pause("requested", iter+1, &loopPending{response: resp, calls: toolCalls, finalText: finalText, flatten: flattenToolResults, results: results, truncRejections: truncRejections, watchdogIntervened: priorWatchdogIntervened})
		}
		watchdogIntervened := priorWatchdogIntervened
		for _, pc := range wxCalls {
			if pauseRequested() {
				return pause("requested", iter+1, &loopPending{response: resp, calls: toolCalls, finalText: finalText, flatten: flattenToolResults, results: results, truncRejections: truncRejections, watchdogIntervened: watchdogIntervened})
			}
			// Check each queued entry, not just batch classification: an earlier
			// entry or an external /plan during inference may have changed state.
			// This precedes watchdog escalation as well as the normal confirm gate.
			if in.CurrentProfile != nil {
				current, err := in.CurrentProfile(ctx)
				if err != nil {
					return ToolLoopResult{}, err
				}
				in.Profile = current
			}

			// An earlier queued control call may have tightened or lifted the
			// local fence since classification. Revalidate every W/X call before
			// watchdog escalation or permission can authorize execution.
			if !in.Profile.Allows(pc.tier, pc.block.ToolName) {
				emit(LoopEvent{Kind: LoopToolExecComplete, ToolUseID: pc.block.ToolUseID, ToolName: pc.block.ToolName, Summary: "blocked by " + in.Profile.Name + " profile", IsError: true})
				results = append(results, llm.Block{Type: llm.BlockToolResult, ToolUseRef: pc.block.ToolUseID, Content: fenceDenialMessage(in.Profile.Name, pc.block.ToolName, pc.tier), IsError: true})
				continue
			}
			// Snapshot arguments before any external approval callback.
			pc.block.ToolInput = append(json.RawMessage(nil), pc.block.ToolInput...)
			approvedArgs := append(json.RawMessage(nil), pc.block.ToolInput...)
			experiment := pc.block.ToolName == "plan_experiment"
			watchdogApproved := false
			if in.WatchdogGate != nil {
				wd := in.WatchdogGate(ctx, pc.block.ToolName, append(json.RawMessage(nil), approvedArgs...), hist)
				switch wd.Action {
				case "challenge":
					emit(LoopEvent{Kind: LoopWatchdogChallenge, ToolUseID: pc.block.ToolUseID, ToolName: pc.block.ToolName, Tier: string(pc.tier), Detail: wd.Protocol, Summary: wd.Challenge})
					results = append(results, llm.Block{
						Type: llm.BlockToolResult, ToolUseRef: pc.block.ToolUseID,
						Content: "Challenge — comply or justify. watchdog (" + wd.Protocol + "): " + wd.Challenge + " Follow the protocol first, or call `justify` with a reason to override.",
						IsError: false,
					})
					watchdogIntervened = true
					continue
				case "block":
					emit(LoopEvent{Kind: LoopWatchdogBlock, ToolUseID: pc.block.ToolUseID, ToolName: pc.block.ToolName, Tier: string(pc.tier), Detail: wd.Protocol, Summary: wd.Challenge})
					results = append(results, llm.Block{
						Type: llm.BlockToolResult, ToolUseRef: pc.block.ToolUseID,
						Content: "⚡ watchdog (" + wd.Protocol + "): " + wd.Challenge + " Blocked — follow the protocol first (no override available).",
						IsError: true,
					})
					watchdogIntervened = true
					continue
				case "escalate":
					emit(LoopEvent{Kind: LoopWatchdogEscalate, ToolUseID: pc.block.ToolUseID, ToolName: pc.block.ToolName, Tier: string(pc.tier), Detail: wd.Protocol, Summary: wd.Challenge})
					if in.PermissionRequester == nil {
						results = append(results, llm.Block{
							Type: llm.BlockToolResult, ToolUseRef: pc.block.ToolUseID,
							Content: "⚡ watchdog escalation (" + wd.Protocol + "): no reviewer available — action not executed.",
							IsError: true,
						})
						watchdogIntervened = true
						continue
					}
					allow, err := in.PermissionRequester(ctx, pc.block.ToolUseID, pc.block.ToolName, append(json.RawMessage(nil), approvedArgs...), pc.tier, agenttools.IsDestructive(pc.tool))
					if err != nil {
						return ToolLoopResult{}, err
					}
					if !allow {
						results = append(results, llm.Block{
							Type: llm.BlockToolResult, ToolUseRef: pc.block.ToolUseID,
							Content: "watchdog escalation upheld by the user — action not executed.",
							IsError: true,
						})
						watchdogIntervened = true
						continue
					}
					// Human explicitly approved via the escalation prompt; skip the
					// normal permission gate below to avoid a second prompt.
					watchdogApproved = true
				case "allow", "":
					// fall through to the normal permission gate + execute
				}
			}
			// Read the permission mode per call (not once per turn) so a
			// mid-turn /strict|/permissive|/bypass change takes effect
			// immediately — consistent with the per-call allowlist read below
			// and with PermissionStore.Mode()'s "per gate decision" contract.
			mode := ModePermissive
			if in.Permissions != nil {
				mode = in.Permissions.Mode()
			}
			isMCP := agenttools.OriginOf(pc.tool) == agenttools.OriginMCP
			allowlisted := in.Permissions != nil && in.Permissions.IsMCPAllowed(pc.block.ToolName)
			preauthorized := toolPreauthorized(in.PreauthorizedTools, pc.block.ToolName)
			// A WIP-consuming `git stash` always requires a human confirm — the
			// agent must never silently set a human's uncommitted work aside.
			// This ORs in ahead of the mode-based gate so no permission mode can
			// skip it, and it deliberately sits outside the preauthorized check
			// so a sub-agent tool grant cannot wave it through either.
			forceConfirm := experiment || requiresForcedConfirm(pc.block.ToolName, pc.block.ToolInput)
			if !watchdogApproved && (forceConfirm || (!preauthorized && GateDecisionForTool(mode, pc.tier, pc.block.ToolName, isMCP, allowlisted))) {
				if in.PermissionRequester == nil {
					results = append(results, llm.Block{
						Type: llm.BlockToolResult, ToolUseRef: pc.block.ToolUseID,
						Content: "no permission requester wired", IsError: true,
					})
					appendTurn(llm.Message{Role: llm.RoleUser, Blocks: results})
					joined, err := joinStoppedBatch(toolCalls, results)
					if err != nil {
						return ToolLoopResult{Iterations: iter + 1, History: hist}, err
					}
					if joined {
						earlyCompletion = true
						maxIters = iter + 1
						goto completion
					}
					return ToolLoopResult{FinalText: finalText, Iterations: iter + 1, History: hist, InputTokens: lastIn, OutputTokens: lastOut, CalledTools: calledTools, ToolCallCount: toolCallCount}, nil
				}
				destructive := agenttools.IsDestructive(pc.tool)
				emit(LoopEvent{Kind: LoopPermissionRequired, ToolUseID: pc.block.ToolUseID, ToolName: pc.block.ToolName, ArgsJSON: string(pc.block.ToolInput), Tier: string(pc.tier), Destructive: destructive})
				allow, err := in.PermissionRequester(ctx, pc.block.ToolUseID, pc.block.ToolName, append(json.RawMessage(nil), approvedArgs...), pc.tier, destructive)
				var followUp *FollowUpDenial
				if errors.As(err, &followUp) {
					// "Chat about this": the user declined the tool but sent a redirect.
					// Ordinary tools keep the historical behavior: record the redirect as
					// this call's tool_result and continue so the model answers inline.
					// Session-control tools are different: the requested mode/state
					// transition did not happen, so continuing the same turn would let the
					// model improvise past a failed control boundary.
					results = append(results, llm.Block{
						Type: llm.BlockToolResult, ToolUseRef: pc.block.ToolUseID,
						Content: followUp.Message, IsError: !followUp.Handled,
					})
					if followUp.Handled {
						emit(LoopEvent{Kind: LoopToolExecComplete, ToolUseID: pc.block.ToolUseID, ToolName: pc.block.ToolName, Summary: truncateRunes(followUp.Message, 200)})
					}
					if IsSessionControlTool(pc.block.ToolName) {
						appendTurn(llm.Message{Role: llm.RoleUser, Blocks: results})
						joined, err := joinStoppedBatch(toolCalls, results)
						if err != nil {
							return ToolLoopResult{Iterations: iter + 1, History: hist}, err
						}
						if joined {
							earlyCompletion = true
							maxIters = iter + 1
							goto completion
						}
						return ToolLoopResult{FinalText: finalText, Iterations: iter + 1, History: hist, InputTokens: lastIn, OutputTokens: lastOut, CalledTools: calledTools, ToolCallCount: toolCallCount}, nil
					}
					continue
				}
				if err != nil {
					return ToolLoopResult{}, err
				}
				if !allow {
					results = append(results, llm.Block{
						Type: llm.BlockToolResult, ToolUseRef: pc.block.ToolUseID,
						Content: "user denied execution", IsError: true,
					})
					appendTurn(llm.Message{Role: llm.RoleUser, Blocks: results})
					joined, err := joinStoppedBatch(toolCalls, results)
					if err != nil {
						return ToolLoopResult{Iterations: iter + 1, History: hist}, err
					}
					if joined {
						earlyCompletion = true
						maxIters = iter + 1
						goto completion
					}
					return ToolLoopResult{FinalText: finalText, Iterations: iter + 1, History: hist, InputTokens: lastIn, OutputTokens: lastOut, CalledTools: calledTools, ToolCallCount: toolCallCount}, nil
				}
			}
			// Approval is not authority to cross a profile fence changed while waiting.
			if in.CurrentProfile != nil {
				current, err := in.CurrentProfile(ctx)
				if err != nil {
					return ToolLoopResult{}, err
				}
				in.Profile = current
			}
			if err := ctx.Err(); err != nil {
				return ToolLoopResult{}, err
			}
			if !in.Profile.Allows(pc.tier, pc.block.ToolName) {
				emit(LoopEvent{Kind: LoopToolExecComplete, ToolUseID: pc.block.ToolUseID, ToolName: pc.block.ToolName, Summary: "blocked by " + in.Profile.Name + " profile", IsError: true})
				results = append(results, llm.Block{Type: llm.BlockToolResult, ToolUseRef: pc.block.ToolUseID, Content: fenceDenialMessage(in.Profile.Name, pc.block.ToolName, pc.tier), IsError: true})
				continue
			}
			execCtx := agenttools.WithProgressEmitter(ctx, func(progress agenttools.ProgressEvent) {
				emit(loopProgressEvent(pc.block.ToolUseID, pc.block.ToolName, progress))
			})
			if experiment {
				execCtx = invocationapproval.With(execCtx, pc.block.ToolName, approvedArgs)
				pc.block.ToolInput = approvedArgs
			}
			emit(LoopEvent{Kind: LoopToolExecStart, ToolUseID: pc.block.ToolUseID, ToolName: pc.block.ToolName})
			res, err := pc.tool.Execute(agenttools.WithInputCallID(execCtx, pc.block.ToolUseID), pc.block.ToolInput)
			out := llm.Block{Type: llm.BlockToolResult, ToolUseRef: pc.block.ToolUseID}
			if err != nil {
				// Errors bypass the result constructors, so their content gets
				// the same ceilings here as the success path below.
				out.Content = boundToolError(err, in.ContextWindow)
				out.IsError = true
				tr.ToolResult(iter+1, pc.block.ToolUseID, pc.block.ToolName, out.Content, true, 0, false)
				emit(LoopEvent{Kind: LoopToolExecComplete, ToolUseID: pc.block.ToolUseID, ToolName: pc.block.ToolName, Summary: truncateRunes(out.Content, 200), IsError: true})
				results = append(results, out)
				if IsSessionControlTool(pc.block.ToolName) {
					appendTurn(llm.Message{Role: llm.RoleUser, Blocks: results})
					joined, err := joinStoppedBatch(toolCalls, results)
					if err != nil {
						return ToolLoopResult{Iterations: iter + 1, History: hist}, err
					}
					if joined {
						earlyCompletion = true
						maxIters = iter + 1
						goto completion
					}
					return ToolLoopResult{FinalText: finalText, Iterations: iter + 1, History: hist, InputTokens: lastIn, OutputTokens: lastOut, CalledTools: calledTools, ToolCallCount: toolCallCount}, nil
				}
			} else {
				// Last-resort ceiling before the result enters history. The
				// constructors already apply an absolute cap, but they are
				// context-free; this is the only layer that knows the window in
				// play, and it also covers producers the constructors never see
				// (MCP tools, future non-row results). Without it a single call
				// can exceed the window outright — and it cannot be recovered
				// from, because history trimming must preserve the newest
				// message, which is exactly this one.
				orig := res.LLMContent()
				content, capped := capToolResultForWindow(orig, in.ContextWindow)
				if capped {
					log.Printf("[tool-loop] tool result capped to window: conv=%s tool=%s window=%d final_bytes=%d",
						in.ConversationID, pc.block.ToolName, in.ContextWindow, len(content))
				}
				// Exact model-facing result content (truncation marker
				// included) plus the cap evidence.
				tr.ToolResult(iter+1, pc.block.ToolUseID, pc.block.ToolName, content, false, len(orig), capped)
				out.Content = content
				out.StartLine = res.StartLine
				emit(LoopEvent{Kind: LoopToolExecComplete, ToolUseID: pc.block.ToolUseID, ToolName: pc.block.ToolName, Summary: summarizeResult(res), Detail: res.Detail, StartLine: res.StartLine, IsError: false})
				results = append(results, toolResultBlocks(out, res, preserveImages)...)
				// Successful entry tightens the local fence and the next iteration's
				// rebuilt catalog. Successful handoffs still lift it immediately.
				if pc.block.ToolName == "suggest_plan" {
					in.Profile = PlanProfile()
				}
				if ToolLiftsPlanFence(pc.block.ToolName) {
					in.Profile = Profile{}
				}
			}
			progress.observe(pc.block, out)
		}

		allErrored := true
		for _, r := range results {
			if !r.IsError {
				allErrored = false
				break
			}
		}
		if flattenToolResults {
			persistTurn(llm.Message{Role: llm.RoleUser, Blocks: results})
			appendModelTurn(llm.Message{Role: llm.RoleUser, Blocks: []llm.Block{{Type: llm.BlockText, Text: flattenToolResultsForModel(toolCalls, results)}}})
		} else {
			appendTurn(llm.Message{Role: llm.RoleUser, Blocks: results})
		}

		if notice := progress.notice(); notice != "" {
			emit(LoopEvent{Kind: LoopNotice, Summary: notice})
			appendTurn(llm.Message{Role: llm.RoleUser, Blocks: []llm.Block{{Type: llm.BlockText, Text: notice}}})
		}

		switch {
		case watchdogIntervened:
			// Watchdog challenges/blocks/escalations are deliberate supervisory
			// refusals, not tool malfunctions — they must not feed the
			// consecutive-error abort (else strict-mode blocking could kill a turn).
		case allErrored:
			consecutiveErrors++
			// An iteration whose error results are ALL truncation rejections is
			// a size problem, not a tool problem; mixed or generic failures
			// keep the generic count reset so neither is mislabeled.
			if truncRejections > 0 && truncRejections == len(results) {
				consecutiveTruncationErrors++
			} else {
				consecutiveTruncationErrors = 0
			}
			if consecutiveErrors >= 3 {
				// Preserve everything gathered: the partial final text, the
				// full history (completed tool results included), and the
				// truthful call accounting — ToolCallCount counts every call
				// the model emitted, CalledTools the names it asked for, while
				// the unexecuted calls are exactly what did not run. The
				// handoff names the work that DID complete before the abort,
				// so prior writes are not lost alongside the failure.
				// Malformed arguments are rejected before tool execution. An
				// error result alone does not imply the tool never ran.
				var unexecutedToolCalls []llm.Block
				for _, tc := range toolCalls {
					if _, malformed := llm.MalformedToolInput(tc.ToolInput); malformed {
						unexecutedToolCalls = append(unexecutedToolCalls, tc)
					}
				}
				abortText := progress.handoff(unexecutedToolCalls)
				if strings.TrimSpace(finalText) != "" {
					abortText = finalText + "\n\n" + abortText
				}
				res := ToolLoopResult{
					FinalText: abortText, Iterations: iter + 1, History: hist,
					InputTokens: lastIn, OutputTokens: lastOut,
					CalledTools: calledTools, ToolCallCount: toolCallCount,
				}
				if consecutiveTruncationErrors == consecutiveErrors {
					// Repeated output truncation: the model kept emitting calls
					// too large for the output-token limit and none of them
					// executed. Classify distinctly from a generic execution
					// failure — a retry on this or any other provider repeats
					// the same truncation.
					return res, &llm.Error{
						Class:    llm.ErrOutputTruncated,
						Provider: in.Provider.Name(),
						Err:      fmt.Errorf("aborted: 3 consecutive iterations contained only tool calls rejected before execution because their arguments were cut off at the output-token limit"),
					}
				}
				return res, fmt.Errorf("aborted: 3 consecutive iterations of tool errors")
			}
		default:
			consecutiveErrors = 0
			consecutiveTruncationErrors = 0
		}
	}
completion:
	in.System = baseSystem + autonomyContext(ctx, in.Autonomy, in.ConversationID)
	iterationExhausted = !earlyCompletion
	if in.Resumable && !earlyCompletion {
		return pause("iterations", maxIters, nil)
	}
	// The no-tools degradation pass is another attempted finalization. Collect
	// every remaining child outcome before its model request; drain may return
	// one completed batch while other children are still running.
	if in.ChildResults != nil {
		for {
			note, err := in.ChildResults(ctx, true)
			if err != nil {
				return ToolLoopResult{Iterations: maxIters, History: hist}, err
			}
			if note == "" {
				break
			}
			appendTurn(llm.Message{Role: llm.RoleUser, Blocks: []llm.Block{{Type: llm.BlockText, Text: note}}})
		}
	}
	// Reached the iteration cap with tools still pending. Rather than erroring
	// out and discarding everything the model gathered, make one final pass with
	// no tools so it answers from what it has. Text deltas stream as usual.
	completionNotice := fmt.Sprintf("You've reached the %d-step tool limit for this turn. Stop calling tools and give your best answer now using what you've gathered.", maxIters)
	if earlyCompletion {
		completionNotice = "Tool execution stopped at a permission or session-control boundary. Do not retry the stopped action. Process the child outcomes and give your best answer using the available evidence."
	}
	hist = append(hist, llm.Message{Role: llm.RoleUser, Blocks: []llm.Block{{Type: llm.BlockText, Text: completionNotice}}})
	if protectedPrefix > 0 {
		// The no-tools final pass is still a request: do not bypass the
		// context guard or sacrifice the task to make room for its notice.
		var budget RequestBudgetResult
		hist, budget = TrimMessagesToBudget(RequestBudgetInput{
			System: in.System, Messages: hist, ProtectedPrefix: protectedPrefix,
			MaxTokens: maxTokens, ContextWindow: in.ContextWindow,
		}, preservedLoopTail(hist, priorHistoryCount, protectedPrefix))
		if !budget.Fits {
			return ToolLoopResult{Iterations: maxIters, History: hist, InputTokens: lastIn, OutputTokens: lastOut, LastRequestBudget: budget, CalledTools: calledTools, ToolCallCount: toolCallCount}, budget.OverflowError()
		}
	}
	finalReq := llm.ChatRequest{Model: in.Model, Tier: in.Tier, FallbackTier: in.FallbackTier, System: in.System, Messages: hist, MaxTokens: maxTokens, Temperature: in.Temperature}
	// Trace the iteration-cap degradation pass too: the exact no-tools request
	// the model sees here is part of the dispatch's story.
	tr.ModelRequest(maxIters+1, in.Provider.Name(), finalReq, dispatchhistory.BudgetView{})
	rdr, err := in.Provider.StreamChat(ctx, finalReq)
	if err != nil {
		finalBudget := EstimateRequestBudget(RequestBudgetInput{System: in.System, Messages: hist, MaxTokens: maxTokens, ContextWindow: in.ContextWindow})
		return ToolLoopResult{Iterations: maxIters, History: hist, InputTokens: lastIn, OutputTokens: lastOut, LastRequestBudget: finalBudget, CalledTools: calledTools, ToolCallCount: toolCallCount}, err
	}
	resp, err := collectStreamFrom(ctx, in.Provider.Name(), rdr, in.OnTextDelta, noticeSink(in))
	rdr.Close()
	tr.ModelResponse(maxIters+1, in.Provider.Name(), resp.Model, resp, err)
	addUsage(resp)
	tokenBudget.AddUsage(resp.Usage, resp.InputTokens, resp.OutputTokens)
	if err != nil {
		providerInput := lastIn
		if resp.InputTokens > 0 {
			providerInput = resp.InputTokens
		}
		providerOutput := lastOut
		if resp.OutputTokens > 0 {
			providerOutput = resp.OutputTokens
		}
		finalBudget := EstimateRequestBudget(RequestBudgetInput{System: in.System, Messages: hist, MaxTokens: maxTokens, ContextWindow: in.ContextWindow})
		return ToolLoopResult{Iterations: maxIters, History: hist, InputTokens: providerInput, OutputTokens: providerOutput, LastRequestBudget: finalBudget, CalledTools: calledTools, ToolCallCount: toolCallCount}, err
	}
	var finalText string
	for _, b := range resp.Blocks {
		if b.Type == llm.BlockText {
			finalText += b.Text
		}
	}
	noteAssembledTurn(in.ConversationID, resp.Blocks, seenToolUse)
	hist = append(hist, llm.Message{Role: llm.RoleAssistant, Blocks: resp.Blocks})
	// The iteration-cap degradation pass is still a reply the caller treats as
	// final; if the provider cut it at the output-token cap, classify it as
	// explicitly incomplete instead of handing back a severed answer as a
	// success.
	if llm.IsLengthTruncation(resp.StopReason) {
		return ToolLoopResult{
				FinalText: finalText, FinalBlocks: resp.Blocks,
				Iterations: maxIters, History: hist,
				InputTokens: resp.InputTokens, OutputTokens: resp.OutputTokens,
				LastRequestBudget: EstimateRequestBudget(RequestBudgetInput{System: in.System, Messages: hist, MaxTokens: maxTokens, ContextWindow: in.ContextWindow}),
				CalledTools:       calledTools, ToolCallCount: toolCallCount,
			}, &llm.Error{
				Class:    llm.ErrOutputTruncated,
				Provider: in.Provider.Name(),
				Err: fmt.Errorf("the iteration-cap final answer was cut off at the output-token limit (stop reason %q) — the text is explicitly incomplete",
					resp.StopReason),
			}
	}
	if llm.IsRefusal(resp.StopReason) {
		return ToolLoopResult{
				FinalText: finalText, FinalBlocks: resp.Blocks,
				Iterations: maxIters, History: hist,
				InputTokens: resp.InputTokens, OutputTokens: resp.OutputTokens,
				LastRequestBudget: EstimateRequestBudget(RequestBudgetInput{System: in.System, Messages: hist, MaxTokens: maxTokens, ContextWindow: in.ContextWindow}),
				CalledTools:       calledTools, ToolCallCount: toolCallCount,
			}, &llm.Error{
				Class:    llm.ErrRefusal,
				Provider: in.Provider.Name(),
				Err:      fmt.Errorf("the iteration-cap final answer was declined by the provider's safety classifier (stop reason %q) — no complete reply was produced", resp.StopReason),
			}
	}
	return ToolLoopResult{
		FinalText: finalText, FinalBlocks: resp.Blocks,
		Iterations: maxIters, History: hist,
		InputTokens: resp.InputTokens, OutputTokens: resp.OutputTokens,
		LastRequestBudget: EstimateRequestBudget(RequestBudgetInput{System: in.System, Messages: hist, MaxTokens: maxTokens, ContextWindow: in.ContextWindow}),
		CalledTools:       calledTools, ToolCallCount: toolCallCount,
	}, nil
}

// noteAssembledTurn scans a freshly collected model turn for the resume-replay
// fingerprint: a tool_use id already emitted earlier in this conversation. A
// well-formed stream never reuses a tool_use id across turns, so a duplicate
// means the turn replays prior content (a fabricated turn well-formed enough to
// pass the framing guard). Each hit is recorded to the shared anomaly log with
// the conversation id and the replayed call. Best-effort; never blocks the loop.
func noteAssembledTurn(conversationID string, blocks []llm.Block, seen map[string]bool) {
	for _, b := range blocks {
		if b.Type != llm.BlockToolUse || b.ToolUseID == "" {
			continue
		}
		if seen[b.ToolUseID] {
			preview := string(b.ToolInput)
			if len(preview) > 200 {
				preview = preview[:200] + "\u2026"
			}
			llm.RecordAnomaly(conversationID, "replayed_tool_use",
				fmt.Sprintf("tool_use id=%s name=%s re-emitted in a later turn (replay fingerprint); input=%s",
					b.ToolUseID, b.ToolName, preview))
			continue
		}
		seen[b.ToolUseID] = true
	}
}

// truncateForError bounds raw model output quoted inside an error message.
func truncateForError(s string) string {
	const max = 400
	if len(s) <= max {
		return s
	}
	return s[:max] + "… (truncated)"
}

// collectStream delegates to llm.CollectStream, which owns the stream->
// ChatResponse aggregation (moved to the llm package so provider adapters
// can reuse it — the codex backend requires streaming). The wrapper adds the
// repetition guard (see repetition.go): every model reply the loop reads goes
// through it, so a runaway reply is stopped while it streams.
func collectStream(ctx context.Context, rdr llm.StreamReader, onText func(string), onNotice func(string)) (llm.ChatResponse, error) {
	return collectStreamFrom(ctx, "", rdr, onText, onNotice)
}

// collectStreamFrom is collectStream for a known serving provider, whose name
// goes into the typed error when the repetition guard stops the reply.
func collectStreamFrom(ctx context.Context, provider string, rdr llm.StreamReader, onText func(string), onNotice func(string)) (llm.ChatResponse, error) {
	return llm.CollectStream(ctx, &guardedStream{StreamReader: rdr, provider: provider}, onText, onNotice)
}

// noticeSink adapts the loop's event sink into the CollectStream notice
// callback, forwarding resilience-engine narration ("openai server busy —
// trying once more") to the client as a display-only loop event.
func noticeSink(in ToolLoopInput) func(string) {
	if in.EventSink == nil {
		return nil
	}
	return func(text string) {
		in.EventSink(LoopEvent{Kind: LoopNotice, Summary: text})
	}
}

// Resolve at the point of use: serving location may change during a call.
func (in ToolLoopInput) flattenToolResults() bool {
	if in.FlattenToolResultsFor != nil {
		return in.FlattenToolResultsFor()
	}
	return in.FlattenToolResults
}

// mergeLengthSeveredPrefix joins a length-severed partial answer with the text
// produced by its tools-disabled continuation, preserving the original prefix
// exactly once: a model that restarts and re-emits the prefix does not
// duplicate it in the merged result.
func mergeLengthSeveredPrefix(prefix, cont string) string {
	if cont == "" {
		return prefix
	}
	trimmed := strings.TrimLeft(cont, " \t\n\r")
	if strings.HasPrefix(trimmed, prefix) {
		return trimmed
	}
	return prefix + cont
}

// perRequestOutputCap selects the output cap for one provider request.
//
// Default first: config.DefaultToolLoopMaxTokensPerTurn. When the serving
// target positively reports the addressed model's supported output cap
// (output-specific metadata only — see llm.ServingRoute.SupportedOutputCap;
// Anthropic models on the native API report 32,000), that cap replaces the
// default: a model whose default thinking alone can consume the whole 8192
// reserve otherwise returns an empty, explicitly length-truncated reply. Only
// metadata for the model this request addresses counts — a target naming a
// different model (a failover backup's metadata against a request re-addressing
// the primary, for example) is stale and ignored, exactly as in
// lengthStopRetryCap. Providers without the metadata keep the default.
//
// Two bounds then apply, in order. An explicit in.MaxTokensPerTurn wins
// outright — the caller's override replaces default and metadata cap alike,
// exactly as it always replaced the default. Last, the small-window clamp:
//
// A cloud-sized output reserve can consume most of a small local context
// before the compact tool catalog and system prompt are sent. The reserve is
// subtracted from the same window the prompt must fit in, so on a 16K local
// model the 8K default leaves too little room and the request fails preflight
// before a single token is sent.
//
// This clamp is deliberately NOT gated on TightContextFallback. That flag also
// switches the catalog to the restricted compact tool set, so reusing it here
// would silently strip a sub-agent's granted tools to fix a budgeting problem.
// Any caller with a resolved window gets the reserve bounded; only the
// tight-context retry changes the catalog.
//
// Large windows are unaffected: a 200K cloud window yields a 50K limit, far
// above the 8K default, so this is a no-op off small local models.
// fallbackWindow bounds the clamp when the current in.ContextWindow is
// unresolved: the loop's per-iteration target resolution can replace a
// caller-resolved window with an unknown one (a managed local route reports
// no window), and losing the clamp would silently revert a small local model
// to the unclamped default — the preflight starvation the clamp exists for.
func perRequestOutputCap(in ToolLoopInput, target llm.ServingRoute, fallbackWindow int) int {
	maxTokens := config.DefaultToolLoopMaxTokensPerTurn
	if supportedCap, known := target.SupportedOutputCap(); known &&
		(target.Model == "" || in.Model == "" || target.Model == in.Model) {
		maxTokens = supportedCap
	}
	if in.MaxTokensPerTurn > 0 {
		maxTokens = in.MaxTokensPerTurn
	}
	window := in.ContextWindow
	if window <= 0 {
		window = fallbackWindow
	}
	if window > 0 {
		localOutputLimit := window / 4
		if localOutputLimit < 1024 {
			localOutputLimit = 1024
		}
		if maxTokens > localOutputLimit {
			maxTokens = localOutputLimit
		}
	}
	return maxTokens
}

// lengthStopRetryCap selects the output cap for the single retry of a length
// stop that produced no text: the failed request's own cap produced nothing, so
// a retry is only justified at a STRICTLY LARGER cap — and a larger cap is
// only justified by positive, output-specific metadata from the ACTUAL
// serving route (resp.Route's MaxOutputTokens, set only by a provider that
// knows the served model's supported output limit). The 8192 default
// per-turn budget alone is NOT evidence that the served model supports more
// output than the failed request asked for, so it is never used as the retry
// candidate; the context window is never used as an output cap either.
// Missing metadata (no route, no positive known MaxOutputTokens) or stale
// metadata (the route names a model the retry request does not address, e.g.
// a failover backup's metadata applied to a retry re-addressing the primary)
// fails closed: 0, no retry. An explicit MaxTokensPerTurn override and the
// context remaining after the truncated request's input both bound the
// candidate — even below 1024 — so the retry never exceeds the caller's cap
// or the window. A candidate that does not exceed the failed cap reports "no
// retry" (caller checks candidate <= failedCap).
func lengthStopRetryCap(in ToolLoopInput, failedCap int, budget RequestBudgetResult, route *llm.ServingRoute) int {
	supportedCap, knownCap := route.SupportedOutputCap()
	if !knownCap {
		// Fail closed: no positive output-specific metadata for the actual
		// serving route means no evidence of a larger supported cap. The
		// default per-turn budget alone and the context window are never
		// output-cap evidence, and degenerate metadata combos report unknown.
		return 0
	}
	if route.Model != "" && in.Model != "" && route.Model != in.Model {
		// The metadata names a model the retry request does not address;
		// it is stale for this retry. Fail closed.
		return 0
	}
	candidate := supportedCap
	if in.MaxTokensPerTurn > 0 && in.MaxTokensPerTurn < candidate {
		// Explicit caller cap wins over the supported model cap.
		candidate = in.MaxTokensPerTurn
	}
	// Bound by the context remaining after the truncated request's input,
	// probed from the ORIGINAL request budget — not in.ContextWindow, which
	// after the failed response holds the route-replaced window and is zero
	// whenever the route does not positively report one (and potentially
	// stale when it does), silently dropping the bound. The failed request
	// was actually budgeted against budget.Limit under the same safety
	// fraction the loop's preflight enforces, so budget.PromptBudget is the
	// safe applicable headroom. The retry re-sends that input — tool schemas
	// are dropped, but their cost is conservatively retained — plus the
	// continuation prompt itself, so the candidate must also leave room for
	// the note's own cost. This bound holds even below 1024 — no floor
	// inflates the candidate past what the caller or the window allows.
	if budget.Limit > 0 {
		inputUsed := budget.EstimatedUsed - budget.OutputReserve
		if remaining := budget.PromptBudget - inputUsed - lengthStopRetryNoteTokens(); remaining < candidate {
			candidate = remaining
		}
	}
	if candidate <= 0 {
		return 0
	}
	return candidate
}

// lengthStopRetryNote is the continuation prompt appended to the single
// tools-disabled retry of an empty length-truncated reply. The retry cap's
// remaining-context bound charges this note's cost (lengthStopRetryCap), so
// the request text and the budgeted cost share this constant: whatever is
// sent is what the cap retains headroom for.
const lengthStopRetryNote = "Your reply hit the output-token limit before any text was produced. Try again and answer directly and concisely. Tools are disabled for this retry."

// lengthStopRetryNoteTokens estimates the continuation prompt's token cost:
// the empty-reply retry re-sends the failed request's input (tools dropped,
// their schema cost conservatively retained) and adds exactly this note, so
// its estimate is the additional prompt cost the retry cap must fit.
func lengthStopRetryNoteTokens() int {
	return estimateMessageTokens(llm.Message{
		Role:   llm.RoleUser,
		Blocks: []llm.Block{{Type: llm.BlockText, Text: lengthStopRetryNote}},
	})
}

// Request text is published only by the live request registry, not by tool
// argument history or a second visible tool-argument event.
func visibleToolArgs(b llm.Block) string {
	if agenttools.IsInputOperation(b.ToolName) {
		return "{}"
	}
	return string(b.ToolInput)
}
func redactInputOperationArgs(m llm.Message) llm.Message {
	for i, b := range m.Blocks {
		if b.Type != llm.BlockToolUse || !agenttools.IsInputOperation(b.ToolName) {
			continue
		}
		m.Blocks = append([]llm.Block(nil), m.Blocks...)
		for j := i; j < len(m.Blocks); j++ {
			if m.Blocks[j].Type == llm.BlockToolUse && agenttools.IsInputOperation(m.Blocks[j].ToolName) {
				m.Blocks[j].ToolInput = json.RawMessage(`{}`)
			}
		}
		break
	}
	return m
}
