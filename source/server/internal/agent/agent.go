package agent

import (
	"cercano/source/server/internal/llm"
	"context"
	"fmt"
	"os"
	"strings"

	"cercano/source/server/internal/contextmeter"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
	"cercano/source/server/internal/inference"
	"cercano/source/server/pkg/config"
)

// ProgressFunc defines a callback for progress updates.
type ProgressFunc func(message string)

// Coordinator defines the interface for the iterative generation loop.
type Coordinator interface {
	Coordinate(ctx context.Context, instruction, inputCode, workDir, fileName string, progress ProgressFunc) (*Response, error)
}

// AgentOption configures optional Agent dependencies.
type AgentOption func(*Agent)

// WithConversationStore attaches a ConversationStore for multi-turn history.
func WithConversationStore(cs *ConversationStore) AgentOption {
	return func(a *Agent) {
		a.conversation = cs
	}
}

// WithPersistentStore attaches a SQLite-backed persistent conversation store.
// When set, the agent dual-writes every turn (in-memory for fast history
// during the active session, persistent for cross-restart /history & /resume).
// If nil, persistence is silently skipped.
func WithPersistentStore(ps conversation.Store) AgentOption {
	return func(a *Agent) {
		a.persistent = ps
	}
}

// WithContextMeter attaches a per-conversation token-usage registry. When set,
// the agent updates each conversation's counter on every turn (using upstream
// token counts when available, falling back to tokenizer-based estimates).
// The GetContextUsage RPC reads from this registry. If nil, the CLI status
// bar shows zeros.
func WithContextMeter(reg *contextmeter.Registry, modelForMax string) AgentOption {
	return func(a *Agent) {
		a.meter = reg
		a.meterModel = modelForMax
	}
}

// ContextLoader is the interface for loading project context. Implementations
// look up .cercano/context.md (or equivalent) under a project directory.
// Kept narrow so the agent doesn't pull the full internal/context package
// surface (and so we can stub it in tests).
type ContextLoader interface {
	PrependContext(projectDir, prompt string) string
}

// WithContextLoader attaches a project-context loader. When the request
// carries a work_dir, the agent prepends the project's .cercano/context.md
// to the prompt so the model has project awareness on every turn.
func WithContextLoader(l ContextLoader) AgentOption {
	return func(a *Agent) { a.contextLoader = l }
}

// Agent is the top-level orchestrator for AI requests.
type Agent struct {
	router       Router
	coordinator  Coordinator
	conversation *ConversationStore
	persistent   conversation.Store
	meter        *contextmeter.Registry
	// contextWindow resolves a model's provider-published context capacity for
	// the meter denominator. nil keeps the conventional per-family window.
	contextWindow     func(model string) (int, bool)
	meterModel        string // active local model name, used as Max() baseline
	contextLoader     ContextLoader
	ownedScheduling   *OwnedScheduling
	recap             RecapScheduler
	compaction        CompactionScheduler
	engine            *dispatch.Engine
	managedCandidates func() inference.Tiers
}

// RecapScheduler requests a (debounced) recap regeneration for a conversation.
// Implemented by *recap.Generator; kept as an interface so agent doesn't import
// the recap package.
type RecapScheduler interface {
	Schedule(conversationID string)
}

// WithRecapScheduler attaches the living-recap generator. After each persisted
// assistant turn the agent calls Schedule to refresh the conversation recap.
func WithRecapScheduler(rs RecapScheduler) AgentOption {
	return func(a *Agent) { a.recap = rs }
}

// ScheduleRecap requests a debounced recap regeneration for a conversation.
// Nil-safe — a no-op when no scheduler is attached. Exported so callers that
// persist turns outside the agent (e.g. the tool-loop streaming path on the
// server) can refresh the recap too.
func (a *Agent) ScheduleRecap(conversationID string) {
	if a.recap != nil {
		a.recap.Schedule(conversationID)
	}
}

// CompactionScheduler requests background context compaction for a conversation
// and can run it synchronously. Implemented by *compactiongen.Generator; an
// interface so agent doesn't import the generator package.
type CompactionScheduler interface {
	Schedule(conversationID string)
	CompactNow(ctx context.Context, conversationID string) error
	IsCompacting(conversationID string) bool
}

