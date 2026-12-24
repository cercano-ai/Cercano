package server

import (
	"context"
	"testing"

	"cercano/source/server/internal/inference"
	"cercano/source/server/pkg/config"
)

type stubResolveProvider struct{ name string }

func (p stubResolveProvider) Name() string     { return p.name }
func (p stubResolveProvider) Capabilities() inference.Capabilities {
	return inference.Capabilities{}
}
func (p stubResolveProvider) Chat(ctx context.Context, req inference.Call) (inference.Result, error) {
	return inference.Result{}, nil
}
func (p stubResolveProvider) StreamChat(ctx context.Context, req inference.Call) (inference.Stream, error) {
	return nil, nil
}

// Post-locus: the main placement follows the configured provider set. A real
// primary cloud chain serves cloud (not a fallback); with no cloud profile
// configured the local runtime serves the primary placement as the set
// fallback; an empty set is a hard error.
func TestResolveMainProviderFollowsProviderSet(t *testing.T) {
	cloud := stubResolveProvider{"anthropic"}
	local := stubResolveProvider{"ollama"}

	mk := func(c, l inference.Provider) *Server {
		s, _ := newTestServer()
		// A wired local provider on a non-curated runtime needs an explicit model.
		conf := config.Config{OpenRuntime: "ollama"}
		conf.Models.SetOverride("ollama", conf.TaskAssignment(config.TaskChat).Quality.CapabilityTier(), "fixture-model")
		s.cfgSvc.Set(conf)
		if c != nil {
			s.providerSvc.SetCloudLLMProvider(c)
		}
		if l != nil {
			s.providerSvc.SetOpenLLMProvider(l)
		}
		return s
	}

	if p, isCloud, fb, err := mk(cloud, local).resolveMainProvider(); err != nil || !isCloud || fb || p.Name() != "anthropic" {
		t.Errorf("primary cloud chain: provider=%v isCloud=%v fallback=%v err=%v", p, isCloud, fb, err)
	}

	// The set's own chain handles failure at call time — an unwired local
	// runtime does not turn the cloud primary into a "fallback" label.
	if p, isCloud, fb, err := mk(cloud, nil).resolveMainProvider(); err != nil || !isCloud || fb || p.Name() != "anthropic" {
		t.Errorf("cloud primary, local absent: provider=%v isCloud=%v fallback=%v err=%v", p, isCloud, fb, err)
	}

	// No cloud profile configured → the local runtime is the configured
	// primary placement; serving it is placement, not a fallback.
	if p, isCloud, fb, err := mk(nil, local).resolveMainProvider(); err != nil || isCloud || fb || p.Name() != "ollama" {
		t.Errorf("local primary set: provider=%v isCloud=%v fallback=%v err=%v", p, isCloud, fb, err)
	}

	if _, _, _, err := mk(nil, nil).resolveMainProvider(); err == nil {
		t.Error("empty provider set should error")
	}
}

// A provider alone must not make an unconfigured non-curated runtime ready.
func TestResolveMainProviderUnconfiguredRuntimeNeedsModel(t *testing.T) {
	s, _ := newTestServer()
	s.cfgSvc.Set(config.Config{OpenRuntime: "ollama"})
	s.providerSvc.SetOpenLLMProvider(stubResolveProvider{"ollama"})
	if _, _, _, err := s.resolveMainProvider(); err == nil {
		t.Fatal("unconfigured runtime without a model should error")
	}

	// With a model override the local runtime serves the primary placement.
	conf := config.Config{OpenRuntime: "ollama"}
	conf.Models.SetOverride("ollama", conf.TaskAssignment(config.TaskChat).Quality.CapabilityTier(), "fixture-model")
	s.cfgSvc.Set(conf)
	p, isCloud, fb, err := s.resolveMainProvider()
	if err != nil || p == nil || isCloud || fb || p.Name() != "ollama" {
		t.Fatalf("local serves with model: provider=%v isCloud=%v fallback=%v err=%v", p, isCloud, fb, err)
	}

	// A real primary cloud chain covers the gap without any model configuration.
	s2, _ := newTestServer()
	s2.cfgSvc.Set(config.Config{OpenRuntime: "ollama"})
	s2.providerSvc.SetCloudLLMProvider(stubResolveProvider{"anthropic"})
	s2.providerSvc.SetOpenLLMProvider(stubResolveProvider{"ollama"})
	p, isCloud, fb, err = s2.resolveMainProvider()
	if err != nil || p == nil || !isCloud || fb || p.Name() != "anthropic" {
		t.Fatalf("cloud covers the gap: provider=%v isCloud=%v fallback=%v err=%v", p, isCloud, fb, err)
	}
}
