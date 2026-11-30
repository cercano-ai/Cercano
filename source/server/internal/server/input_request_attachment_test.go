package server

import (
	"context"
	"errors"
	"sync"
	"testing"
	"time"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/runner"
	"cercano/source/server/pkg/proto"

	"google.golang.org/grpc"
	pb "google.golang.org/protobuf/proto"
)

// An unbuffered stream makes it possible to commit a change while the initial
// snapshot is waiting to be delivered, without timing-dependent sleeps.
type inputRequestAttachment struct {
	grpc.ServerStream
	ctx       context.Context
	cancel    context.CancelFunc
	msgs      chan *proto.StreamProcessResponse
	done      chan error
	firstSend sync.Once
	sending   chan struct{}
}

func (a *inputRequestAttachment) Context() context.Context { return a.ctx }

func (a *inputRequestAttachment) Send(msg *proto.StreamProcessResponse) error {
	a.firstSend.Do(func() { close(a.sending) })
	select {
	case a.msgs <- msg:
		return nil
	case <-a.ctx.Done():
		return a.ctx.Err()
	}
}

func startInputRequestAttachment(t *testing.T, s *Server, req *proto.AttachConversationRequest) *inputRequestAttachment {
	t.Helper()
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	a := &inputRequestAttachment{
		ctx: ctx, cancel: cancel,
		msgs: make(chan *proto.StreamProcessResponse), done: make(chan error, 1), sending: make(chan struct{}),
	}
	t.Cleanup(cancel)
	go func() { a.done <- s.AttachConversation(req, a) }()
	return a
}

func (a *inputRequestAttachment) next(t *testing.T) *proto.StreamProcessResponse {
	t.Helper()
	select {
	case msg := <-a.msgs:
		return msg
	case err := <-a.done:
		t.Fatalf("attachment ended before next response: %v", err)
	case <-a.ctx.Done():
		t.Fatalf("waiting for response: %v", a.ctx.Err())
	}
	return nil
}

func (a *inputRequestAttachment) disconnect(t *testing.T) {
	t.Helper()
	a.cancel()
	select {
	case err := <-a.done:
		if !errors.Is(err, context.Canceled) {
			t.Fatalf("disconnect returned %v, want context.Canceled", err)
		}
	case <-time.After(5 * time.Second):
		t.Fatal("attachment did not exit after disconnect")
	}
}

func requireInputState(t *testing.T, msg *proto.StreamProcessResponse, want *proto.InputRequestState) {
	t.Helper()
	got := msg.GetInputRequests()
	if !pb.Equal(got, want) {
		t.Fatalf("input state = %v (payload %T), want %v", got, msg.GetPayload(), want)
	}
	if msg.GetTurnEpoch() != "" || msg.GetTurnGeneration() != 0 || msg.GetEventSequence() != 0 {
		t.Fatalf("input state advanced the turn cursor: %v", msg)
	}
}

func TestAttachConversation_InputRequestsConcurrentScopeAndOptIn(t *testing.T) {
	s := &Server{turnBroker: broker.New()}
	_, gen, release := s.turnBroker.BeginTurn(context.Background(), "main")
	defer release()
	s.turnBroker.Publish("main", gen, runner.Event{Kind: runner.EventToken, Text: "replay"})
	a := startInputRequestAttachment(t, s, &proto.AttachConversationRequest{ConversationId: "main", ObserveInputRequests: true})
	b := startInputRequestAttachment(t, s, &proto.AttachConversationRequest{ConversationId: "main", ObserveInputRequests: true})
	other := startInputRequestAttachment(t, s, &proto.AttachConversationRequest{ConversationId: "other", ObserveInputRequests: true})
	legacy := startInputRequestAttachment(t, s, &proto.AttachConversationRequest{ConversationId: "main"})
	for _, observer := range []*inputRequestAttachment{a, b} {
		requireInputState(t, observer.next(t), &proto.InputRequestState{ConversationId: "main", Snapshot: true})
		if msg := observer.next(t); msg.GetTokenDelta() == nil {
			t.Fatalf("want replay after snapshot, got %v", msg)
		}
	}
	requireInputState(t, other.next(t), &proto.InputRequestState{ConversationId: "other", Snapshot: true})
	if msg := legacy.next(t); msg.GetTokenDelta() == nil {
		t.Fatalf("legacy attachment should begin with turn replay, got %v", msg)
	}
	// The legacy stream must not enroll even though it is concurrently attached.
	s.inputRequests.mu.Lock()
	watchers := len(s.inputRequests.rooms["main"].watchers)
	s.inputRequests.mu.Unlock()
	if watchers != 2 {
		t.Fatalf("main request watchers = %d, want only the two opted-in attachments", watchers)
	}

	mainRequest := &proto.InputRequest{Id: "q", Source: "task", Question: "Which release?", Kind: "prose"}
	otherRequest := &proto.InputRequest{Id: "q", Source: "other-task", Question: "Which branch?", Kind: "prose"}
	if !s.inputRequests.open("other", otherRequest.Id, otherRequest.Source, otherRequest.Question, otherRequest.Kind) ||
		!s.inputRequests.open("main", mainRequest.Id, mainRequest.Source, mainRequest.Question, mainRequest.Kind) ||
		!s.inputRequests.close("main", mainRequest.Id, mainRequest.Kind) ||
		!s.inputRequests.close("other", otherRequest.Id, otherRequest.Kind) {
		t.Fatal("could not apply fixture changes")
	}
	for _, observer := range []*inputRequestAttachment{a, b} {
		requireInputState(t, observer.next(t), &proto.InputRequestState{ConversationId: "main", Opened: []*proto.InputRequest{mainRequest}})
		requireInputState(t, observer.next(t), &proto.InputRequestState{ConversationId: "main", ClosedId: mainRequest.Id})
	}
	requireInputState(t, other.next(t), &proto.InputRequestState{ConversationId: "other", Opened: []*proto.InputRequest{otherRequest}})
	requireInputState(t, other.next(t), &proto.InputRequestState{ConversationId: "other", ClosedId: otherRequest.Id})
	s.turnBroker.Publish("main", gen, runner.Event{Kind: runner.EventToken, Text: "live"})
	if msg := legacy.next(t); msg.GetTokenDelta().GetContent() != "live" {
		t.Fatalf("legacy attachment should still receive live turn events, got %v", msg)
	}
}