// WithCompactionScheduler attaches the background compaction generator.
func WithCompactionScheduler(cs CompactionScheduler) AgentOption {
	return func(a *Agent) { a.compaction = cs }
}


// SetDispatchEngine wires the unified dispatch engine used for co-processor
// (one-shot) work. Must be set before any Coproc request is processed.
func (a *Agent) SetDispatchEngine(e *dispatch.Engine) { a.engine = e }

// ScheduleCompaction requests a debounced compaction pass. Nil-safe.
func (a *Agent) ScheduleCompaction(conversationID string) {
	if a.compaction != nil {
		a.compaction.Schedule(conversationID)
	}
}

// CompactNow runs a synchronous compaction pass. Nil-safe (returns nil).
func (a *Agent) CompactNow(ctx context.Context, conversationID string) error {
	if a.compaction != nil {
		return a.compaction.CompactNow(ctx, conversationID)
	}
	return nil
}

// IsCompacting reports whether compaction work is underway for the
// conversation — a pass running now, or one scheduled and pending its
// debounce. Nil-safe. The pending case counts so a multi-pass backlog reads as
// continuously compacting across the gaps between its passes.
func (a *Agent) IsCompacting(conversationID string) bool {
	if a.compaction != nil {
		return a.compaction.IsCompacting(conversationID)
	}
	return false
}

// NewAgent creates a new Agent orchestrator.
func NewAgent(r Router, c Coordinator, opts ...AgentOption) *Agent {
	a := &Agent{
		router:      r,
		coordinator: c,
	}
	for _, opt := range opts {
		opt(a)
	}
	return a
}

// loadHistory loads conversation history and returns (augmented, original).
// If no store is configured or no history exists, augmented == original.
func (a *Agent) loadHistory(ctx context.Context, req *Request) (augmented, original string) {
	original = req.Input
	augmented = original

	// Prepend project context (.cercano/context.md under req.WorkDir) so the
	// model has project awareness on every turn. Done before history so the
	// history reflects what the model was actually asked.
	if a.contextLoader != nil && req.WorkDir != "" {
		augmented = a.contextLoader.PrependContext(req.WorkDir, augmented)
	}

	if a.conversation == nil || req.ConversationID == "" {
		return
	}

	history, err := a.conversation.LoadHistory(ctx, req.ConversationID)
	if err != nil || history == "" {
		return
	}

	augmented = history + "\n" + augmented
	return
}

type turnWriteFenceKey struct{}

// WithTurnWriteFence gates a turn's history saves. The input is saved before the
// provider runs and the reply after it returns; begin admits each save until
// done is called, or refuses it once the turn is superseded.
func WithTurnWriteFence(ctx context.Context, begin func() (done func(), ok bool)) context.Context {
	return context.WithValue(ctx, turnWriteFenceKey{}, begin)
}

// conversationTurn is one request's place in its conversation history.
type conversationTurn struct {
	conversationID string
	original       string // the user's bare text, which is what gets stored
	augmented      string // the full prompt: project context, history, and input
	remembered     bool   // the input reached the in-memory store
	persistReply   bool   // input handling left the persistent store usable
}

// beginWrite admits one history save, or refuses it for a superseded turn.
func beginWrite(ctx context.Context) (done func(), ok bool) {
	if fence, _ := ctx.Value(turnWriteFenceKey{}).(func() (func(), bool)); fence != nil {
		return fence()
	}
	return func() {}, true
}

// beginConversationTurn loads history, then stores the user's input. It must
// run before any provider call, so canceling or replacing the turn, or a
// provider failure, cannot lose the question. History is read first so the
// prompt does not repeat the input.
func (a *Agent) beginConversationTurn(ctx context.Context, req *Request) *conversationTurn {
	turn := &conversationTurn{conversationID: req.ConversationID}
	turn.augmented, turn.original = a.loadHistory(ctx, req)
	if turn.conversationID == "" {
		return turn
	}
	done, ok := beginWrite(ctx)
	if !ok {
		return turn // A newer turn owns the conversation.
	}
	defer done()
	if a.conversation != nil {
		turn.remembered = a.conversation.appendMessage(ctx, turn.conversationID, "user", turn.original) == nil
	}
	if a.persistent == nil {
		return turn
	}
	// EnsureConversation uses an empty project here, as this path always has.
	if err := conversation.ForegroundEnsure(ctx, a.persistent, turn.conversationID, "", ""); err != nil {
		fmt.Fprintf(os.Stderr, "[persistent-store] EnsureConversation(%s) failed: %v\n", turn.conversationID, err)
		if conversation.ForegroundAccount(ctx) != nil || a.reportOwnedFailure(ctx, err) {
			return turn
		}
	}
	if err := conversation.ForegroundAppend(ctx, a.persistent, conversation.Turn{
		ConversationID: turn.conversationID,
		Role:           "user",
		Content:        turn.original,
	}, false); err != nil {
		fmt.Fprintf(os.Stderr, "[persistent-store] Append(user, %s) failed: %v\n", turn.conversationID, err)
		if conversation.ForegroundAccount(ctx) != nil || a.reportOwnedFailure(ctx, err) {
			return turn
		}
	}
	turn.persistReply = true
	return turn
}

