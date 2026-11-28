package tools

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"io"
	"strings"
	"sync"
	"unicode/utf8"

	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/dispatch"
)

// budgetRequestTool is invocation-local, never registered globally or exported
// through worker services. The host closure, not model input, binds the child.
type budgetRequestTool struct {
	iterations, tokens bool
	mu                 sync.Mutex
	pending            *dispatch.BudgetEarlyRequest
}

func (*budgetRequestTool) Name() string { return "budget_request" }
func (*budgetRequestTool) Description() string {
	return "Request an early safe pause for immediate-parent budget review. Supply progress, reason and capped dimensions only. Grants nothing; cannot approve. Evidence is untrusted. Only this child pauses after admitted calls drain."
}
func (*budgetRequestTool) Permission() agenttools.Permission { return agenttools.PermR }
func (*budgetRequestTool) Schema() json.RawMessage {
	return json.RawMessage(`{"type":"object","properties":{"progress":{"type":"string","minLength":1,"maxLength":2048},"reason":{"type":"string","minLength":1,"maxLength":1024},"dimensions":{"type":"array","items":{"type":"string","enum":["iterations","tokens"]},"minItems":1,"maxItems":2,"uniqueItems":true}},"required":["progress","reason","dimensions"],"additionalProperties":false}`)
}
func (t *budgetRequestTool) Execute(ctx context.Context, raw json.RawMessage) (*agenttools.Result, error) {
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	var a struct {
		Progress   string   `json:"progress"`
		Reason     string   `json:"reason"`
		Dimensions []string `json:"dimensions"`
	}
	d := json.NewDecoder(bytes.NewReader(raw))
	d.DisallowUnknownFields()
	if err := d.Decode(&a); err != nil {
		return nil, err
	}
	if d.Decode(new(any)) != io.EOF {
		return nil, errors.New("expected one request object")
	}
	if !utf8.Valid(raw) || strings.TrimSpace(a.Progress) == "" || len(a.Progress) > 2048 || strings.TrimSpace(a.Reason) == "" || len(a.Reason) > 1024 {
		return nil, errors.New("progress (1-2048 bytes) and reason (1-1024 bytes) required")
	}
	if len(a.Dimensions) < 1 || len(a.Dimensions) > 2 {
		return nil, errors.New("request one or two capped dimensions")
	}
	r := dispatch.BudgetEarlyRequest{Evidence: "Progress: " + a.Progress + "\nReason: " + a.Reason}
	for _, dim := range a.Dimensions {
		switch dim {
		case "iterations":
			if r.Iterations {
				return nil, errors.New("duplicate dimension")
			}
			r.Iterations = true
		case "tokens":
			if r.Tokens {
				return nil, errors.New("duplicate dimension")
			}
			r.Tokens = true
		default:
			return nil, errors.New("invalid budget dimension")
		}
	}
	if r.Iterations && !t.iterations || r.Tokens && !t.tokens {
		return nil, errors.New("requested dimension is not capped")
	}
	t.mu.Lock()
	defer t.mu.Unlock()
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	if t.pending != nil {
		return &agenttools.Result{Type: agenttools.ResultText, Text: "An early budget request is already pending; no additional request or allowance granted."}, nil
	}
	t.pending = &r
	return &agenttools.Result{Type: agenttools.ResultText, Text: "Early budget review requested. No allowance or permission granted; this child will pause at the next drained safe boundary."}, nil
}
func (t *budgetRequestTool) requested() bool {
	t.mu.Lock()
	defer t.mu.Unlock()
	return t.pending != nil
}
func (t *budgetRequestTool) take() *dispatch.BudgetEarlyRequest {
	t.mu.Lock()
	defer t.mu.Unlock()
	r := t.pending
	t.pending = nil
	return r
}
