package contextmeter

import "testing"

func TestRefreshedClaudeWindows(t *testing.T) {
	for _, model := range []string{"claude-haiku-5-5", "claude-opus-5-5", "claude-fable-5-2", " CLAUDE-OPUS-5-5 ", "llama_server:online:claude-fable-5-2"} {
		if got := ModelWindowFor(model); got != (ModelWindow{Tokens: 1_000_000, Known: true}) {
			t.Errorf("ModelWindowFor(%q) = %+v, want {1000000 true}", model, got)
		}
	}
}

// Until official capacities can be verified, refreshed GPT names must not
// inherit the legacy, user-supplied Astra/Sol capacity by family resemblance.
func TestRefreshedGPTWindowsUnverified(t *testing.T) {
	for _, model := range []string{"gpt-6.1-terra", "gpt-6.2-sol", "gpt-6.2-astra"} {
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
