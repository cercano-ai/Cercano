// Package recap maintains a short, living, locally-generated summary of the
// work in a conversation. Generation is debounced per-conversation and runs
// off the request path; failures are swallowed so a turn is never blocked.
package recap

import (
	"cercano/source/server/internal/usage"
	"context"
	"errors"
	"fmt"
	"os"
	"strings"
	"sync"
	"sync/atomic"
	"time"

	"cercano/source/server/internal/conversation"
)

// CompleteFunc runs a completion on the configured Compaction task route.
type CompleteFunc func(ctx context.Context, prompt string) (string, error)

// Store is the subset of conversation.Store the generator needs.
type Store interface {
	Get(ctx context.Context, conversationID string) (conversation.Info, error)
	GetTurns(ctx context.Context, conversationID string) ([]conversation.Turn, error)
	UpdateRecap(ctx context.Context, conversationID, recap string) error
	SetGeneratedTitle(ctx context.Context, conversationID, title string) error
}

// auxiliaryInferenceFailure is emitted only after inference returned and the
// persistence observer established that no callback write failed. Successful
// earlier writes (e.g. recap before title inference) are already acknowledged.
type auxiliaryInferenceFailure struct{ err error }

func (e *auxiliaryInferenceFailure) Error() string { return e.err.Error() }
func (e *auxiliaryInferenceFailure) Unwrap() error { return e.err }

func inferenceFailure(ctx context.Context, err error, strict bool) error {
	if strict {
		if writeErr := ownedPersistenceOutcome(ctx); writeErr != nil {
			return errors.Join(err, writeErr)
		}
	}
	return &auxiliaryInferenceFailure{err}
}

const (
	maxRecapChars = 160
	maxTitleChars = 48
	genTimeout    = 30 * time.Second
)

// Generator debounces recap regeneration per conversation.
type Generator struct {
	fenced      atomic.Bool
	rootContext context.Context
	cancelRoot  context.CancelFunc
	closed      bool // guarded by mu
	workers     sync.WaitGroup
	workersDone chan struct{}

	attemptSink usage.AttemptSink // guarded by mu
	store       Store
	complete    CompleteFunc
	debounce    time.Duration
	maxTurns    int

	mu     sync.Mutex
	timers map[string]*time.Timer
}

// New builds a Generator. debounce is the minimum quiet period after the last
// Schedule before generation fires; maxTurns caps how many recent turns feed
// the prompt.
func New(store Store, complete CompleteFunc, debounce time.Duration, maxTurns int) *Generator {
	root, cancel := context.WithCancel(context.Background())
	return &Generator{
		rootContext: root, cancelRoot: cancel, workersDone: make(chan struct{}),
		store:    store,
		complete: complete,
		debounce: debounce,
		maxTurns: maxTurns,
		timers:   make(map[string]*time.Timer),
	}
}

// Schedule requests a (debounced) recap regeneration for the conversation.
// Rapid calls coalesce into a single generation after the quiet period.
func (g *Generator) Schedule(conversationID string) {
	g.mu.Lock()
	defer g.mu.Unlock()
	if g.fenced.Load() || g.closed {
		return
	}
	if t, ok := g.timers[conversationID]; ok {
		t.Reset(g.debounce)
		return
	}
	g.timers[conversationID] = time.AfterFunc(g.debounce, func() {
		g.mu.Lock()
		delete(g.timers, conversationID)
		g.mu.Unlock()
		g.regenerate(conversationID)
	})
}

func (g *Generator) regenerate(conversationID string) {
	parent, release, ok := g.startWork(context.Background())
	if !ok {
		return
	}
	defer release()
	_, _ = g.runRecap(parent, conversationID, false)
}

