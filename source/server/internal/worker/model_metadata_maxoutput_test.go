package worker

import (
	"testing"

	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/modelevidence"
	"cercano/source/server/internal/modelmetadata"
	"cercano/source/server/pkg/config"
)

// MaxOutputTokens is shipped-only evidence: the wire deliberately does not
// carry it (see modelmetadata.Evidence). The worker must recompute it from the
// compiled-in shipped table for each entry's identity, so the route the
// worker's tool loop sees reports the same cap the host would have resolved.
func TestUnmarshalModelMetadataRecomputesShippedMaxOutput(t *testing.T) {
	anthropic := modelmetadata.Identity{Profile: "work", Provider: "anthropic", BaseURL: "https://api.anthropic.com", Model: "claude-fable-5-2"}
	gateway := modelmetadata.Identity{Profile: "gw", Provider: "anthropic", BaseURL: "https://example.com/v1", Model: "claude-fable-5-2"}
	snapshot := modelmetadata.Snapshot{
		{Identity: anthropic, Evidence: modelmetadata.Evidence{ContextWindow: 1000000, Vision: modelmetadata.VisionSupported, MaxOutputTokens: 32000}},
		{Identity: gateway, Evidence: modelmetadata.Evidence{ContextWindow: 200000}},
	}
	got := UnmarshalModelMetadata(MarshalModelMetadata(snapshot))
	ev, ok := got.Lookup(anthropic)
	if !ok || ev.MaxOutputTokens != 32000 {
		t.Fatalf("anthropic identity MaxOutputTokens = %d (found=%v), want 32000", ev.MaxOutputTokens, ok)
	}
	ev, ok = got.Lookup(gateway)
	if !ok || ev.MaxOutputTokens != 0 {
		t.Fatalf("gateway identity MaxOutputTokens = %d (found=%v), want 0 (unknown)", ev.MaxOutputTokens, ok)
	}
}

// The same recompute must cover the DeepInfra GLM entries: sub-agents run in
// the worker, and they are where the thinking-only cut-offs were recorded.
func TestUnmarshalModelMetadataRecomputesDeepInfraGLMMaxOutput(t *testing.T) {
	glm := modelmetadata.Identity{Profile: "deepinfra", BaseURL: "https://api.deepinfra.com/v1/openai", Model: "zai-org/GLM-5.3-Flash"}
	other := modelmetadata.Identity{Profile: "deepinfra", BaseURL: "https://api.deepinfra.com/v1/openai", Model: "deepseek-ai/DeepSeek-V4-Flash-0731"}
	snapshot := modelmetadata.Snapshot{
		{Identity: glm, Evidence: modelmetadata.Evidence{ContextWindow: 1048576, MaxOutputTokens: 32768}},
		{Identity: other, Evidence: modelmetadata.Evidence{ContextWindow: 163840}},
	}
	got := UnmarshalModelMetadata(MarshalModelMetadata(snapshot))
	if ev, ok := got.Lookup(glm); !ok || ev.MaxOutputTokens != 32768 {
		t.Fatalf("GLM identity MaxOutputTokens = %d (found=%v), want 32768", ev.MaxOutputTokens, ok)
	}
	if ev, ok := got.Lookup(other); !ok || ev.MaxOutputTokens != 0 {
		t.Fatalf("other DeepInfra model MaxOutputTokens = %d (found=%v), want 0 (unknown)", ev.MaxOutputTokens, ok)
	}
}

// End to end in the worker, without a network call: the host snapshot for the
// DeepInfra profile crosses the wire, the worker builds its real provider
// chain from it, and the route that the sub-agent tool loop asks for names the
// larger output cap. The tool loop reads exactly this route to set max_tokens
// (agent.perRequestOutputCap), so a GLM sub-agent request gets room to think.
func TestWorkerDeepInfraGLMRouteCarriesOutputCap(t *testing.T) {
	c := config.Defaults()
	c.LocusMode = "cloud_only"
	c.ActiveCloudProfile = "deepinfra"
	c.SecondaryCloudProfile = "deepinfra"
	c.CloudProfiles = []config.CloudProfile{{Name: "deepinfra", Flavor: "chat_completions", BaseURL: "https://api.deepinfra.com/v1/openai"}}
	p := c.CloudProfiles[0]
	models := []string{"zai-org/GLM-5.3-Flash", "zai-org/GLM-5.3", "deepseek-ai/DeepSeek-V4-Flash-0731"}
	var ids []modelmetadata.Identity
	for _, model := range models {
		ids = append(ids, modelevidence.IdentityFor(p, model))
	}
	evidence := UnmarshalModelMetadata(MarshalModelMetadata(modelevidence.New(nil).Snapshot(t.Context(), ids)))
	restored := ConfigFromSnapshot(SnapshotConfig(c, "", nil))
	r, err := buildWorkerProviders(t.Context(), restored, &fakeCredFetcher{tokens: map[string]string{"deepinfra": "k"}}, nil, nil, func(p config.CloudProfile, model string) modelmetadata.Evidence {
		ev, _ := evidence.Lookup(modelevidence.IdentityFor(p, model))
		return ev
	})
	if err != nil {
		t.Fatal(err)
	}
	for _, destination := range []config.Destination{config.DestinationPrimary, config.DestinationSecondary} {
		provider := r.Candidates().Destinations[destination].Provider
		if provider == nil {
			t.Fatalf("%s: no provider", destination)
		}
		for _, tc := range []struct {
			model string
			want  int
		}{{"zai-org/GLM-5.3-Flash", 32768}, {"zai-org/GLM-5.3", 32768}, {"deepseek-ai/DeepSeek-V4-Flash-0731", 0}} {
			route := inference.TargetForCall(provider, inference.Call{Model: tc.model})
			got, known := route.SupportedOutputCap()
			if got != tc.want || known != (tc.want > 0) {
				t.Errorf("%s %s: supported output cap = %d (known=%v), want %d (route %+v)", destination, tc.model, got, known, tc.want, route)
			}
		}
	}
}
