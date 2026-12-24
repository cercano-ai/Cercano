package server

import (
	"reflect"
	"testing"

	"cercano/source/server/pkg/config"
)

// TestRuntimeWantedModels pins the config→policy layer that feeds the
// engine-agnostic EnsureModelsPresent: each runtime contributes its configured
// default (the seed of its catalog/default path), and ollama — which manages its
// own model presence — wants nothing from this path. This is the ONE place a
// runtime name is inspected on the download-on-switch path; everything below
// (resolve + fetch) is uniform.
func TestRuntimeWantedModels(t *testing.T) {
	cfg := config.Config{
		LlamaServer: config.LlamaServerConfig{DefaultModel: "/models/qwen3.gguf"},
		MistralRS:   config.MistralRSConfig{DefaultModel: "mistralrs:catalog:qwen3-1.7b"},
	}

	cases := []struct {
		runtime string
		want    []string
	}{
		{"llama_server", []string{"/models/qwen3.gguf"}},
		{"mistralrs", []string{"mistralrs:catalog:qwen3-1.7b"}},
		{"ollama", nil},
		{"unknown", nil},
	}
	for _, c := range cases {
		got := runtimeWantedModels(cfg, c.runtime)
		if !reflect.DeepEqual(got, c.want) {
			t.Errorf("runtimeWantedModels(%q) = %v, want %v", c.runtime, got, c.want)
		}
	}
}

// TestRuntimeWantedModels_UnsetFallsBackToMostCapableTier proves a runtime
// with no explicit pin wants its most-capable tier's model (tier override →
// catalog default): the pin is optional, and the ensured/warm model is
// whatever the tier already resolves to.
func TestRuntimeWantedModels_UnsetFallsBackToMostCapableTier(t *testing.T) {
	cfg := config.Config{}
	cfg.Models.SetOverride("llama_server", config.TierMostCapable, "/models/qwen4.gguf")
	cfg.Models.SetOverride("mistralrs", config.TierMostCapable, "mistralrs:catalog:qwen3-14b")

	if got := runtimeWantedModels(cfg, "llama_server"); !reflect.DeepEqual(got, []string{"/models/qwen4.gguf"}) {
		t.Errorf("llama_server unpinned = %v, want [/models/qwen4.gguf]", got)
	}
	if got := runtimeWantedModels(cfg, "mistralrs"); !reflect.DeepEqual(got, []string{"mistralrs:catalog:qwen3-14b"}) {
		t.Errorf("mistralrs unpinned = %v, want [mistralrs:catalog:qwen3-14b]", got)
	}
	// No pin and no override: the curated catalog default for this machine's
	// RAM. Never nil — the value itself is pinned by the catalog tests.
	for _, runtime := range []string{"llama_server", "mistralrs"} {
		got := runtimeWantedModels(config.Config{}, runtime)
		if len(got) != 1 || got[0] == "" {
			t.Errorf("runtimeWantedModels(empty, %s) = %v, want one non-empty catalog ref", runtime, got)
		}
	}
	// Ollama manages its own model presence and has no catalog: wants nothing.
	if got := runtimeWantedModels(config.Config{}, "ollama"); got != nil {
		t.Errorf("ollama = %v, want nil", got)
	}
}
