package server

import (
	"context"
	"fmt"
	"net"
	"path/filepath"
	"strings"
	"sync"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
	persistsvc "cercano/source/server/internal/hostsvc/persistence"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
	"cercano/source/server/pkg/config"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/credentials/insecure"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/status"
)

// suggestionModel is a local model that records what it was given.
type suggestionModel struct {
	stubResolveProvider
	mu   sync.Mutex
	sent []string
}

func (p *suggestionModel) Chat(_ context.Context, req inference.Call) (inference.Result, error) {
	p.mu.Lock()
	defer p.mu.Unlock()
	p.sent = append(p.sent, fmt.Sprintf("%+v", req))
	return inference.Result{Blocks: []llm.Block{{Type: llm.BlockText, Text: "Run the tests."}}}, nil
}

func (p *suggestionModel) inputs() []string {
	p.mu.Lock()
	defer p.mu.Unlock()
	return append([]string(nil), p.sent...)
}

func useSuggestionModel(s *Server) *suggestionModel {
	p := &suggestionModel{}
	e := dispatch.NewEngine(func() inference.Tiers { return inference.Tiers{Open: p} }, nil)
	e.SetModelFor(func(bool, config.Tier) string { return "fixture" })
	s.SetDispatchEngine(e)
	return p
}

// newOwnerlessFixture is a real transport to a host without terminal ownership.
func newOwnerlessFixture(t *testing.T) *toolCallAccessFixture {
	t.Helper()
	st, err := conversation.Open(filepath.Join(t.TempDir(), "history.db"))
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { st.Close() })
	s := NewServer(agent.NewAgent(nil, nil, agent.WithPersistentStore(st)), nil, nil, nil, nil)
	if err := st.EnsureConversation(t.Context(), "saved", "", "fixture"); err != nil {
		t.Fatal(err)
	}
	for _, turn := range append([]conversation.Turn{
		{ConversationID: "saved", Role: "assistant", BlocksJSON: `[{"type":"tool_use","id":"u1","name":"Bash","input":{"cmd":"SECRET"}}]`},
		{ConversationID: "saved", Role: "user", BlocksJSON: `[{"type":"tool_result","tool_use_id":"u1","content":"output of saved"}]`},
	}, mixedHistory("saved")...) {
		if err := st.Append(t.Context(), turn); err != nil {
			t.Fatal(err)
		}
	}
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	host := grpc.NewServer()
	proto.RegisterAgentServer(host, s)
	go host.Serve(listener)
	t.Cleanup(host.Stop)
	conn, err := grpc.NewClient(listener.Addr().String(), grpc.WithTransportCredentials(insecure.NewCredentials()))
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { conn.Close() })
	ctx, cancel := context.WithTimeout(t.Context(), 15*time.Second)
	t.Cleanup(cancel)
	return &toolCallAccessFixture{s: s, address: listener.Addr().String(), client: proto.NewAgentClient(conn), ctx: ctx}
}

// recaps reads one chat's recap through both RPCs and requires its metadata.
func (f *toolCallAccessFixture) recaps(t *testing.T, id string, md metadata.MD) (one, listed string) {
	t.Helper()
	ctx := metadata.NewOutgoingContext(f.ctx, md)
	got, err := f.client.GetConversation(ctx, &proto.GetConversationRequest{ConversationId: id})
	if err != nil || got.GetId() != id || got.GetTurnCount() == 0 || got.GetRecapUpdatedAt() <= 0 {
		t.Fatalf("metadata of %s: %v, %v", id, got, err)
	}
	list, err := f.client.ListConversations(ctx, &proto.ListConversationsRequest{})
	if err != nil {
		t.Fatal(err)
	}
	for _, c := range list.GetConversations() {
		if c.GetId() == id {
			return got.GetRecap(), c.GetRecap()
		}
	}
	return got.GetRecap(), ""
}

