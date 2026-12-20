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
}

// FollowUpDenial is the sentinel error a PermissionRequester returns when the
// user declines a tool call but supplies a redirect message ("chat about
// this"). It carries no failure semantics — the tool loop catches it at its
// existing error check, writes Message as the tool_result, and continues the
// turn. Using a sentinel keeps the PermissionRequester signature (and its
// runner/worker mirrors) unchanged.
type FollowUpDenial struct{ Message string }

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

func (p *PendingDecisions) resolve(conversationID, toolUseID, requestID string, proof []byte, d Decision) bool {
	key := decisionKey(conversationID, toolUseID)
	p.mu.Lock()
	defer p.mu.Unlock()
	w := p.waiters[key]
	if w == nil || w.ctx.Err() != nil {
		return false
	}
	// Legacy decisions remain tool-scoped. Pinned exact decisions use an empty proof.
	if requestID != "" && (w.requestID != requestID || subtle.ConstantTimeCompare(w.proof, proof) != 1) {
		return false
	}
	// Resolve is one-shot. Remove the address before delivery so retries cannot
	// overwrite the decision or block after filling the buffered channel.
	delete(p.waiters, key)
	w.ch <- d
	return true
}
