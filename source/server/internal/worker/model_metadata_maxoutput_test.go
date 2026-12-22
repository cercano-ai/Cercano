package worker

import (
	"testing"

	"cercano/source/server/internal/modelmetadata"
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
