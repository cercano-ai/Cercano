package tools

import (
	"context"
	"reflect"
	"sort"
	"strings"
	"testing"

	"cercano/source/server/internal/capabilities"
	"cercano/source/server/internal/capabilities/agentadapter"
	"cercano/source/server/internal/capabilities/builtins"
	"cercano/source/server/internal/dispatch"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
)

type smallWindowRecordingProvider struct {
	textOnlyProvider
	requests []llm.ChatRequest
}

func (p *smallWindowRecordingProvider) StreamChat(ctx context.Context, req llm.ChatRequest) (llm.StreamReader, error) {
	p.requests = append(p.requests, req)
	return p.textOnlyProvider.StreamChat(ctx, req)
}

func TestRunAgenticDispatch_SmallWindowKeepsGrantedToolsAdvertised(t *testing.T) {
	caps := capabilities.NewRegistry(capabilities.Services{})
	builtins.Register(caps)
	registry := agentadapter.BuildAgentRegistry(caps, builtins.AgentAliases(), builtins.CapabilitySynonyms())
	svc := New(nil, nil, nil, nil)
	svc.SetRegistry(registry)
	svc.SetContextWindowResolver(func(string, bool) int { return 16384 })
	p := &smallWindowRecordingProvider{}
	result, err := svc.RunAgenticDispatch(t.Context(), dispatch.Spec{
		Mode: dispatch.Agentic, Task: "Edit the file.", Tools: []string{"Read", "Edit"}, MaxIterations: 1,
	}, inference.Selection{Provider: p}, "small-model")
	// A text-only answer to a write grant deliberately triggers the no-op guard.
	// Require that specific outcome rather than accepting an unrelated failure.
	if err == nil || !strings.Contains(err.Error(), "sub-agent failed validation") || !result.Suspicious || !strings.Contains(result.SuspicionReason, "Edit") {
		t.Fatalf("expected unused Edit validation failure, got result=%+v err=%v", result, err)
	}
	if len(p.requests) != 1 {
		t.Fatalf("provider requests = %d, want 1", len(p.requests))
	}
	var names []string
	for _, tool := range p.requests[0].Tools {
		names = append(names, tool.Name)
	}
	sort.Strings(names)
	if want := []string{"Edit", "Read"}; !reflect.DeepEqual(names, want) {
		t.Errorf("tools = %v, want %v", names, want)
	}
	if got := p.requests[0].MaxTokens; got != 4096 {
		t.Errorf("MaxTokens = %d, want 4096", got)
	}
}
