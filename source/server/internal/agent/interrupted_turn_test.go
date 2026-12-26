package agent

import (
	"context"
	"errors"
	"slices"
	"strings"
	"testing"

	"cercano/source/server/internal/contextmeter"
	"cercano/source/server/internal/conversation"
	"google.golang.org/adk/session"
)

type failingProvider struct{ process func() error }

func (p *failingProvider) Process(context.Context, *Request) (*Response, error) {
	return nil, p.process()
}
func (*failingProvider) Name() string { return "failing" }

func turnContents(t *testing.T, store conversation.Store, id string) []string {
	t.Helper()
	turns, err := store.GetTurns(context.Background(), id)
	if err != nil {
		t.Fatal(err)
	}
	out := []string{}
	for _, turn := range turns {
		out = append(out, turn.Role+": "+turn.Content)
	}
	return out
}

// Every route without a tool loop saves the question before calling out, and
// saves nothing else when the call fails.
func TestFailedTurnKeepsOnlyItsQuestion(t *testing.T) {
	want := []string{"user: question"}
	for name, req := range map[string]*Request{
		"chat":        {},
		"direct-open": {DirectOpen: true},
		"coordinator": {WorkDir: "/tmp", FileName: "x.go"},
	} {
		for _, stream := range []bool{false, true} {
			if stream && req.DirectOpen {
				continue // Only the unary path has the direct bypass.
			}
			t.Run(name+map[bool]string{false: "/unary", true: "/stream"}[stream], func(t *testing.T) {
				a, store := newTestAgentWithPersistent(t)
				a.conversation = NewConversationStore(session.InMemoryService(), 3)
				called := false
				fail := func() error {
					called = true
					if got := turnContents(t, store, "c"); !slices.Equal(got, want) {
						t.Errorf("durable during call = %q, want %q", got, want)
					}
					return errors.New("provider failed")
				}
				p := &failingProvider{fail}
				intent := IntentChat
				if req.FileName != "" {
					intent = IntentCoding
				}
				a.router = &mockRouter{intent: intent, provider: p, ModelProviders: map[string]TurnRunner{"OpenModel": p}}
				a.coordinator = &MockCoordinator{CoordinateFunc: func(context.Context, string, string, string, string, ProgressFunc) (*Response, error) {
					return nil, fail()
				}}
				r := *req
				r.ConversationID, r.Input = "c", "question"
				var err error
				if stream {
					_, err = a.ProcessRequestStream(t.Context(), &r, nil, nil)
				} else {
					_, err = a.ProcessRequest(t.Context(), &r)
				}
				if err == nil || !called {
					t.Fatalf("err=%v called=%v", err, called)
				}
				if got := turnContents(t, store, "c"); !slices.Equal(got, want) {
					t.Errorf("durable = %q, want %q", got, want)
				}
				if h, _ := a.conversation.LoadHistory(t.Context(), "c"); strings.Count(h, "question") != 1 || strings.Contains(h, "Assistant:") {
					t.Errorf("in-memory history = %q", h)
				}
			})
		}
	}
}

// Resume restores unanswered questions, and counts each prompt once whichever
// row carries its input tokens.
func TestResumeKeepsUnansweredQuestion(t *testing.T) {
	a, store := newTestAgentWithPersistent(t)
	a.conversation = NewConversationStore(session.InMemoryService(), 3)
	a.meter, a.meterModel = contextmeter.NewRegistry(), "m"
	ctx := t.Context()
	if err := store.EnsureConversation(ctx, "c", "", ""); err != nil {
		t.Fatal(err)
	}
	for _, turn := range []conversation.Turn{
		{Role: "user", Content: "old question", TokensIn: 10},
		{Role: "assistant", Content: "old answer", TokensOut: 5},
		{Role: "user", Content: "new question"},
		{Role: "assistant", Content: "new answer", TokensIn: 20, TokensOut: 7},
	} {
		turn.ConversationID = "c"
		if err := store.Append(ctx, turn); err != nil {
			t.Fatal(err)
		}
	}
	if _, err := a.ResumeConversation(ctx, "c"); err != nil {
		t.Fatal(err)
	}
	if used, _ := a.GetContextUsage(ctx, "c"); used != 42 {
		t.Errorf("resumed usage = %d, want 42", used)
	}

	a.conversation = NewConversationStore(session.InMemoryService(), 3)
	if err := store.Append(ctx, conversation.Turn{ConversationID: "c", Role: "user", Content: "unanswered"}); err != nil {
		t.Fatal(err)
	}
	if _, err := a.ResumeConversation(ctx, "c"); err != nil {
		t.Fatal(err)
	}
	h, _ := a.conversation.LoadHistory(ctx, "c")
	if want := "Assistant: new answer\nUser: unanswered\n--- End History ---\n"; !strings.HasSuffix(h, want) {
		t.Errorf("resumed history = %q, want suffix %q", h, want)
	}
}
