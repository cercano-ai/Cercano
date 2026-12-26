package agent

import (
	"context"
	"strings"
	"testing"

	"cercano/source/server/internal/dispatch"
	"cercano/source/server/internal/inference"
	"cercano/source/server/pkg/config"
)

// TestCoprocDispatchPrimaryServesOnCloudEntry verifies that a primary set whose
// first entry is a real cloud provider serves the coproc on that entry.
func TestCoprocDispatchPrimaryServesOnCloudEntry(t *testing.T) {
	local := &fakeLLMProvider{name: "ollama", out: "local response"}
	cloud := &fakeLLMProvider{name: "anthropic", out: "cloud response"}
	a := newDispatchCoprocAgent(local, cloud)

	r, err := a.ProcessRequest(context.Background(), &Request{Input: "hello", Coproc: true})
	if err != nil {
		t.Fatalf("unexpected error: %v", err)
	}
	if r.RoutingMetadata.ModelName != "anthropic" {
		t.Errorf("ModelName=%q, want %q", r.RoutingMetadata.ModelName, "anthropic")
	}
	if !r.RoutingMetadata.IsCloud {
		t.Error("IsCloud=false, want true for cloud primary entry")
	}
	if r.RoutingMetadata.Confidence != 1.0 {
		t.Errorf("Confidence=%v, want 1.0", r.RoutingMetadata.Confidence)
	}
	if r.Output == "" {
		t.Error("Output is empty")
	}
}

// TestLegacyOneShotAssignedPrimaryUsesCloud verifies the saved Primary assignment
// resolves to the primary set's cloud entry when present.
func TestLegacyOneShotAssignedPrimaryUsesCloud(t *testing.T) {
	local := &fakeLLMProvider{name: "ollama", out: "local response"}
	cloud := &fakeLLMProvider{name: "anthropic", out: "cloud response"}
	a := newDispatchCoprocAgent(local, cloud)

	r, err := a.ProcessRequest(context.Background(), &Request{Input: "hello", Coproc: true})
	if err != nil {
		t.Fatalf("unexpected error: %v", err)
	}
	if !r.RoutingMetadata.IsCloud {
		t.Errorf("saved Primary assignment should use cloud")
	}
	if r.RoutingMetadata.ModelName != "anthropic" {
		t.Errorf("ModelName=%q, want %q", r.RoutingMetadata.ModelName, "anthropic")
	}
}

// TestCoprocDispatchFallbackNotice verifies that a fallback sets the Notice.
func TestCoprocDispatchFallbackNotice(t *testing.T) {
	// No cloud entry in the primary set → the set's own chain runs on the local
	// runtime and the caller must be told it is not on the configured primary.
	local := &fakeLLMProvider{name: "ollama", out: "local response"}
	a := newDispatchCoprocAgent(local, nil)

	r, err := a.ProcessRequest(context.Background(), &Request{Input: "hello", Coproc: true})
	if err != nil {
		t.Fatalf("unexpected error: %v", err)
	}
	if !strings.Contains(r.Notice, "primary cloud unavailable") {
		t.Errorf("Notice missing expected text: %q", r.Notice)
	}
	if r.RoutingMetadata.IsCloud {
		t.Error("IsCloud=true, want false for local runtime fallback")
	}
}

// TestCoprocDispatchNoProviderError verifies a hard error when no provider available.
func TestCoprocDispatchNoProviderError(t *testing.T) {
	eng := dispatch.NewEngine(func() dispatch.Providers { return dispatch.Providers{} }, nil)
	eng.SetModelFor(func(isCloud bool, _ config.Tier) string { return "local-model" })

	a := NewAgent(&fakeCoprocRouter{providers: map[string]TurnRunner{}}, nil)
	a.SetDispatchEngine(eng)

	_, err := a.ProcessRequest(context.Background(), &Request{Input: "hello", Coproc: true})
	if err == nil {
		t.Fatal("expected error when no provider available")
	}
	if !strings.Contains(err.Error(), "destination secondary unavailable") {
		t.Errorf("unexpected error message: %v", err)
	}
}

// TestCoprocDispatchModelOverride verifies ModelOverride reflected in RoutingMetadata.ModelName.
func TestCoprocDispatchModelOverride(t *testing.T) {
	local := &fakeLLMProvider{name: "ollama", out: "local response"}
	a := newDispatchCoprocAgent(local, nil)

	const override = "my-special-model"
	r, err := a.ProcessRequest(context.Background(), &Request{
		Input:         "hello",
		Coproc:        true,
		ModelOverride: override,
	})
	if err != nil {
		t.Fatalf("unexpected error: %v", err)
	}
	if r.RoutingMetadata.ModelName != override {
		t.Errorf("ModelName=%q, want %q (ModelOverride not reflected)", r.RoutingMetadata.ModelName, override)
	}
}

// TestCoprocDispatchNoEngine verifies a clear error when engine not configured.
func TestCoprocDispatchNoEngine(t *testing.T) {
	a := NewAgent(&fakeCoprocRouter{providers: map[string]TurnRunner{}}, nil)
	// Deliberately do NOT call SetDispatchEngine.

	_, err := a.ProcessRequest(context.Background(), &Request{Input: "hello", Coproc: true})
	if err == nil {
		t.Fatal("expected error when engine not configured")
	}
	if !strings.Contains(err.Error(), "co-processor dispatch engine not configured") {
		t.Errorf("unexpected error: %v", err)
	}
}

// TestCoprocDispatchTokensPopulated verifies input/output token counts propagate.
func TestCoprocDispatchTokensPopulated(t *testing.T) {
	local := &fakeLLMProvider{name: "ollama", out: "some output"}
	a := newDispatchCoprocAgent(local, nil)

	r, err := a.ProcessRequest(context.Background(), &Request{Input: "hello", Coproc: true})
	if err != nil {
		t.Fatalf("unexpected error: %v", err)
	}
	if r.InputTokens == 0 || r.OutputTokens == 0 {
		t.Errorf("tokens not propagated: input=%d output=%d", r.InputTokens, r.OutputTokens)
	}
}

func TestLegacyOneShotUsesDefaultDispatchClass(t *testing.T) {
	local := &fakeLLMProvider{name: "local", out: "local"}
	secondary := &fakeLLMProvider{name: "secondary", out: "secondary"}
	eng := dispatch.NewEngine(func() dispatch.Providers {
		return dispatch.Providers{Open: local, Destinations: map[config.Destination]inference.Candidate{config.DestinationSecondary: {Provider: secondary, IsCloud: true}}}
	}, nil)
	eng.SetDestinationModelFor(func(sel inference.Selection, tier config.Tier) string {
		if tier != config.TierEveryday {
			t.Errorf("tier=%s", tier)
		}
		return sel.Provider.Name()
	})
	a := NewAgent(&fakeCoprocRouter{}, nil)
	a.SetDispatchEngine(eng)
	res, err := a.ProcessRequest(context.Background(), &Request{Input: "fixture", Coproc: true})
	if err != nil {
		t.Fatal(err)
	}
	if res.RoutingMetadata.ModelName != "secondary" || !res.RoutingMetadata.IsCloud {
		t.Fatalf("legacy request bypassed Default dispatch: %+v", res)
	}
}
