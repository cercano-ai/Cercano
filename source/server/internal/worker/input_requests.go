package worker

import (
	"context"
	"errors"
	"sync"
	"sync/atomic"

	"cercano/source/server/internal/agenttools"
	"cercano/source/server/pkg/proto"
)

type streamInputs struct {
	sndr    *sender
	next    atomic.Uint64
	pending sync.Map
}

func (p *streamInputs) call(ctx context.Context, op agenttools.InputOperation) (string, error) {
	if err := ctx.Err(); err != nil {
		return "", err
	}
	id := p.next.Add(1)
	ch := make(chan *proto.WorkerInputResponse, 1)
	p.pending.Store(id, ch)
	defer p.pending.Delete(id)
	p.sndr.send(&proto.WorkerToHost{Msg: &proto.WorkerToHost_InputOperation{InputOperation: &proto.WorkerInputOperation{
		Id: id, Name: op.Name, Origin: op.Conversation, CallId: op.CallID, Question: op.Question, RequestId: op.RequestID, ReplyQuote: op.ReplyQuote,
	}}})
	select {
	case <-ctx.Done():
		return "", ctx.Err()
	case r := <-ch:
		if r.Error != "" {
			return "", errors.New(r.Error)
		}
		return r.Result, nil
	}
}
func (p *streamInputs) deliver(r *proto.WorkerInputResponse) {
	if ch, ok := p.pending.LoadAndDelete(r.GetId()); ok {
		ch.(chan *proto.WorkerInputResponse) <- r
	}
}

func handleInputOperation(ctx context.Context, handler agenttools.InputHandler, owner string, descendant bool, r *proto.WorkerInputOperation) *proto.WorkerInputResponse {
	out := &proto.WorkerInputResponse{Id: r.GetId()}
	if handler == nil || r.GetOrigin() == "" || (r.GetOrigin() != owner && (!descendant || r.GetName() != agenttools.AskUser)) {
		out.Error = "input operation outside active conversation scope"
		return out
	}
	result, err := handler(ctx, agenttools.InputOperation{Name: r.GetName(), Conversation: r.GetOrigin(), CallID: r.GetCallId(), Question: r.GetQuestion(), RequestID: r.GetRequestId(), ReplyQuote: r.GetReplyQuote()})
	if err != nil {
		out.Error = err.Error()
	} else {
		out.Result = result
	}
	return out
}
