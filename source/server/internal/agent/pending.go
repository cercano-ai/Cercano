package agent

import (
	"bytes"
	"context"
	"crypto/subtle"
	"fmt"
	"sync"
)

type Decision struct {
	Allow   bool
	Persist bool
	// Message, when set on a denial (Allow=false), is the user's "chat about
	// this" redirect. The tool loop records it as the tool_result and CONTINUES
	// the turn instead of ending it, so the model responds to the redirect in
	// the same stream rather than on a fresh turn.
	Message string
	// Handled, with Allow=false and Message, says the user had the request
	// fulfilled another way, so Message is an outcome rather than a refusal.
	Handled bool
}

// FollowUpDenial is the sentinel error a PermissionRequester returns when the
// user declines a tool call but supplies a redirect message ("chat about
// this"). It carries no failure semantics — the tool loop catches it at its
// existing error check, writes Message as the tool_result, and continues the
// turn. Using a sentinel keeps the PermissionRequester signature (and its
// runner/worker mirrors) unchanged.
type FollowUpDenial struct {
	Message string
	Handled bool // see Decision.Handled
}

func (e *FollowUpDenial) Error() string { return "user declined with follow-up message" }

type decisionWaiter struct {
	ctx       context.Context
	requestID string
	proof     []byte
	ch        chan Decision
}

// PendingDecisions is the permission barrier. It is keyed per conversation:
// a waiter registers under (conversationID, toolUseID) and only a Resolve
// carrying the SAME pair delivers the decision. This keeps two live
// conversations isolated even when their tool-use IDs collide (possible with
// local models that synthesize sequential ids).
type PendingDecisions struct {
	mu      sync.Mutex
	waiters map[string]*decisionWaiter
}

func NewPendingDecisions() *PendingDecisions {
	return &PendingDecisions{waiters: make(map[string]*decisionWaiter)}
}

// decisionKey namespaces a tool-use ID by its conversation. The NUL separator
// is unambiguous — neither a conversation ID nor a tool-use ID contains it.
func decisionKey(conversationID, toolUseID string) string {
	return conversationID + "\x00" + toolUseID
}

// Wait blocks until Resolve posts a decision for (conversationID, toolUseID)
// or ctx is cancelled.
func (p *PendingDecisions) Wait(ctx context.Context, conversationID, toolUseID string) (Decision, error) {
	return p.WaitWithNotify(ctx, conversationID, toolUseID, nil)
}

// WaitWithNotify registers the barrier before publishing its prompt. An
// immediate reply (including one from an attaching client) cannot be lost in
// the gap between notification and waiter registration.
func (p *PendingDecisions) WaitWithNotify(ctx context.Context, conversationID, toolUseID string, notify func() error) (Decision, error) {
	return p.WaitPrompt(ctx, conversationID, toolUseID, "", nil, notify)
}

// WaitPrompt binds the request ID and optional proof to this particular registration before notify.
func (p *PendingDecisions) WaitPrompt(ctx context.Context, conversationID, toolUseID, requestID string, proof []byte, notify func() error) (Decision, error) {
	if err := ctx.Err(); err != nil {
		return Decision{}, err
	}
	key := decisionKey(conversationID, toolUseID)
	w := &decisionWaiter{ctx: ctx, requestID: requestID, proof: bytes.Clone(proof), ch: make(chan Decision, 1)}
	p.mu.Lock()
	if _, exists := p.waiters[key]; exists {
		p.mu.Unlock()
		return Decision{}, fmt.Errorf("approval already pending for this tool call")
	}
	p.waiters[key] = w
	p.mu.Unlock()
	defer func() {
		p.mu.Lock()
		if p.waiters[key] == w {
			delete(p.waiters, key)
		}
		p.mu.Unlock()
	}()
	if notify != nil {
		if err := notify(); err != nil {
			return Decision{}, err
		}
	}
	select {
	case d := <-w.ch:
		if err := ctx.Err(); err != nil {
			return Decision{}, err
		}
		return d, nil
	case <-ctx.Done():
		return Decision{}, ctx.Err()
	}
}

// Resolve delivers a decision to the waiter registered under
// (conversationID, toolUseID). Returns false when no such waiter exists.
func (p *PendingDecisions) Resolve(conversationID, toolUseID string, d Decision) bool {
	return p.resolve(conversationID, toolUseID, "", nil, d)
}

// ResolvePrompt never falls back to tool-only matching.
func (p *PendingDecisions) ResolvePrompt(conversationID, toolUseID, requestID string, proof []byte, allow bool) bool {
	return requestID != "" && p.resolve(conversationID, toolUseID, requestID, proof, Decision{Allow: allow})
}

// ClaimPrompt consumes the exact prompt without answering it yet. From then on
// every other decision for it fails, while its waiter keeps waiting until the
// caller invokes deliver once. ok is false when the prompt is not pending.
func (p *PendingDecisions) ClaimPrompt(conversationID, toolUseID, requestID string, proof []byte) (deliver func(Decision), ok bool) {
	if requestID == "" {
		return nil, false
	}
	w := p.take(conversationID, toolUseID, requestID, proof)
	if w == nil {
		return nil, false
	}
	var once sync.Once
	return func(d Decision) { once.Do(func() { w.ch <- d }) }, true
}

func (p *PendingDecisions) resolve(conversationID, toolUseID, requestID string, proof []byte, d Decision) bool {
	w := p.take(conversationID, toolUseID, requestID, proof)
	if w == nil {
		return false
	}
	w.ch <- d
	return true
}

// take removes and returns the matching live waiter, or nil. Removal makes a
// decision one-shot: retries can neither overwrite it nor block on the
// buffered channel.
func (p *PendingDecisions) take(conversationID, toolUseID, requestID string, proof []byte) *decisionWaiter {
	key := decisionKey(conversationID, toolUseID)
	p.mu.Lock()
	defer p.mu.Unlock()
	w := p.waiters[key]
	if w == nil || w.ctx.Err() != nil {
		return nil
	}
	// Legacy decisions remain tool-scoped. Pinned exact decisions use an empty proof.
	if requestID != "" && (w.requestID != requestID || subtle.ConstantTimeCompare(w.proof, proof) != 1) {
		return nil
	}
	delete(p.waiters, key)
	return w
}
