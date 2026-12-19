package modelevidence

import (
	"testing"

	"cercano/source/server/internal/modelmetadata"
	"cercano/source/server/pkg/config"
)

func TestRefreshedChatGPTTierVision(t *testing.T) {
	for _, model := range []string{"gpt-6.1-terra", "gpt-6.2-sol", "gpt-6.2-astra", "gpt-6.3-astra"} {
		t.Run(model, func(t *testing.T) {
			p := config.CloudProfile{Name: "account", Flavor: "responses", Route: "chatgpt"}
			if got := shippedEvidence(IdentityFor(p, model)).Vision; got != modelmetadata.VisionSupported {
				t.Fatalf("vision=%v", got)
			}
			p.BaseURL = "https://gateway.example/v1"
			if got := shippedEvidence(IdentityFor(p, model)).Vision; got != modelmetadata.VisionUnknown {
				t.Fatalf("gateway vision=%v", got)
			}
		})
	}
	p := config.CloudProfile{Name: "account", Flavor: "responses", Route: "chatgpt"}
	if got := shippedEvidence(IdentityFor(p, "gpt-6.3-astra-unverified")).Vision; got != modelmetadata.VisionUnknown {
		t.Fatalf("unverified suffix vision=%v", got)
	}
}

func TestAstra63SubscriptionEvidenceDoesNotSetLimits(t *testing.T) {
	p := config.CloudProfile{Name: "account", Flavor: "responses", Route: "chatgpt"}
	if got := shippedEvidence(IdentityFor(p, "gpt-6.3-astra")); got.Temperature != modelmetadata.TemperatureUnknown || got.ContextWindow != 0 {
		t.Fatalf("unexpected subscription evidence: %+v", got)
	}
}

func TestAstra63SubscriptionVisionDoesNotApplyToAPI(t *testing.T) {
	p := config.CloudProfile{Name: "api", Flavor: "responses", BaseURL: "https://api.openai.com/v1"}
	if got := shippedEvidence(IdentityFor(p, "gpt-6.3-astra")).Vision; got != modelmetadata.VisionUnknown {
		t.Fatalf("subscription vision leaked into API evidence: %v", got)
	}
}
