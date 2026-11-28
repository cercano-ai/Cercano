package worker_test

import (
	"context"
	"encoding/json"
	"fmt"
	"net"
	"strings"
	"sync"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/conversation"
	cfgsvc "cercano/source/server/internal/hostsvc/config"
	"cercano/source/server/internal/hostsvc/providers"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/runner"
	"cercano/source/server/internal/secrets"
	"cercano/source/server/internal/worker"
	"cercano/source/server/pkg/config"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
	"google.golang.org/grpc/credentials/insecure"
	"google.golang.org/grpc/test/bufconn"
)

type historyTransportProvider struct {
	mu       sync.Mutex
	requests []llm.ChatRequest
}

func (*historyTransportProvider) Name() string { return "history-transport" }
func (*historyTransportProvider) Capabilities() inference.Capabilities {
	return inference.Capabilities{SupportsTools: true}
}
func (*historyTransportProvider) Chat(context.Context, llm.ChatRequest) (llm.ChatResponse, error) {
	return llm.ChatResponse{}, fmt.Errorf("unexpected Chat")
}
func (p *historyTransportProvider) StreamChat(_ context.Context, req llm.ChatRequest) (llm.StreamReader, error) {
	p.mu.Lock()
	p.requests = append(p.requests, req)
	n := len(p.requests)
	p.mu.Unlock()
	names := []string{"conversation_search", "conversation_retrieve", "conversation_search"}
	args := []string{`{"query":"needle"}`, `{"turn_id":"found-turn"}`, `{"query":"error"}`}
	if n <= len(names) {
		return &scriptedReader{events: []llm.StreamEvent{
			{Type: llm.EventMessageStart, InputTokens: 1},
			{Type: llm.EventToolUseStart, ToolUseID: fmt.Sprint(n), ToolName: names[n-1], ToolInputRaw: json.RawMessage(args[n-1])},
			{Type: llm.EventToolUseStop}, {Type: llm.EventMessageStop, StopReason: "tool_use", OutputTokens: 1},
		}}, nil
	}
	return &scriptedReader{events: []llm.StreamEvent{{Type: llm.EventTextDelta, TextDelta: "done"}, {Type: llm.EventMessageStop, StopReason: "end_turn"}}}, nil
}

// Production host callback, real gRPC transport, real WorkerServer receive loop,
// and production history capabilities; no direct streamHistory.deliver shortcut.
func TestHistoryWorkerTransport(t *testing.T) {
	p := &historyTransportProvider{}
	ws := worker.NewWithFactories(func(*proto.StartTurn) (providers.Resolver, error) { return &echoResolver{prov: p}, nil }, nil)
	lis := bufconn.Listen(1 << 20)
	srv := grpc.NewServer()
	proto.RegisterWorkerServer(srv, ws)
	go func() { _ = srv.Serve(lis) }()
	defer srv.Stop()
	dial := func(context.Context) (*grpc.ClientConn, error) {
		return grpc.NewClient("passthrough:///history", grpc.WithContextDialer(func(ctx context.Context, _ string) (net.Conn, error) { return lis.DialContext(ctx) }), grpc.WithTransportCredentials(insecure.NewCredentials()))
	}
	cfg := cfgsvc.New("", config.Config{LocusMode: "open_only"}, secrets.NewMemory())
	r := worker.NewWorkerRunnerWithDial(&recordingHistory{}, cfg, newTestBroker(), dial)
	// Tool execution reads the authoritative host profile, as in production.
	r.(worker.ProfileReaderSetter).SetProfileReader(func(id string) agent.Profile {
		if id != "active" {
			t.Errorf("profile read for unexpected conversation %q", id)
		}
		return agent.Profile{Name: "developer"}
	})
	var mu sync.Mutex
	var queries []conversation.HistoryQuery
	r.(worker.HistorySetter).SetHistory(conversation.HistoryReaderFunc(func(_ context.Context, id string, q conversation.HistoryQuery) ([]conversation.HistoryEntry, error) {
		if id != "active" {
			return nil, fmt.Errorf("wrong conversation %q", id)
		}
		mu.Lock()
		queries = append(queries, q)
		mu.Unlock()
		if q.Query == "error" {
			return nil, fmt.Errorf("fixture history failure")
		}
		text := "search-marker"
		if q.TurnID != "" {
			text = "retrieve-marker"
		}
		return []conversation.HistoryEntry{{TurnID: "found-turn", Content: text}}, nil
	}))
	ctx, cancel := context.WithTimeout(t.Context(), 35*time.Second)
	defer cancel()
	_, err := r.RunTurn(ctx, runner.Request{ConversationID: "active", Input: "find then retrieve history", WorkDir: t.TempDir()}, &sinkCollector{}, nil, nil)
	if err != nil {
		t.Fatal(err)
	}
	p.mu.Lock()
	defer p.mu.Unlock()
	if len(p.requests) != 4 {
		t.Fatalf("model requests=%d", len(p.requests))
	}
	for i, want := range []string{"search-marker", "retrieve-marker", "fixture history failure"} {
		b, _ := json.Marshal(p.requests[i+1].Messages)
		if !strings.Contains(string(b), want) {
			t.Errorf("request %d missing %q: %s", i+2, want, b)
		}
	}
	mu.Lock()
	defer mu.Unlock()
	if len(queries) != 3 || queries[0].Query != "needle" || queries[1].TurnID != "found-turn" || queries[2].Query != "error" {
		t.Errorf("queries=%+v", queries)
	}
}