func TestOwnerlessHostServesMessagesOnly(t *testing.T) {
	f := newOwnerlessFixture(t)
	if err := f.s.persistSvc.Store().UpdateRecap(t.Context(), "saved", "recap SECRET"); err != nil {
		t.Fatal(err)
	}
	f.wantMessagesOnly(t, "ownerless", "saved", nil)
	// Naming a binding proves nothing on a host that cannot check it.
	claimed := metadata.Pairs("cercano-host-instance", "h", "cercano-conversation-id", "saved", "cercano-ownership-epoch", "e", "cercano-terminal-attachment", "pane")
	f.wantMessagesOnly(t, "claimed binding", "saved", claimed)
	for _, md := range []metadata.MD{nil, claimed} {
		f.deny(t, "ownerless tool detail", md, "saved", codes.PermissionDenied)
		if one, listed := f.recaps(t, "saved", md); one != "" || listed != "" {
			t.Errorf("recap exposed: %q %q", one, listed)
		}
		ctx := metadata.NewOutgoingContext(f.ctx, md)
		if out, err := f.client.ExportContext(ctx, &proto.ExportContextRequest{ConversationId: "saved"}); status.Code(err) != codes.PermissionDenied {
			t.Errorf("export: %d bytes, %v", len(fmt.Sprint(out)), err)
		}
	}
}

func TestOwnerlessSuggestionUsesMessagesOnly(t *testing.T) {
	f := newOwnerlessFixture(t)
	if err := f.s.persistSvc.Store().UpdateRecap(t.Context(), "saved", "recap SECRET"); err != nil {
		t.Fatal(err)
	}
	provider := useSuggestionModel(f.s)
	got, err := f.client.SuggestNextPrompt(f.ctx, &proto.SuggestNextPromptRequest{ConversationId: "saved"})
	if err != nil || got.GetSuggestion() != "Run the tests." || len(provider.inputs()) != 1 {
		t.Fatalf("suggestion: %v, %v, %d calls", got, err, len(provider.inputs()))
	}
	if sent := provider.inputs()[0]; strings.Contains(sent, historySecret) || !strings.Contains(sent, "final answer") {
		t.Errorf("model input: %s", sent)
	}
}

func TestRecapAndSuggestionRequireControl(t *testing.T) {
	f := newHistoryFixture(t)
	for _, id := range []string{"parent", "saved"} {
		ctx := conversation.WithOwnership(t.Context(), f.s.coexistence.owners[id])
		if err := f.s.persistSvc.Store().UpdateRecap(ctx, id, "recap SECRET "+id); err != nil {
			t.Fatal(err)
		}
	}
	provider := useSuggestionModel(f.s)
	suggest := func(id string, md metadata.MD) (string, error) {
		r, err := f.client.SuggestNextPrompt(metadata.NewOutgoingContext(f.ctx, md), &proto.SuggestNextPromptRequest{ConversationId: id})
		return r.GetSuggestion(), err
	}
	hidden := func(name, id string, md metadata.MD) {
		t.Helper()
		if one, listed := f.recaps(t, id, md); one != "" || listed != "" {
			t.Errorf("%s: recap exposed: %q %q", name, one, listed)
		}
	}
	refused := func(name string, md metadata.MD) {
		t.Helper()
		hidden(name, "parent", md)
		calls := len(provider.inputs())
		if got, err := suggest("parent", md); err == nil || got != "" || len(provider.inputs()) != calls {
			t.Errorf("%s: suggestion %q, %v, %d model calls", name, got, err, len(provider.inputs())-calls)
		}
	}
	// A reader may have a suggestion, but only from the messages it can read.
	reader := func(name, id string, md metadata.MD) {
		t.Helper()
		hidden(name, id, md)
		calls := len(provider.inputs())
		got, err := suggest(id, md)
		if err != nil || got != "Run the tests." || len(provider.inputs()) != calls+1 {
			t.Errorf("%s: suggestion %q, %v", name, got, err)
			return
		}
		if sent := provider.inputs()[calls]; strings.Contains(sent, historySecret) || !strings.Contains(sent, "final answer") {
			t.Errorf("%s: private model input", name)
		}
	}
	shown := func(terminal string) {
		t.Helper()
		if one, listed := f.recaps(t, "parent", f.binding(terminal)); one != "recap SECRET parent" || listed != one {
			t.Errorf("owner lost its recap: %q %q", one, listed)
		}
		if got, err := suggest("parent", f.binding(terminal)); err != nil || got != "Run the tests." {
			t.Errorf("owner lost its suggestion: %q, %v", got, err)
		}
	}

	refused("unbound", nil)
	reader("not attached", "parent", f.binding("pane"))
	if f.s.coexistence.admission.ValidateTerminal(f.owner, "pane") == nil {
		t.Fatal("a refused read enrolled a terminal")
	}
	f.attach(t, "pane")
	shown("pane")
	reader("owner of another chat", "saved", f.binding("pane"))
	reader("viewer", "parent", f.binding("viewer"))
	stale := f.binding("pane")
	stale.Set("cercano-ownership-epoch", "stale")
	refused("stale epoch", stale)

	f.attach(t, "next", "cercano-takeover-terminal", "pane")
	refused("replaced terminal", f.binding("pane"))
	shown("next")
}

