package modelevidence

import (
	"context"
	"testing"

	"cercano/source/server/internal/modelmetadata"
)

// Anthropic documents these models as returning a 400 for a non-default
// temperature on every request. Anything else stays unknown, so the adapter
// still sends the value and relies on its retry.
func TestShippedTemperatureEvidence(t *testing.T) {
	const anthropic = "https://api.anthropic.com"
	const openai = "https://api.openai.com/v1"
	for _, tt := range []struct {
		name, provider, base, model string
		want                        modelmetadata.Temperature
	}{
		{"openai sol", "openai", openai, "gpt-6.2-sol", modelmetadata.TemperatureUnsupported},
		{"openai astra", "openai", openai, "gpt-6.2-astra", modelmetadata.TemperatureUnsupported},
		{"openai terra is not in the guide", "openai", openai, "gpt-6.1-terra", modelmetadata.TemperatureUnknown},
		{"openai older model", "openai", openai, "gpt-6.1-sol", modelmetadata.TemperatureUnknown},
		{"openai name on a gateway", "openai", "https://example.com/v1", "gpt-6.2-sol", modelmetadata.TemperatureUnknown},
		{"chatgpt backend host", "openai", "https://chatgpt.com/backend-api/codex", "gpt-6.2-sol", modelmetadata.TemperatureUnknown},
		{"haiku 5.5", "anthropic", anthropic, "claude-haiku-5-5", modelmetadata.TemperatureUnsupported},
		{"opus 5.5", "anthropic", anthropic, "claude-opus-5-5", modelmetadata.TemperatureUnsupported},
		{"fable 5.2", "anthropic", anthropic, "claude-fable-5-2", modelmetadata.TemperatureUnsupported},
		{"opus 4.7", "anthropic", anthropic, "claude-opus-4-7", modelmetadata.TemperatureUnsupported},
		{"subscription route has no base URL", "anthropic", "", "claude-opus-5", modelmetadata.TemperatureUnsupported},
		{"case and space", "anthropic", anthropic, " Claude-Sonnet-5-5 ", modelmetadata.TemperatureUnsupported},
		{"older model", "anthropic", anthropic, "claude-haiku-4-5", modelmetadata.TemperatureUnknown},
		{"unverified suffix", "anthropic", anthropic, "claude-haiku-5-5-preview", modelmetadata.TemperatureUnknown},
		{"third-party gateway", "anthropic", "https://example.com/v1", "claude-haiku-5-5", modelmetadata.TemperatureUnknown},
		{"claude name on the openai host", "openai", openai, "claude-haiku-5-5", modelmetadata.TemperatureUnknown},
		{"empty model", "anthropic", anthropic, "", modelmetadata.TemperatureUnknown},
	} {
		t.Run(tt.name, func(t *testing.T) {
			id := modelmetadata.Identity{Provider: tt.provider, BaseURL: tt.base, Model: tt.model}
			if got := ShippedTemperature(id); got != tt.want {
				t.Fatalf("ShippedTemperature = %v, want %v", got, tt.want)
			}
			if got := New(nil).Resolve(context.Background(), id).Temperature; got != tt.want {
				t.Fatalf("resolved temperature = %v, want %v", got, tt.want)
			}
		})
	}
}

// The OpenAI guide covers the API. The ChatGPT subscription backend is a
// different endpoint, so its identity stays unknown and keeps today's
// send-then-retry behavior.
func TestShippedTemperatureLeavesChatGPTRouteUnknown(t *testing.T) {
	id := modelmetadata.Identity{Provider: "openai", Route: "chatgpt", Model: "gpt-6.2-sol"}
	if got := ShippedTemperature(id); got != modelmetadata.TemperatureUnknown {
		t.Fatalf("ShippedTemperature = %v, want unknown", got)
	}
}