// finishConversationTurn stores the compacted reply in both the in-memory and
// persistent stores, updates the context meter, and schedules recap and
// compaction. A superseded turn stores nothing more.
func (a *Agent) finishConversationTurn(ctx context.Context, turn *conversationTurn, resp *Response) {
	conversationID := turn.conversationID
	if conversationID == "" {
		return
	}
	done, ok := beginWrite(ctx)
	if !ok {
		return // A newer turn owns the conversation.
	}
	defer done()
	compacted := CompactResponse(resp)
	if turn.remembered {
		_ = a.conversation.appendMessage(ctx, conversationID, "assistant", compacted)
	}
	// Context meter — SNAPSHOT semantics, not cumulative. After each turn,
	// the meter reflects the size of the most recently sent prompt + the
	// response that came back. That's the "context window fill" indicator
	// the CLI status bar is meant to show. Reset first so multi-turn growth
	// reflects actual conversation size, not lifetime spend.
	if a.meter != nil {
		c := a.meter.Get(conversationID, a.meterModel)
		c.Reset()
		if turn.augmented != "" {
			c.Add(turn.augmented)
		} else {
			// Coordinator path may not pass an augmented prompt; fall back to the
			// user's text + Ollama-reported input tokens if available.
			if resp.InputTokens > 0 {
				c.AddCount(resp.InputTokens)
			} else {
				c.Add(turn.original)
			}
		}
		if resp.OutputTokens > 0 {
			c.AddCount(resp.OutputTokens)
		} else {
			c.Add(compacted)
		}
	}

	if !turn.persistReply {
		return
	}
	// The provider reports input tokens only now, after the user row was saved,
	// so the reply row carries both counts.
	if err := conversation.ForegroundAppend(ctx, a.persistent, conversation.Turn{
		ConversationID: conversationID,
		Role:           "assistant",
		Content:        compacted,
		TokensIn:       resp.InputTokens,
		TokensOut:      resp.OutputTokens,
	}, false); err != nil {
		fmt.Fprintf(os.Stderr, "[persistent-store] Append(assistant, %s) failed: %v\n", conversationID, err)
		if conversation.ForegroundAccount(ctx) != nil || a.reportOwnedFailure(ctx, err) {
			return
		}
	}
	if err := a.ScheduleRecapContext(ctx, conversationID); err != nil {
		if conversation.ForegroundAccount(ctx) == nil {
			a.reportOwnedFailure(ctx, err)
		}
		return
	}
	if err := a.ScheduleCompactionContext(ctx, conversationID); err != nil {
		if conversation.ForegroundAccount(ctx) == nil {
			a.reportOwnedFailure(ctx, err)
		}
	}
}

