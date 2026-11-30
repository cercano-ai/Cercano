package contextmeter

import "testing"

func TestRefreshedClaudeWindows(t *testing.T) {
	for _, model := range []string{"claude-haiku-5-5", "claude-opus-5-5", "claude-fable-5-2", " CLAUDE-OPUS-5-5 ", "llama_server:online:claude-fable-5-2"} {
		if got := ModelWindowFor(model); got != (ModelWindow{Tokens: 1_000_000, Known: true}) {
			t.Errorf("ModelWindowFor(%q) = %+v, want {1000000 true}", model, got)
		}
	}
}

// User-approved provisional inheritance is exact-ID policy, not provider verification.
func TestRefreshedGPTWindowsProvisional(t *testing.T) {
	for _, model := range []string{"gpt-6.2-sol", "gpt-6.2-astra", " GPT-6.2-SOL ", "llama_server:online:gpt-6.2-astra"} {
		if got := ModelWindowFor(model); got != (ModelWindow{Tokens: 1_050_000, Known: true}) {
			t.Errorf("ModelWindowFor(%q) = %+v, want {1050000 true}", model, got)
		}
	}
}

func TestRefreshedGPTWindowsUnknown(t *testing.T) {
	for _, model := range []string{"gpt-6.1-terra", "gpt-6.2-sol-preview", "gpt-6.2-astra-unverified"} {
		if got := ModelWindowFor(model); got != (ModelWindow{Tokens: 128_000, Known: false}) {
			t.Errorf("ModelWindowFor(%q) = %+v, want {128000 false}", model, got)
		}
	}
}

func TestRefreshedClaudeWindowsExactOnly(t *testing.T) {
	for _, model := range []string{"claude-opus-5-5-unverified", "claude-haiku-5-5-preview", "claude-fable-5-2-next", "claude-opus-4-7", "claude-sonnet-4-6"} {
		if got := ModelWindowFor(model); got != (ModelWindow{Tokens: 200_000, Known: true}) {
			t.Errorf("ModelWindowFor(%q) = %+v, want legacy {200000 true}", model, got)
		}
	}
}
