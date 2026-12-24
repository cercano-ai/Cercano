package agent

import (
	"context"
	"strings"
	"testing"

	"cercano/source/server/internal/dispatch"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
	"cercano/source/server/pkg/config"
)

// fakeLLMProvider is a minimal inference.Provider for dispatch engine tests.
type fakeLLMProvider struct {
	name string
	out  string
}

func (f *fakeLLMProvider) Name() string                         { return f.name }
func (f *fakeLLMProvider) Capabilities() inference.Capabilities { return inference.Capabilities{} }
func (f *fakeLLMProvider) Chat(_ context.Context, req llm.ChatRequest) (llm.ChatResponse, error) {
	return llm.ChatResponse{
		Blocks:       []llm.Block{{Type: llm.BlockText, Text: f.out}},
		InputTokens:  1,
		OutputTokens: 1,
	}, nil
}
func (f *fakeLLMProvider) StreamChat(context.Context, llm.ChatRequest) (llm.StreamReader, error) {
	return nil, nil
}

// newDispatchCoprocAgent builds an Agent with a dispatch.Engine backed by fake
// llm.Providers. openModel/cloudModel are the model name strings returned by
// SetModelFor (they appear in RoutingMetadata.ModelName). A nil local or cloud
// provider means that tier is absent.
func newDispatchCoprocAgent(localProv, cloudProv *fakeLLMProvider) *Agent {
	var openModel, cloudModel string
	if localProv != nil {
		openModel = localProv.name
	}
	if cloudProv != nil {
		cloudModel = cloudProv.name
	}

	var dLocal, dCloud inference.Provider
	if localProv != nil {
		dLocal = localProv
	}
	if cloudProv != nil {
		dCloud = cloudProv
	}

	// This fixture explicitly assigns Default dispatch to Primary so the
	// fallback behavior exercises Primary policy, not retired Coproc policy.
	routing := config.Config{TaskAssignments: map[config.Task]config.TaskAssignment{config.TaskDispatch: {Destination: config.DestinationPrimary, Quality: config.CostPremium}}}
	eng := dispatch.NewEngine(func() dispatch.Providers {
		return dispatch.Providers{Open: dLocal, Cloud: dCloud, TaskFor: routing.TaskAssignment}
	}, nil)
	eng.SetModelFor(func(isCloud bool, _ config.Tier) string {
		if isCloud {
			return cloudModel
		}
		return openModel
	})

	// Agent still needs a Router (for non-coproc paths); use a stub.
	a := NewAgent(&fakeCoprocRouter{providers: map[string]TurnRunner{}}, nil)
	a.SetDispatchEngine(eng)
	return a
}

// fakeCoprocRouter satisfies the Router interface for test Agents that only
// exercise the coproc path (router not touched by processCoproc).
type fakeCoprocRouter struct{ providers map[string]TurnRunner }

func (r *fakeCoprocRouter) ClassifyIntent(req *Request) (Intent, error) {
	return IntentChat, nil
}
func (r *fakeCoprocRouter) SelectProvider(req *Request, i Intent) (TurnRunner, error) {
	return nil, nil
}
func (r *fakeCoprocRouter) Tiers() Tiers {
	return Tiers{Open: r.providers["OpenModel"], Cloud: r.providers["CloudModel"]}
}

func TestCoprocRoutesByProviderSet(t *testing.T) {
	ctx := context.Background()

	// Primary entry (cloud) present → the primary entry serves.
	r, err := newDispatchCoprocAgent(
		&fakeLLMProvider{name: "ollama", out: "local-out"},
		&fakeLLMProvider{name: "anthropic", out: "cloud-out"},
	).ProcessRequest(ctx, &Request{Input: "x", Coproc: true})
	if err != nil || r.RoutingMetadata.ModelName != "anthropic" || !r.RoutingMetadata.IsCloud {
		t.Errorf("primary coproc with cloud entry: %+v err=%v", r.RoutingMetadata, err)
	}
}

func TestCoprocLocalRuntimeServesWhenCloudAbsent(t *testing.T) {
	// cloud entry is absent → the set's own chain falls back to the local runtime.
	r, err := newDispatchCoprocAgent(
		&fakeLLMProvider{name: "ollama", out: "local-out"},
		nil,
	).ProcessRequest(context.Background(), &Request{Input: "x", Coproc: true})
	if err != nil || r.RoutingMetadata.ModelName != "ollama" || r.RoutingMetadata.IsCloud {
		t.Errorf("coproc with only local runtime: %+v err=%v", r.RoutingMetadata, err)
	}
}

func TestCoprocPrimaryCloudAbsentRunsLocalWithNotice(t *testing.T) {
	// no cloud entry in the primary set → the set's own chain runs on the local
	// runtime, and the caller must be told (non-empty Notice).
	r, err := newDispatchCoprocAgent(
		&fakeLLMProvider{name: "ollama", out: "local-out"},
		nil,
	).ProcessRequest(context.Background(), &Request{Input: "x", Coproc: true})
	if err != nil {
		t.Fatalf("fallback to local unexpected error: %v", err)
	}
	if r.RoutingMetadata.IsCloud {
		t.Errorf("fallback: expected IsCloud=false, got %+v", r.RoutingMetadata)
	}
	if r.Notice == "" {
		t.Errorf("fallback: expected non-empty Notice, got empty (caller won't know it fell back)")
	}
	if !strings.Contains(r.Notice, "primary cloud unavailable") {
		t.Errorf("fallback: Notice missing expected text: %q", r.Notice)
	}
}