// ResumeConversation loads persisted turns for the given conversation id and
// hydrates them into the in-memory session store, so that the next call to
// loadHistory sees full context. Returns the persisted turns so the caller
// (CLI) can render them in the scrollback. Also rebuilds the conversation's
// context-meter counter from the persisted token totals (or tokenizer
// estimates) so the CLI's status bar shows accurate accumulated usage right
// after resume. If no persistent store is configured the returned slice is
// empty.
func (a *Agent) ResumeConversation(ctx context.Context, conversationID string) ([]conversation.Turn, error) {
	if a.persistent == nil {
		return nil, nil
	}
	turns, err := a.persistent.GetTurns(ctx, conversationID)
	if err != nil {
		return nil, err
	}
	// Rebuild the meter so the CLI sees accurate context-window usage
	// immediately after /resume.
	if a.meter != nil {
		a.meter.Drop(conversationID)
		c := a.meter.Get(conversationID, a.meterModel)
		for i, t := range turns {
			if t.Role == "assistant" {
				c.AddCount(t.TokensIn)
			}
			switch {
			case t.Role == "user" && t.TokensIn > 0: // rows saved with their reply
				c.AddCount(t.TokensIn)
			case t.Role == "user" && i+1 < len(turns) && turns[i+1].Role == "assistant" && turns[i+1].TokensIn > 0:
				// The reply's input count already includes this message.
			case t.Role == "assistant" && t.TokensOut > 0:
				c.AddCount(t.TokensOut)
			default:
				c.Add(t.Content)
			}
		}
	}
	if a.conversation == nil {
		return turns, nil
	}
	// Rehydrate the in-memory store: every question, answered or not, and the
	// first reply to each.
	awaitingReply := false
	for _, t := range turns {
		switch t.Role {
		case "user":
			awaitingReply = t.Content != ""
			if awaitingReply {
				_ = a.conversation.appendMessage(ctx, conversationID, "user", t.Content)
			}
		case "assistant":
			if awaitingReply {
				_ = a.conversation.appendMessage(ctx, conversationID, "assistant", t.Content)
				awaitingReply = false
			}
		}
	}
	return turns, nil
}

// PersistentStore returns the configured persistent conversation store, or
// nil if none was attached. The new tool-loop path in the server reaches
// through here to dual-write turns the same way the agent does.
func (a *Agent) PersistentStore() conversation.Store {
	if a == nil {
		return nil
	}
	return a.persistent
}

// SetContextWindowResolver installs an optional resolver for a model's
// provider-published context capacity, used as the meter's denominator. It is
// a function rather than a direct dependency so this package stays free of
// config/catalog imports.
//
// Nil, or an ok=false answer, keeps the conventional per-family window — the
// behavior before provider metadata existed.
func (a *Agent) SetContextWindowResolver(fn func(model string) (int, bool)) {
	if a == nil {
		return
	}
	a.contextWindow = fn
}

// contextWindowFor picks the meter denominator: provider-published capacity
// when known, otherwise the conventional per-family value.
func (a *Agent) contextWindowFor(model string) int {
	if a.contextWindow != nil {
		if window, ok := a.contextWindow(model); ok && window > 0 {
			return window
		}
	}
	return contextmeter.ModelMax(model)
}

// RecordContextUsage snapshots a conversation's context-window meter from
// provider-reported token usage, measured against the given model's window
// (typically the cloud model that served the turn). Snapshot semantics:
// reset then set used = inputTokens + outputTokens. No-op when no meter is
// configured or inputTokens <= 0 (a provider that reports no usage must not
// clobber a prior good reading).
func (a *Agent) RecordContextUsage(convID, model string, inputTokens, outputTokens int) {
	if a == nil || a.meter == nil || convID == "" || inputTokens <= 0 {
		return
	}
	c := a.meter.Get(convID, model)
	c.SetMax(a.contextWindowFor(model))
	c.Reset()
	c.AddCount(inputTokens + outputTokens)
}

// GetContextUsage reports the current token usage for a conversation. Used
// is the cumulative tokens spent, max is the model's conventional context
// window. Both zero if no meter is configured or the conversation has no
// turns yet.
func (a *Agent) GetContextUsage(ctx context.Context, conversationID string) (used, max int) {
	if a == nil || a.meter == nil || conversationID == "" {
		return 0, 0
	}
	c := a.meter.Get(conversationID, a.meterModel)
	return c.Used(), c.Max()
}

// ListConversations returns persisted conversation summaries (project filter
// + limit). Empty slice if no persistent store is configured.
func (a *Agent) ListConversations(ctx context.Context, projectDir string, limit int) ([]conversation.Info, error) {
	if a.persistent == nil {
		return nil, nil
	}
	return a.persistent.List(ctx, projectDir, limit)
}

// GetConversation returns a single conversation's Info, including its recap.
func (a *Agent) GetConversation(ctx context.Context, conversationID string) (conversation.Info, error) {
	if a.persistent == nil {
		return conversation.Info{}, fmt.Errorf("no persistent store configured")
	}
	return a.persistent.Get(ctx, conversationID)
}