func TestAttachConversation_InputRequestsReconnectDuringChange(t *testing.T) {
	s := &Server{turnBroker: broker.New()}
	_, gen, release := s.turnBroker.BeginTurn(context.Background(), "main")
	defer release()
	s.turnBroker.Publish("main", gen, runner.Event{Kind: runner.EventToken, Text: "seen"})
	oldRequest := &proto.InputRequest{Id: "old", Question: "Old question?", Kind: "prose"}
	if !s.inputRequests.open("main", oldRequest.Id, oldRequest.Source, oldRequest.Question, oldRequest.Kind) {
		t.Fatal("could not open old request")
	}
	first := startInputRequestAttachment(t, s, &proto.AttachConversationRequest{ConversationId: "main", ObserveInputRequests: true})
	requireInputState(t, first.next(t), &proto.InputRequestState{ConversationId: "main", Snapshot: true, Opened: []*proto.InputRequest{oldRequest}})
	cursor := first.next(t)
	if cursor.GetTokenDelta().GetContent() != "seen" || cursor.GetEventSequence() == 0 {
		t.Fatalf("wanted a turn cursor, got %v", cursor)
	}
	first.disconnect(t)

	newRequest := &proto.InputRequest{Id: "new", Question: "New question?", Kind: "prose"}
	if !s.inputRequests.close("main", oldRequest.Id, oldRequest.Kind) ||
		!s.inputRequests.open("main", newRequest.Id, newRequest.Source, newRequest.Question, newRequest.Kind) {
		t.Fatal("could not change requests while disconnected")
	}
	s.turnBroker.Publish("main", gen, runner.Event{Kind: runner.EventToken, Text: "unseen"})
	second := startInputRequestAttachment(t, s, &proto.AttachConversationRequest{
		ConversationId: "main", ObserveInputRequests: true,
		AfterTurnEpoch: cursor.GetTurnEpoch(), AfterTurnGeneration: cursor.GetTurnGeneration(), AfterEventSequence: cursor.GetEventSequence(),
	})
	select {
	case <-second.sending:
	case <-second.ctx.Done():
		t.Fatal("reconnecting attachment never started sending the snapshot")
	}
	// The snapshot is captured, but Send cannot finish until next() receives
	// it. The close must already be captured by the same subscription.
	if !s.inputRequests.close("main", newRequest.Id, newRequest.Kind) {
		t.Fatal("could not close new request during reconnect snapshot delivery")
	}
	requireInputState(t, second.next(t), &proto.InputRequestState{ConversationId: "main", Snapshot: true, Opened: []*proto.InputRequest{newRequest}})
	if msg := second.next(t); msg.GetTokenDelta().GetContent() != "unseen" || msg.GetEventSequence() != cursor.GetEventSequence()+1 {
		t.Fatalf("reconnect did not resume turn replay at the cursor: %v", msg)
	}
	requireInputState(t, second.next(t), &proto.InputRequestState{ConversationId: "main", ClosedId: newRequest.Id})
	second.disconnect(t)
}