// runRecap shares the legacy pipeline; owned calls surface failures before any
// dependent title publication. No SQL transaction spans either completion.
// initialReadFailed is set only at the two read sites before inference or
// recap/title writeback. It says nothing about independent persistence outcomes.
func (g *Generator) runRecap(parent context.Context, conversationID string, strict bool) (err error, initialReadFailed bool) {
	return g.run(parent, conversationID, strict, nil)
}
func (g *Generator) run(parent context.Context, conversationID string, strict bool, run *scopedRecap) (err error, initialReadFailed bool) {
	ctx, cancel := context.WithTimeout(g.accountingContext(parent, conversationID), genTimeout)
	defer cancel()

	info, err := g.store.Get(ctx, conversationID)
	if err != nil {
		return err, true
	}
	turns, err := g.store.GetTurns(ctx, conversationID)
	if err != nil {
		return err, true
	}
	if len(turns) == 0 {
		return nil, false
	}
	prompt := buildPrompt(info.Recap, turns, g.maxTurns)

	out, err := g.complete(ctx, prompt)
	if err != nil {
		// Keep prior recap on failure, but log so a persistent silent
		// failure (e.g. Ollama unreachable, model refusing the prompt)
		// can be diagnosed. Debounced retry on next turn.
		fmt.Fprintf(os.Stderr, "[recap] complete failed for %s: %v\n", conversationID, err)
		return inferenceFailure(ctx, err, strict), false
	}
	if strict {
		if err := ownedPersistenceOutcome(ctx); err != nil {
			return err, false
		}
	}
	line := firstLine(out, maxRecapChars)
	if line == "" {
		fmt.Fprintf(os.Stderr, "[recap] complete returned no usable line for %s (raw %d bytes)\n", conversationID, len(out))
		return err, false
	}
	if run == nil {
		err = g.store.UpdateRecap(ctx, conversationID, line)
	} else {
		err = run.save(ctx, func(ctx context.Context) conversation.StorageResult {
			if st, ok := g.store.(interface {
				UpdateRecapResult(context.Context, string, string) conversation.StorageResult
			}); ok {
				return st.UpdateRecapResult(ctx, conversationID, line)
			}
			return conversation.NewStorageResult(conversation.OutcomeUnknown, g.store.UpdateRecap(ctx, conversationID, line))
		})
	}
	if strict {
		if err := errors.Join(err, ownedPersistenceOutcome(ctx)); err != nil {
			return err, false
		}
	}

	// Derive a short session title from the fresh recap (next-tightest rung) —
	// unless the user already named this conversation: the store's
	// title_source guard would decline the write anyway, so the title
	// inference is pure waste. Best-effort: failures leave the existing
	// title untouched. The store guard remains the correctness backstop for
	// a user rename that lands after the run-start Get above.
	if info.TitleSource == "user" {
		if strict {
			return ownedPersistenceOutcome(ctx), false
		}
		return nil, false
	}
	titleOut, err := g.complete(ctx, buildTitlePrompt(line))
	if err != nil {
		return inferenceFailure(ctx, err, strict), false
	}
	if strict {
		if err := ownedPersistenceOutcome(ctx); err != nil {
			return err, false
		}
	}
	title := firstLine(titleOut, maxTitleChars)
	if title == "" {
		return err, false
	}
	if run == nil {
		err = g.store.SetGeneratedTitle(ctx, conversationID, title)
	} else {
		err = run.save(ctx, func(ctx context.Context) conversation.StorageResult {
			if st, ok := g.store.(interface {
				SetGeneratedTitleResult(context.Context, string, string) conversation.StorageResult
			}); ok {
				return st.SetGeneratedTitleResult(ctx, conversationID, title)
			}
			return conversation.NewStorageResult(conversation.OutcomeUnknown, g.store.SetGeneratedTitle(ctx, conversationID, title))
		})
	}
	if strict {
		return errors.Join(err, ownedPersistenceOutcome(ctx)), false
	}
	return nil, false
}

// buildPrompt produces an incremental summarization prompt from the prior
// recap plus the most recent maxTurns turns that carry prose.
//
// Filter first, then slice: tool_use and tool_result turns write full JSON to
// BlocksJSON but leave Content empty (persistTurn concatenates only BlockText
// blocks). A naive "last N turns" pass over a tool-heavy conversation gives
// the model ~9 empty role lines and 3 real ones — the model correctly
// responds with nothing, and the recap generator silently no-ops. Filtering
// to non-empty Content up front keeps the prompt information-dense and lets
// recap survive long stretches of tool-only activity.
func buildPrompt(prior string, turns []conversation.Turn, maxTurns int) string {
	withText := turns[:0:0]
	for _, t := range turns {
		if strings.TrimSpace(t.Content) != "" {
			withText = append(withText, t)
		}
	}
	if maxTurns > 0 && len(withText) > maxTurns {
		withText = withText[len(withText)-maxTurns:]
	}
	var b strings.Builder
	for _, t := range withText {
		c := t.Content
		if len(c) > 500 {
			c = c[:500]
		}
		fmt.Fprintf(&b, "%s: %s\n", t.Role, c)
	}
	priorLine := prior
	if priorLine == "" {
		priorLine = "(none yet)"
	}
	return fmt.Sprintf(
		"You maintain a one-line running summary of a coding session.\n"+
			"Prior summary: %s\n\nRecent activity:\n%s\n"+
			"Write ONE updated line, past tense, at most %d characters, describing "+
			"what the session has accomplished so far. Output ONLY the line, no quotes, no preamble.",
		priorLine, b.String(), maxRecapChars)
}

// buildTitlePrompt turns a one-line recap into a short session title.
func buildTitlePrompt(recap string) string {
	return fmt.Sprintf(
		"Given this one-line summary of a coding session, write a short title "+
			"of 3 to 6 words in Title Case, with no quotes and no trailing "+
			"punctuation.\nSummary: %s\nOutput ONLY the title.",
		recap)
}

// firstLine returns the first non-empty trimmed line, truncated to maxChars
// (with an ellipsis when cut).
func firstLine(s string, maxChars int) string {
	for _, ln := range strings.Split(s, "\n") {
		ln = strings.TrimSpace(ln)
		if ln == "" {
			continue
		}
		r := []rune(ln)
		if len(r) > maxChars {
			return string(r[:maxChars-1]) + "…"
		}
		return ln
	}
	return ""
}

// SetAttemptSink connects independently scheduled work to the shared usage lane.
func (g *Generator) SetAttemptSink(sink usage.AttemptSink) {
	g.mu.Lock()
	g.attemptSink = sink
	g.mu.Unlock()
}
func (g *Generator) accountingContext(ctx context.Context, conversation string) context.Context {
	g.mu.Lock()
	sink := g.attemptSink
	g.mu.Unlock()
	return usage.ForOperation(ctx, sink, "recap", conversation)
}