// DeleteConversation removes a conversation and its turns from the persistent
// store. The in-memory session store is not touched (it'll garbage-collect
// when the agent restarts).
func (a *Agent) DeleteConversation(ctx context.Context, conversationID string) error {
	if a.persistent == nil {
		return nil
	}
	return a.persistent.Delete(ctx, conversationID)
}

// RenameConversation sets a custom title for a persisted conversation. A
// user-chosen title overrides the auto-derived one and is never overwritten
// by subsequent turn appends.
func (a *Agent) RenameConversation(ctx context.Context, conversationID, title string) error {
	if a.persistent == nil {
		return nil
	}
	return a.persistent.Rename(ctx, conversationID, title)
}

// ProcessRequest orchestrates the flow: Route -> Classify -> Execute Strategy.
func (a *Agent) ProcessRequest(ctx context.Context, req *Request) (*Response, error) {
	if req.Coproc || req.RoutingTask != "" {
		return a.processOneShot(ctx, req)
	}

	ctx, provider, intent, managed, err := a.selectManaged(ctx, req)
	if err != nil {
		return nil, err
	}
	// Load history and store the input before anything can call a provider.
	turn := a.beginConversationTurn(ctx, req)

	// Direct local bypass — skip SmartRouter for co-processor tools
	if req.DirectOpen {
		fmt.Println("Agent: DirectOpen — bypassing SmartRouter, using local provider.")
		local := provider
		if !managed {
			local = a.router.Tiers().Open
		}
		augReq := &Request{Input: turn.augmented, DirectOpen: true, ModelOverride: req.ModelOverride}
		res, err := local.Process(ctx, augReq)
		if err != nil {
			return nil, err
		}
		modelName := local.Name()
		if req.ModelOverride != "" {
			modelName = req.ModelOverride
		}
		res.RoutingMetadata = RoutingMetadata{ModelName: modelName, Confidence: 1.0}
		a.finishConversationTurn(ctx, turn, res)
		return res, nil
	}

	// 1. Classify Intent (uses original input — no history pollution)
	if !managed {
		intent, err = a.router.ClassifyIntent(req)
		if err != nil {
			return nil, fmt.Errorf("failed to classify intent: %w", err)
		}
	}

	// 2. Select Provider
	if !managed {
		provider, err = a.router.SelectProvider(req, intent)
		if err != nil {
			return nil, fmt.Errorf("failed to select provider: %w", err)
		}
	}

	// Explicit override: If user says "use cloud", force CloudModel
	if !managed && strings.Contains(strings.ToLower(req.Input), "use cloud") {
		fmt.Println("Agent: Explicit 'use cloud' detected. Overriding routing to CloudModel.")
		if cloud := a.router.Tiers().Cloud; cloud != nil {
			provider = cloud
		}
	}

	// 3. Execute Strategy (uses augmented input so LLM can resolve references)
	if intent == IntentCoding && req.WorkDir != "" && req.FileName != "" {
		targetFile := req.FileName
		// If user asks for unit tests specifically, ensure we are targeting a _test.go file
		lowerInput := strings.ToLower(req.Input)
		if (strings.Contains(lowerInput, "unit test") || strings.Contains(lowerInput, "unit tests")) && !strings.HasSuffix(targetFile, "_test.go") {
			targetFile = strings.TrimSuffix(targetFile, ".go") + "_test.go"
			fmt.Printf("Agent: Adjusting target filename for unit test generation: %s\n", targetFile)
		}

		fmt.Printf("Agent: Detected Coding intent. Executing Coordinator Loop in %s for %s...\n", req.WorkDir, targetFile)
		res, err := a.coordinator.Coordinate(ctx, turn.augmented, "", req.WorkDir, targetFile, nil)
		if err != nil {
			return nil, fmt.Errorf("agentic loop failed: %w", err)
		}
		res.RoutingMetadata = RoutingMetadata{
			ModelName:  provider.Name(),
			Confidence: 1.0,
		}
		a.finishConversationTurn(ctx, turn, res)
		return res, nil
	}

	fmt.Printf("Agent: Executing direct call with provider: %s\n", provider.Name())
	// Use augmented input for the provider call
	augReq := &Request{
		Input:          turn.augmented,
		WorkDir:        req.WorkDir,
		FileName:       req.FileName,
		ConversationID: req.ConversationID,
	}
	res, err := provider.Process(ctx, augReq)
	if err != nil {
		// If the failing provider isn't the local one, degrade to local and
		// surface a notice. NEVER silently mock; the user always knows.
		if newRes, ok := a.degradeIfCloudFailure(ctx, provider, augReq, err, nil); ok {
			res = newRes
			err = nil
			provider = a.router.Tiers().Open
		}
	}
	if err != nil {
		return nil, err
	}

	if len(res.FileChanges) > 0 {
		fmt.Printf("Agent: WARNING - Provider %s returned %d file changes for non-coordinator request. Clearing them.\n", provider.Name(), len(res.FileChanges))
		res.FileChanges = nil
	}

	res.RoutingMetadata = RoutingMetadata{
		ModelName:  provider.Name(),
		Confidence: 1.0,
	}
	a.finishConversationTurn(ctx, turn, res)
	return res, nil
}

