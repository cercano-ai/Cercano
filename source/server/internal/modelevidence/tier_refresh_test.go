package modelevidence

import (
	"cercano/source/server/internal/modelmetadata"
	"cercano/source/server/pkg/config"
	"testing"
)

func TestRefreshedChatGPTTierVision(t *testing.T) {
	for _, model := range []string{"gpt-6.1-terra", "gpt-6.2-sol", "gpt-6.2-astra"} {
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
	if got := shippedEvidence(IdentityFor(p, "gpt-6.2-astra-unverified")).Vision; got != modelmetadata.VisionUnknown {
		t.Fatalf("unverified suffix vision=%v", got)
	}
}
