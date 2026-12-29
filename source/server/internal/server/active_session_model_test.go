package server

import (
	"context"
	"encoding/json"
	"io"
	"reflect"
	"sync"
	"testing"
	"time"

	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/chatroute"
	cfgsvc "cercano/source/server/internal/hostsvc/config"
	"cercano/source/server/internal/hostsvc/providers"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/runner"
	"cercano/source/server/internal/secrets"
	"cercano/source/server/pkg/config"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc/metadata"
)

// activeModelResolver records the route behind every main-chat model request.
type activeModelResolver struct {
	providers.ComposableResolver
	provider *scriptedProvider
	mu       *sync.Mutex
	used     *[]string
}

type activeModelProvider struct {
	*scriptedProvider
	record func()
}

func (p activeModelProvider) StreamChat(ctx context.Context, req llm.ChatRequest) (llm.StreamReader, error) {
	p.record()
	return p.scriptedProvider.StreamChat(ctx, req)
}

func (r activeModelResolver) named(name string) inference.Provider {
	return activeModelProvider{r.provider, func() {
		r.mu.Lock()
		defer r.mu.Unlock()
		*r.used = append(*r.used, name)
	}}
}

func (r activeModelResolver) ResolveChatRoute(_ context.Context, route chatroute.Route) (inference.Provider, error) {
	return inference.WithTaskRoute(r.named(route.Model), config.TaskChat, config.Defaults().TaskAssignment(config.TaskChat), config.DestinationPrimary, route.Model), nil
}

type activeModelTool struct{ entered, proceed chan struct{} }

func (activeModelTool) Name() string                      { return "hold" }
func (activeModelTool) Description() string               { return "waits for the test" }
func (activeModelTool) Permission() agenttools.Permission { return agenttools.PermR }
func (activeModelTool) Schema() json.RawMessage           { return json.RawMessage(`{"type":"object"}`) }
func (h activeModelTool) Execute(ctx context.Context, _ json.RawMessage) (*agenttools.Result, error) {
	close(h.entered)
	select {
	case <-h.proceed:
		return &agenttools.Result{Type: agenttools.ResultText, Text: "held"}, nil
	case <-ctx.Done():
		return nil, ctx.Err()
	}
}

// The attached owner may change the chat model while its turn runs a tool. The
// tool continuation keeps the turn's model; the next turn uses the saved choice.
func TestOwnedSessionModelChangeDuringActiveTurn(t *testing.T) {
	for _, tc := range []struct {
		name          string
		before, after *chatroute.Route
		want          []string
	}{
		{"set", nil, &chatroute.Route{Profile: "saved", Model: "picked"}, []string{"normal", "normal", "picked"}},
		{"replace", &chatroute.Route{Profile: "saved", Model: "first"}, &chatroute.Route{Profile: "saved", Model: "picked"}, []string{"first", "first", "picked"}},
		{"follow", nil, &chatroute.Route{Tier: "premium"}, []string{"normal", "normal", "edited later"}},
		{"clear", &chatroute.Route{Profile: "saved", Model: "first"}, nil, []string{"first", "first", "normal"}},
	} {
		t.Run(tc.name, func(t *testing.T) {
			s, o := preparedTerminalOwner(t)
			text := func(v string) []llm.Block { return []llm.Block{{Type: llm.BlockText, Text: v}} }
			script := &scriptedProvider{caps: inference.Capabilities{SupportsTools: true}, scripts: [][]llm.Block{
				{{Type: llm.BlockToolUse, ToolUseID: "held", ToolName: "hold", ToolInput: json.RawMessage(`{}`)}},
				text("first done"), text("second done"),
			}}
			var mu sync.Mutex
			var used []string
			resolver := activeModelResolver{ComposableResolver: s.providerSvc, provider: script, mu: &mu, used: &used}
			s.SetCloudLLMProvider(resolver.named("normal"))
			s.providerSvc = resolver
			tool := activeModelTool{make(chan struct{}), make(chan struct{})}
			tools := agenttools.NewRegistry()
			if err := tools.Register(tool); err != nil {
				t.Fatal(err)
			}
			s.toolSvc.SetRegistry(tools)
			if tc.name == "follow" {
				// This fixture freezes its settings. Production does not.
				s.cfgSvc = cfgsvc.New("", config.Config{OpenRuntime: "synthetic"}, secrets.NewMemory())
			}
			s.inProcessRunner = runner.New(s.runnerDeps())

			client, _ := terminalTestClients(t, s, o.Host)
			ctx, cancel := context.WithTimeout(t.Context(), 15*time.Second)
			defer cancel()
			owner := metadata.AppendToOutgoingContext(ctx, "cercano-host-instance", o.Host, "cercano-conversation-id", o.Conversation, "cercano-ownership-epoch", o.Epoch, "cercano-terminal-attachment", "primary")
			attached, err := client.AttachConversation(owner, &pb.AttachConversationRequest{ConversationId: o.Conversation})
			if err != nil {
				t.Fatal(err)
			}
			if _, err := attached.Header(); err != nil {
				t.Fatal(err)
			}
			change := func(route *chatroute.Route) {
				t.Helper()
				req := &pb.SessionModelRequest{ConversationId: o.Conversation, Action: "clear"}
				if route != nil {
					req.Action, req.Profile, req.Model = "set", route.Profile, route.Model
					if route.Tier != "" {
						req.Action, req.Model = "follow", route.Tier
					}
				}
				if _, err := client.ChangeOwnedSessionModel(owner, req); err != nil {
					t.Fatal(err)
				}
			}
			turn := func(input string) error {
				stream, err := client.StreamProcessRequest(owner, &pb.ProcessRequestRequest{ConversationId: o.Conversation, Input: input})
				for err == nil {
					_, err = stream.Recv()
				}
				if err == io.EOF {
					return nil
				}
				return err
			}
			if tc.before != nil {
				change(tc.before)
			}
			done := make(chan error, 1)
			go func() { done <- turn("first") }()
			select {
			case <-tool.entered:
			case err := <-done:
				t.Fatalf("turn ended before its tool ran: %v", err)
			case <-ctx.Done():
				t.Fatal(ctx.Err())
			}
			premium := func(model string) {
				cfg := s.cfgSvc.Get()
				cfg.ActiveCloudProfile = "saved"
				cfg.CloudProfiles = []config.CloudProfile{{Name: "saved", Flavor: "chat_completions", TierOverrides: map[config.CostTier]string{config.CostPremium: model}}}
				if err := s.cfgSvc.Set(cfg); err != nil {
					t.Fatal(err)
				}
			}
			if tc.name == "follow" {
				premium("at choice")
			}
			change(tc.after)
			if tc.name == "follow" {
				premium("edited later")
			}
			select {
			case err := <-done:
				t.Fatalf("model change ended the active turn: %v", err)
			default:
			}
			close(tool.proceed)
			if err := <-done; err != nil {
				t.Fatal(err)
			}
			if err := turn("second"); err != nil {
				t.Fatal(err)
			}
			mu.Lock()
			defer mu.Unlock()
			if !reflect.DeepEqual(used, tc.want) {
				t.Fatalf("models used: got %v want %v", used, tc.want)
			}
		})
	}
}
