package agenttools

import (
	"context"
	"encoding/json"
	"errors"
	"strings"
)

const (
	AskUser           = "ask_user"
	ResolveUserInput  = "resolve_user_input"
	WithdrawUserInput = "withdraw_user_input"
)

// InputOperation carries runtime attribution separately from model arguments.
// Only prose operations use this interface; it cannot approve tools.
type InputOperation struct {
	Name, Conversation, CallID, Question, RequestID, ReplyQuote string
}
type InputHandler func(context.Context, InputOperation) (string, error)
type inputHandlerKey struct{}
type inputCallKey struct{}

func WithInputHandler(ctx context.Context, h InputHandler) context.Context {
	return context.WithValue(ctx, inputHandlerKey{}, h)
}
func WithInputCallID(ctx context.Context, id string) context.Context {
	return context.WithValue(ctx, inputCallKey{}, id)
}
func IsInputOperation(name string) bool {
	return name == AskUser || name == ResolveUserInput || name == WithdrawUserInput
}

// RegisterInputTools adds the model-only operations to the normal tool catalog.
// Detached host tasks may use fallback to open a question, but never to close one.
func RegisterInputTools(reg *Registry, fallback InputHandler) {
	for _, name := range []string{AskUser, ResolveUserInput, WithdrawUserInput} {
		reg.MustRegister(inputTool{name, fallback})
	}
}

type inputTool struct {
	name     string
	fallback InputHandler
}

func (t inputTool) Name() string           { return t.name }
func (t inputTool) Permission() Permission { return PermR }
func (t inputTool) Description() string {
	switch t.name {
	case AskUser:
		return "Post a question directly in the owning main chat and return its ID immediately, without waiting for an answer. Continue independent work. Do not repeat the posted question as chat text."
	case ResolveUserInput:
		return "Close one open prose question only when the current human message answers it. Supply its ID and a verbatim quote from that message which answers that specific question. Never use for approvals."
	default:
		return "Withdraw one open prose question that is no longer needed. Do not use this to mark a question answered or to act on an approval."
	}
}
func (t inputTool) Schema() json.RawMessage {
	switch t.name {
	case AskUser:
		return json.RawMessage(`{"type":"object","properties":{"question":{"type":"string"}},"required":["question"],"additionalProperties":false}`)
	case ResolveUserInput:
		return json.RawMessage(`{"type":"object","properties":{"request_id":{"type":"string"},"reply_quote":{"type":"string"}},"required":["request_id","reply_quote"],"additionalProperties":false}`)
	default:
		return json.RawMessage(`{"type":"object","properties":{"request_id":{"type":"string"}},"required":["request_id"],"additionalProperties":false}`)
	}
}
func (t inputTool) Execute(ctx context.Context, raw json.RawMessage) (*Result, error) {
	var args struct {
		Question   string
		RequestID  string `json:"request_id"`
		ReplyQuote string `json:"reply_quote"`
	}
	if err := json.Unmarshal(raw, &args); err != nil {
		return nil, errors.New("invalid input-request arguments")
	}
	op := InputOperation{Name: t.name, Conversation: ConversationIDFromContext(ctx), Question: strings.TrimSpace(args.Question), RequestID: args.RequestID, ReplyQuote: strings.TrimSpace(args.ReplyQuote)}
	op.CallID, _ = ctx.Value(inputCallKey{}).(string)
	h, _ := ctx.Value(inputHandlerKey{}).(InputHandler)
	if h == nil && t.name == AskUser {
		h = t.fallback
	}
	if h == nil {
		return nil, errors.New("input requests unavailable in this execution context")
	}
	result, err := h(ctx, op)
	if err != nil {
		return nil, err
	}
	return NewTextResult(result), nil
}
