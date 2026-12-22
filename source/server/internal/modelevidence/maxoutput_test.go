package modelevidence

import (
	"context"
	"testing"

	"cercano/source/server/internal/modelmetadata"
)

// Anthropic's model documentation gives every current Claude model on the
// native Anthropic API a maximum output of at least 32,000 tokens (128K for
// every ID named in temperatureUnsupportedClaude except claude-mythos-preview,
// which has no published page; see docs/agent/model-default-updates.md).
// The shipped value is a deliberately conservative fixed 32,000 for the
// vendor's endpoint — never a per-model live lookup, and never evidence for a
// third-party gateway serving a model with a Claude name.
func TestShippedMaxOutputTokens(t *testing.T) {
	const anthropic = "https://api.anthropic.com"
	const openai = "https://api.openai.com/v1"
	for _, tt := range []struct {
		name, provider, base, model string
		want                        int
	}{
		{"fable 5.2", "anthropic", anthropic, "claude-fable-5-2", 32000},
		{"haiku 5.5", "anthropic", anthropic, "claude-haiku-5-5", 32000},
		{"opus 4.7", "anthropic", anthropic, "claude-opus-4-7", 32000},
		{"sonnet 5.5", "anthropic", anthropic, "claude-sonnet-5-5", 32000},
		{"mythos preview rides the vendor value", "anthropic", anthropic, "claude-mythos-preview", 32000},
		{"subscription route has no base URL", "anthropic", "", "claude-opus-5", 32000},
		{"case and space", "anthropic", anthropic, " Claude-Sonnet-5-5 ", 32000},
		{"non-claude name on the anthropic endpoint", "anthropic", anthropic, "some-model", 0},
		{"third-party gateway", "anthropic", "https://example.com/v1", "claude-haiku-5-5", 0},
		{"claude name on the openai host", "openai", openai, "claude-haiku-5-5", 0},
		{"openai model", "openai", openai, "gpt-6.2-sol", 0},
		{"empty model", "anthropic", anthropic, "", 0},
	} {
		t.Run(tt.name, func(t *testing.T) {
			id := modelmetadata.Identity{Provider: tt.provider, BaseURL: tt.base, Model: tt.model}
			if got := ShippedMaxOutputTokens(id); got != tt.want {
				t.Fatalf("ShippedMaxOutputTokens = %d, want %d", got, tt.want)
			}
			if got := New(nil).Resolve(context.Background(), id).MaxOutputTokens; got != tt.want {
				t.Fatalf("resolved MaxOutputTokens = %d, want %d", got, tt.want)
			}
		})
	}
}

// A malformed (negative) value must normalize to unknown, not survive as a
// bogus cap.
func TestMaxOutputTokensNormalized(t *testing.T) {
	e := modelmetadata.Evidence{MaxOutputTokens: -5}
	if got := e.Normalized().MaxOutputTokens; got != 0 {
		t.Fatalf("Normalized MaxOutputTokens = %d, want 0", got)
	}
	e = modelmetadata.Evidence{MaxOutputTokens: 32000}
	if got := e.Normalized().MaxOutputTokens; got != 32000 {
		t.Fatalf("Normalized MaxOutputTokens = %d, want 32000", got)
	}
}
