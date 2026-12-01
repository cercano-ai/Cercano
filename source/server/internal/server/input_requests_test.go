package server

import (
	"strings"
	"testing"

	"cercano/source/server/internal/agenttools"
)

func TestProseRequestIdentityAndRetries(t *testing.T) {
	s := &Server{}
	const owner = "main"
	op := agenttools.InputOperation{Conversation: owner, CallID: "provider-call", Question: "Which release?"}
	updates, disconnect := s.inputRequests.subscribe(owner)
	defer disconnect()
	<-updates // initial snapshot
	ask := func(execution string) string {
		t.Helper()
		result, err := s.askUser(t.Context(), op, execution)
		if err != nil {
			t.Fatal(err)
		}
		return result
	}
	first := ask("1/1")
	opened := <-updates
	if len(opened.Opened) != 1 || opened.ConversationId != owner {
		t.Fatalf("bad open: %v", opened)
	}
	req := opened.Opened[0]
	if req.Question != op.Question || req.Kind != proseRequest || !strings.Contains(first, req.Id) || req.Id == "" {
		t.Fatalf("bad request identity: %v, %q", req, first)
	}
	op.Question = "A changed retry must not replace the visible question"
	if retry := ask("1/1"); retry != first {
		t.Fatalf("retry changed identity: %q != %q", retry, first)
	}
	if pending := s.inputRequests.openProse(owner); len(pending) != 1 || pending[0].Question != req.Question {
		t.Fatalf("retry changed open requests: %v", pending)
	}
	if !s.inputRequests.close(owner, req.Id, proseRequest) {
		t.Fatal("failed to close request")
	}
	if closed := <-updates; closed.ClosedId != req.Id {
		t.Fatalf("unexpected update (duplicate open or wrong close): %v", closed)
	}
	if retry := ask("1/1"); retry != first || len(s.inputRequests.openProse(owner)) != 0 {
		t.Fatalf("retry after close reopened the request: %q", retry)
	}
	if next := ask("1/2"); next == first {
		t.Fatalf("different execution reused the same request: %q", next)
	}
	if next := <-updates; len(next.Opened) != 1 || next.Opened[0].Id == req.Id {
		t.Fatalf("unexpected update after retry: %v", next)
	}
}

func TestProseClosureUsesCurrentHumanTurnAndOwningChat(t *testing.T) {
	s, store := newServerWithStore(t)
	const owner, other, id = "main", "other", "release"
	if err := store.EnsureConversation(t.Context(), owner, t.TempDir(), "test-model"); err != nil {
		t.Fatal(err)
	}
	s.inputRequests.open(owner, id, "", "Which release?", proseRequest)
	s.inputRequests.open(other, "foreign", "", "Which environment?", proseRequest)
	ctx, gen, end := s.beginTurn(t.Context(), owner)
	defer end()
	resolve := agenttools.InputOperation{
		Name: agenttools.ResolveUserInput, Conversation: owner, RequestID: id, ReplyQuote: "Release 2.1",
	}
	noHuman, _ := s.turnInputRequests(owner, gen, 1, "") // host continuation
	if _, err := noHuman(ctx, resolve); err == nil {
		t.Fatal("host continuation resolved a question without a human reply")
	}
	human, _ := s.turnInputRequests(owner, gen, 2, "Release 2.1")
	s.inputRequests.open(owner, "approval", "", "Allow tool?", "permission")
	approval := resolve
	approval.RequestID = "approval"
	if _, err := human(ctx, approval); err == nil || !s.inputRequests.close(owner, "approval", "permission") {
		t.Fatal("prose resolution consumed a permission decision")
	}
	foreign := agenttools.InputOperation{Name: agenttools.WithdrawUserInput, Conversation: owner, RequestID: "foreign"}
	if _, err := human(ctx, foreign); err == nil {
		t.Fatal("withdrew another chat's request")
	}
	foreign.Conversation, foreign.RequestID = other, id
	if _, err := human(ctx, foreign); err == nil {
		t.Fatal("accepted withdrawal attributed to a different chat")
	}
	if pending := s.inputRequests.openProse(owner); len(pending) != 1 || pending[0].Id != id {
		t.Fatalf("rejected closures changed open requests: %v", pending)
	}
	if _, err := human(ctx, resolve); err != nil {
		t.Fatalf("current human reply did not resolve the request: %v", err)
	}
	if pending := s.inputRequests.openProse(other); len(pending) != 1 || pending[0].Id != "foreign" {
		t.Fatalf("closure affected another chat: %v", pending)
	}
}

func TestInputRequestsProcessScope(t *testing.T) {
	var h inputRequests
	a, end := h.subscribe("main")
	defer end()
	if !(<-a).Snapshot {
		t.Fatal("no initial snapshot")
	}
	h.open("main", "id", "task", "question", "prose")
	b, stop := h.subscribe("main")
	defer stop()
	if !(<-b).Snapshot || (<-a).Opened[0].Question != "question" {
		t.Fatal("snapshot/open")
	}
	if h.close("other", "id", "prose") || h.close("main", "id", "permission") || !h.close("main", "id", "prose") || h.open("main", "id", "task", "retry", "prose") {
		t.Fatal("scope or retry")
	}
	if (<-a).ClosedId != "id" || (<-b).ClosedId != "id" {
		t.Fatal("missed close")
	}
	h.open("main", "second", "task", "new question", "prose")
	var fresh inputRequests
	c, done := fresh.subscribe("main")
	defer done()
	if len((<-c).Opened) != 0 {
		t.Fatal("fresh process not empty")
	}
}
