package worker

import (
	"cercano/source/server/internal/conversation"
	"cercano/source/server/pkg/proto"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"testing"
	"time"
)

func TestHistoryStreamScopeAndBounds(t *testing.T) {
	calls := 0
	h := conversation.HistoryReaderFunc(func(_ context.Context, id string, q conversation.HistoryQuery) ([]conversation.HistoryEntry, error) {
		calls++
		if id != "active" {
			t.Fatalf("scope %q", id)
		}
		return []conversation.HistoryEntry{{TurnID: "one", Content: q.Query}}, nil
	})
	p := newStreamHistory(nil, "active")
	p.sendFn = func(m *proto.WorkerToHost) {
		p.deliver(handleHistory(context.Background(), h, "active", m.GetHistoryRequest()))
	}
	q := conversation.HistoryQuery{Query: "needle", Limit: 1}
	a, e := p.ReadHistory(context.Background(), "active", q)
	if e != nil || len(a) != 1 || a[0].Content != "needle" {
		t.Fatalf("%+v %v", a, e)
	}
	if _, e := p.ReadHistory(context.Background(), "other", q); e == nil {
		t.Fatal("foreign scope accepted")
	}
	for _, r := range []*proto.ConversationHistoryRequest{{Query: "x", Limit: 51}, {Query: "x", Limit: 1, After: -1}, {Query: "x", TurnId: "one", Limit: 1}} {
		if handleHistory(context.Background(), h, "active", r).Error == "" {
			t.Fatal("invalid query accepted")
		}
	}
	if handleHistory(context.Background(), h, "", &proto.ConversationHistoryRequest{Query: "x", Limit: 1}).Error == "" {
		t.Fatal("missing scope accepted")
	}
	if calls != 1 {
		t.Fatalf("calls %d", calls)
	}
	ctx, cancel := context.WithCancel(context.Background())
	cancel()
	if _, e := p.ReadHistory(ctx, "active", q); e == nil {
		t.Fatal("cancellation ignored")
	}
}

// Reverse delivery proves IDs, not callback order, select each waiting reader.
func TestHistoryConcurrentIDsAndLateCancellation(t *testing.T) {
	p := newStreamHistory(nil, "active")
	requests := make(chan *proto.ConversationHistoryRequest, 16)
	p.sendFn = func(m *proto.WorkerToHost) { requests <- m.GetHistoryRequest() }
	ctx, cancel := context.WithTimeout(t.Context(), 3*time.Second)
	defer cancel()
	results := make(chan error, 16)
	for i := 0; i < 16; i++ {
		go func(i int) {
			want := fmt.Sprint(i)
			got, err := p.ReadHistory(ctx, "active", conversation.HistoryQuery{Query: want, Limit: 1})
			if err == nil && (len(got) != 1 || got[0].Content != want) {
				err = fmt.Errorf("query %s got %+v", want, got)
			}
			results <- err
		}(i)
	}
	var pending []*proto.ConversationHistoryRequest
	seen := map[string]bool{}
	for i := 0; i < 16; i++ {
		select {
		case r := <-requests:
			if seen[r.Id] {
				t.Fatalf("duplicate ID %s", r.Id)
			}
			seen[r.Id] = true
			pending = append(pending, r)
		case <-ctx.Done():
			t.Fatal(ctx.Err())
		}
	}
	p.deliver(&proto.ConversationHistoryResponse{Id: "unknown"})
	for i := len(pending) - 1; i >= 0; i-- {
		r := pending[i]
		body, _ := json.Marshal([]conversation.HistoryEntry{{Content: r.Query}})
		response := &proto.ConversationHistoryResponse{Id: r.Id, EntriesJson: body}
		p.deliver(response)
		p.deliver(response) // duplicate responses cannot block the transport
	}
	for i := 0; i < 16; i++ {
		if err := <-results; err != nil {
			t.Fatal(err)
		}
	}
	cancelCtx, cancelRead := context.WithCancel(ctx)
	go func() {
		_, err := p.ReadHistory(cancelCtx, "active", conversation.HistoryQuery{Query: "cancel", Limit: 1})
		results <- err
	}()
	var late *proto.ConversationHistoryRequest
	select {
	case late = <-requests:
	case <-ctx.Done():
		t.Fatal(ctx.Err())
	}
	cancelRead()
	if err := <-results; !errors.Is(err, context.Canceled) {
		t.Fatalf("cancel result: %v", err)
	}
	p.deliver(&proto.ConversationHistoryResponse{Id: late.Id, EntriesJson: []byte("[]")})
	p.mu.Lock()
	defer p.mu.Unlock()
	if len(p.pending) != 0 {
		t.Fatalf("leaked pending requests: %d", len(p.pending))
	}
}