func TestRecapAndSuggestionStopWhenControlEndsDuringTheRead(t *testing.T) {
	f := newHistoryFixture(t)
	ctx := conversation.WithOwnership(t.Context(), f.s.coexistence.owners["parent"])
	if err := f.s.persistSvc.Store().UpdateRecap(ctx, "parent", "recap SECRET"); err != nil {
		t.Fatal(err)
	}
	f.attach(t, "pane")
	f.s.persistSvc = losingControl{f.s.persistSvc, func() {
		if _, err := f.s.coexistence.admission.TakeoverTerminal(f.owner, "next", "pane"); err != nil {
			t.Errorf("takeover: %v", err)
		}
	}}
	mine := metadata.NewOutgoingContext(f.ctx, f.binding("pane"))
	if got, err := f.client.SuggestNextPrompt(mine, &proto.SuggestNextPromptRequest{ConversationId: "parent"}); status.Code(err) != codes.PermissionDenied || got.GetSuggestion() != "" {
		t.Errorf("suggestion after takeover: %v, %v", got, err)
	}
	if one, listed := f.recaps(t, "parent", f.binding("pane")); one != "" || listed != "" {
		t.Errorf("recap after takeover: %q %q", one, listed)
	}
}

// losingControl replaces the terminal while its suggestion is being written.
type losingControl struct {
	persistsvc.Service
	takeover func()
}

func (l losingControl) SuggestNextPrompt(context.Context, *proto.SuggestNextPromptRequest) (*proto.SuggestNextPromptResponse, error) {
	l.takeover()
	return &proto.SuggestNextPromptResponse{Suggestion: historySecret}, nil
}

// Resume on a host without ownership must still load the chat into the agent.
func TestOwnerlessResumeStillLoadsTheChat(t *testing.T) {
	for _, rpc := range []string{"unary", "stream", "pages"} {
		s, st := newServerWithStore(t)
		if err := st.EnsureConversation(t.Context(), "c", "", "m"); err != nil {
			t.Fatal(err)
		}
		if err := st.Append(t.Context(), conversation.Turn{ConversationID: "c", Role: "user", Content: "count these words"}); err != nil {
			t.Fatal(err)
		}
		f := &toolCallAccessFixture{s: s, client: renameRPCClient(t, s), ctx: t.Context()}
		got, err := f.readHistory(rpc, "c", nil)
		if used, _ := s.agent.GetContextUsage(t.Context(), "c"); err != nil || got.turns != 1 || used == 0 {
			t.Errorf("%s: %d turns, %d tokens loaded, %v", rpc, got.turns, used, err)
		}
	}
}