// processOneShot serves classified one-shot requests and translates the legacy
// Coproc wire flag to ordinary Default dispatch without a separate routing policy.
func (a *Agent) processOneShot(ctx context.Context, req *Request) (*Response, error) {
	turn := a.beginConversationTurn(ctx, req)
	if a.engine == nil {
		return nil, fmt.Errorf("co-processor dispatch engine not configured")
	}
	task := config.Task(req.RoutingTask)
	if task == "" {
		task = config.TaskDispatch
	}
	res, err := a.engine.Dispatch(ctx, dispatch.Spec{
		DisableThinking: req.DisableThinking,
		Mode:            dispatch.OneShot,
		Role:            dispatch.RoleCoproc,
		Prompt:          turn.augmented,
		ModelOverride:   req.ModelOverride,
		Source:          "oneshot",
		RoutingTask:     task,
		ConversationID:  req.ConversationID,
		// WantsProjectContext intentionally false: loadHistory already prepended context.
	})
	if err != nil {
		return nil, err
	}
	out := &Response{
		Output:          res.Text,
		InputTokens:     res.InputTokens,
		OutputTokens:    res.OutputTokens,
		RoutingMetadata: RoutingMetadata{ModelName: res.Model, Confidence: 1.0, IsCloud: res.IsCloud},
		Notice:          res.Notice,
	}
	a.finishConversationTurn(ctx, turn, out)
	return out, nil
}

// ProcessRequestStream orchestrates the flow with progress updates.
// tokenProgress delivers incremental LLM tokens for chat-path streaming.
func (a *Agent) ProcessRequestStream(ctx context.Context, req *Request, progress ProgressFunc, tokenProgress TokenFunc) (*Response, error) {
	if progress == nil {
		progress = func(string) {}
	}

	ctx, provider, intent, managed, err := a.selectManaged(ctx, req)
	if err != nil {
		return nil, err
	}
	// Load history and store the input before anything can call a provider.
	turn := a.beginConversationTurn(ctx, req)

	// 1. Classify Intent (uses original input — no history pollution)
	if !managed {
		intent, err = a.router.ClassifyIntent(req)
		if err != nil {
			return nil, fmt.Errorf("failed to classify intent: %w", err)
		}
	}
	progress(fmt.Sprintf("Classifying Intent... %s", intent))

	// 2. Select Provider
	if !managed {
		provider, err = a.router.SelectProvider(req, intent)
		if err != nil {
			return nil, fmt.Errorf("failed to select provider: %w", err)
		}
	}
	progress(fmt.Sprintf("Selecting Provider... %s", provider.Name()))

	// Explicit override: If user says "use cloud", force CloudModel
	if !managed && strings.Contains(strings.ToLower(req.Input), "use cloud") {
		fmt.Println("Agent: Explicit 'use cloud' detected. Overriding routing to CloudModel.")
		if cloud := a.router.Tiers().Cloud; cloud != nil {
			provider = cloud
			progress("Selecting Provider... CloudModel (Override)")
		}
	}

	// Announce the chosen route so the client can show a live engine badge.
	if req.OnRoute != nil {
		cloudP := a.router.Tiers().Cloud
		req.OnRoute(provider.Name(), cloudP != nil && provider == cloudP)
	}

	// 3. Execute Strategy (uses augmented input so LLM can resolve references)
	if intent == IntentCoding && req.WorkDir != "" && req.FileName != "" {
		targetFile := req.FileName

		// Streaming path: use CoordinateStream when available.
		if sc, ok := a.coordinator.(StreamableCoordinator); ok {
			fmt.Printf("Agent: Detected Coding intent (streaming). Executing CoordinateStream in %s for %s...\n", req.WorkDir, targetFile)
			progress(fmt.Sprintf("Generating and Validating Code (%s)...", provider.Name()))

			events, finalize, err := sc.CoordinateStream(ctx, turn.augmented, "", req.WorkDir, targetFile)
			if err != nil {
				return nil, fmt.Errorf("agentic loop setup failed: %w", err)
			}

			for event, runErr := range events {
				if runErr != nil {
					return nil, fmt.Errorf("agentic loop error: %w", runErr)
				}
				if msg := MapEventToProgress(event); msg != "" {
					progress(msg)
				}
			}

			res, err := finalize()
			if err != nil {
				return nil, fmt.Errorf("agentic loop finalize failed: %w", err)
			}
			res.RoutingMetadata = RoutingMetadata{
				ModelName:  provider.Name(),
				Confidence: 1.0,
				Escalated:  res.RoutingMetadata.Escalated,
			}
			a.finishConversationTurn(ctx, turn, res)
			return res, nil
		}

		// Fallback: non-streamable coordinator.
		fmt.Printf("Agent: Detected Coding intent. Executing Coordinator Loop in %s for %s...\n", req.WorkDir, req.FileName)
		progress(fmt.Sprintf("Generating and Validating Code (%s)...", provider.Name()))
		res, err := a.coordinator.Coordinate(ctx, turn.augmented, "", req.WorkDir, req.FileName, progress)
		if err != nil {
			return nil, fmt.Errorf("agentic loop failed: %w", err)
		}
		res.RoutingMetadata = RoutingMetadata{
			ModelName:  provider.Name(),
			Confidence: 1.0,
			Escalated:  res.RoutingMetadata.Escalated,
		}
		a.finishConversationTurn(ctx, turn, res)
		return res, nil
	}

	progress(fmt.Sprintf("Generating Response (%s)...", provider.Name()))
	fmt.Printf("Agent: Executing direct call with provider: %s\n", provider.Name())
	// Use augmented input for the provider call
	augReq := &Request{
		Input:          turn.augmented,
		WorkDir:        req.WorkDir,
		FileName:       req.FileName,
		ConversationID: req.ConversationID,
	}

	var res *Response
	if sp, ok := provider.(StreamingTurnRunner); ok && tokenProgress != nil {
		res, err = sp.ProcessStream(ctx, augReq, tokenProgress)
	} else {
		res, err = provider.Process(ctx, augReq)
	}
	if err != nil {
		if newRes, ok := a.degradeIfCloudFailure(ctx, provider, augReq, err, progress); ok {
			res = newRes
			err = nil
			provider = a.router.Tiers().Open
		}
	}
	if err != nil {
		return nil, err
	}

	if len(res.FileChanges) > 0 {
		fmt.Printf("Agent: WARNING - Provider %s returned %d file changes for non-coordinator request. Clearing them.\n", provider.Name(), len(res.FileChanges))
		res.FileChanges = nil
	}

	res.RoutingMetadata = RoutingMetadata{
		ModelName:  provider.Name(),
		Confidence: 1.0,
	}
	progress(fmt.Sprintf("Generating Response (%s)... Done.", provider.Name()))
	a.finishConversationTurn(ctx, turn, res)
	return res, nil
}

// RecordContextUsageForRoute uses the actual attempt's evidence, never a
// model-only lookup that could resolve the same ID on another endpoint.
func (a *Agent) RecordContextUsageForRoute(convID, model string, inputTokens, outputTokens int, route *llm.ServingRoute) {
	if route == nil {
		a.RecordContextUsage(convID, model, inputTokens, outputTokens)
		return
	}
	if a == nil || a.meter == nil || convID == "" || inputTokens <= 0 {
		return
	}
	if route.Model != "" {
		model = route.Model
	}
	window := contextmeter.ModelWindowFor("").Tokens
	if route.ContextWindowKnown && route.ContextWindow > 0 {
		window = route.ContextWindow
	}
	c := a.meter.Get(convID, model)
	c.SetMax(window)
	c.Reset()
	c.AddCount(inputTokens + outputTokens)
}
