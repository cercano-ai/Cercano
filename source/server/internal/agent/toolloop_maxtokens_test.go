package agent

import (
	"testing"

	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/inference/profilechain"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/modelmetadata"
	"cercano/source/server/pkg/config"
)

// When MaxTokensPerTurn is unset (0), the loop must request the config default
// output budget — not the old bare 4096 literal, which truncated real files.
func TestToolLoop_DefaultMaxTokensPerTurn(t *testing.T) {
	prov := &mockProvider{
		scripts: [][]llm.Block{{{Type: llm.BlockText, Text: "hi"}}},
		caps:    inference.Capabilities{SupportsTools: true},
	}
	perms, _ := LoadPermissionStore(t.TempDir() + "/perms.yaml")

	if _, err := RunToolLoop(t.Context(), ToolLoopInput{
		Provider: prov, Registry: testDefaultRegistry(), Permissions: perms,
		UserInput: "x",
	}); err != nil {
		t.Fatal(err)
	}
	if len(prov.reqs) == 0 {
		t.Fatal("no request recorded")
	}
	if got := prov.reqs[0].MaxTokens; got != config.DefaultToolLoopMaxTokensPerTurn {
		t.Errorf("MaxTokens = %d, want default %d", got, config.DefaultToolLoopMaxTokensPerTurn)
	}
}

// An explicit MaxTokensPerTurn overrides the default.
func TestToolLoop_MaxTokensPerTurnOverride(t *testing.T) {
	prov := &mockProvider{
		scripts: [][]llm.Block{{{Type: llm.BlockText, Text: "hi"}}},
		caps:    inference.Capabilities{SupportsTools: true},
	}
	perms, _ := LoadPermissionStore(t.TempDir() + "/perms.yaml")

	if _, err := RunToolLoop(t.Context(), ToolLoopInput{
		Provider: prov, Registry: testDefaultRegistry(), Permissions: perms,
		UserInput: "x", MaxTokensPerTurn: 1234,
	}); err != nil {
		t.Fatal(err)
	}
	if got := prov.reqs[0].MaxTokens; got != 1234 {
		t.Errorf("MaxTokens = %d, want override 1234", got)
	}
}

// evidenceMockProvider is a mockProvider whose model evidence names a known
// maximum output, so profilechain.WithRoute (the REAL production wrapper)
// reports it on the route the loop resolves — not a test double setting the
// route fields directly.
type evidenceMockProvider struct {
	mockProvider
	maxOutput int
}

func (p *evidenceMockProvider) ModelEvidence(string) modelmetadata.Evidence {
	return modelmetadata.Evidence{MaxOutputTokens: p.maxOutput}
}

// capTargetProvider reports a known output cap directly through TargetFor,
// for the model named by routeModel — set it to something other than the
// requested model to exercise the stale-metadata guard. Unlike the wrapped
// chain it resolves no runtime context, so the test's ContextWindow survives
// into the clamp.
type capTargetProvider struct {
	mockProvider
	routeModel string
	maxOutput  int
}

func (p *capTargetProvider) TargetFor(model, tier string) llm.ServingRoute {
	return llm.ServingRoute{Provider: "cap", Model: p.routeModel, MaxOutputTokens: p.maxOutput, MaxOutputTokensKnown: p.maxOutput > 0}
}

// When the serving route positively reports the model's supported output cap
// (Anthropic models on the native API report 32,000), the FIRST request uses
// it in place of the 8192 default — the observed failure was claude-fable-5-2
// exhausting the full 8192 on thinking and producing no text. The existing
// bounds still apply: an explicit MaxTokensPerTurn keeps absolute precedence,
// and the ContextWindow/4 clamp still bounds small windows. A route whose cap
// is unknown, or that names a different model, keeps the 8192 default.
func TestToolLoop_FirstRequestUsesKnownRouteOutputCap(t *testing.T) {
	for _, tc := range []struct {
		name          string
		routeModel    string // capTargetProvider's route model; "" = real WithRoute chain
		maxOutput     int
		window        int
		explicit      int
		wantMaxTokens int
	}{
		// Through the REAL production wrapper (profilechain.WithRoute reading
		// ModelEvidence): the runtime context resolves claude-fable-5-2's 1M
		// window, so the clamp (250K) is a no-op and the route cap stands.
		{"known cap replaces the default", "", 32000, 200000, 0, 32000},
		// Direct TargetFor fixtures pin the bounds.
		{"small window still clamps the known cap", "claude-fable-5-2", 32000, 16384, 0, 4096},
		{"explicit override below the cap wins", "claude-fable-5-2", 32000, 200000, 1234, 1234},
		{"explicit override above the cap wins", "claude-fable-5-2", 32000, 200000, 40000, 40000},
		{"unknown cap keeps the default", "claude-fable-5-2", 0, 200000, 0, config.DefaultToolLoopMaxTokensPerTurn},
		{"stale route model keeps the default", "other-model", 32000, 200000, 0, config.DefaultToolLoopMaxTokensPerTurn},
	} {
		t.Run(tc.name, func(t *testing.T) {
			inner := mockProvider{
				scripts: [][]llm.Block{{{Type: llm.BlockText, Text: "hi"}}},
				caps:    inference.Capabilities{SupportsTools: true},
			}
			var prov inference.Provider
			var reqs *[]llm.ChatRequest
			if tc.routeModel == "" {
				p := &evidenceMockProvider{mockProvider: inner, maxOutput: tc.maxOutput}
				prov, reqs = profilechain.WithRoute(p, "profile", "cloud"), &p.reqs
			} else {
				p := &capTargetProvider{mockProvider: inner, routeModel: tc.routeModel, maxOutput: tc.maxOutput}
				prov, reqs = p, &p.reqs
			}
			perms, _ := LoadPermissionStore(t.TempDir() + "/perms.yaml")

			if _, err := RunToolLoop(t.Context(), ToolLoopInput{
				Provider: prov, Registry: testDefaultRegistry(), Permissions: perms,
				UserInput: "x", Model: "claude-fable-5-2",
				ContextWindow: tc.window, ContextWindowKnown: tc.window > 0,
				MaxTokensPerTurn: tc.explicit,
			}); err != nil {
				t.Fatal(err)
			}
			if len(*reqs) == 0 {
				t.Fatal("no request recorded")
			}
			if got := (*reqs)[0].MaxTokens; got != tc.wantMaxTokens {
				t.Errorf("MaxTokens = %d, want %d", got, tc.wantMaxTokens)
			}
		})
	}
}

// localTargetProvider mimics a managed local route (managedrouting boundRoute
// over a local runtime): TargetFor reports Destination "local" with NO context
// window and no output cap, because local runtime providers carry no scoped
// metadata. The loop copies that unknown window over the caller's resolved one
// each iteration; the per-request output cap must still clamp against the
// window the loop started with, not silently revert to the unclamped default.
type localTargetProvider struct{ mockProvider }

func (p *localTargetProvider) TargetFor(model, tier string) llm.ServingRoute {
	return llm.ServingRoute{Provider: "local-runtime", Destination: "local", Model: model}
}

func TestToolLoop_ManagedLocalRouteKeepsSmallWindowClamp(t *testing.T) {
	prov := &localTargetProvider{mockProvider: mockProvider{
		scripts: [][]llm.Block{{{Type: llm.BlockText, Text: "hi"}}},
		caps:    inference.Capabilities{SupportsTools: true},
	}}
	perms, _ := LoadPermissionStore(t.TempDir() + "/perms.yaml")

	if _, err := RunToolLoop(t.Context(), ToolLoopInput{
		Provider: prov, Registry: testDefaultRegistry(), Permissions: perms,
		UserInput: "x", Model: "glm-4.5-air",
		ContextWindow: 16384, ContextWindowKnown: true,
	}); err != nil {
		t.Fatal(err)
	}
	if len(prov.reqs) == 0 {
		t.Fatal("no request recorded")
	}
	if got, want := prov.reqs[0].MaxTokens, 4096; got != want {
		t.Errorf("MaxTokens = %d, want the 16384/4 clamp %d even when the local route reports no window", got, want)
	}
}

func TestToolLoop_TightFallbackBoundsOutputForSmallContext(t *testing.T) {
	prov := &mockProvider{
		scripts: [][]llm.Block{{{Type: llm.BlockText, Text: "hi"}}},
		caps:    inference.Capabilities{SupportsTools: true},
	}
	perms, _ := LoadPermissionStore(t.TempDir() + "/perms.yaml")

	if _, err := RunToolLoop(t.Context(), ToolLoopInput{
		Provider: prov, Registry: testDefaultRegistry(), Permissions: perms,
		UserInput: "x", ContextWindow: 16384, TightContextFallback: true,
	}); err != nil {
		t.Fatal(err)
	}
	if got, want := prov.reqs[0].MaxTokens, 4096; got != want {
		t.Errorf("MaxTokens = %d, want tight-fallback limit %d", got, want)
	}
}

// Regression: a sub-agent on a small local model must not reserve a
// cloud-sized output budget. Observed in the field on glm-4.5-air, where an
// 8192 reserve inside a 16384 window left too little room and every dispatch
// died in preflight with context_overflow before sending a token.
func TestToolLoop_SmallWindowClampsOutputReserve(t *testing.T) {
	for _, tc := range []struct {
		name          string
		window        int
		bareRegistry  bool
		wantMaxTokens int
	}{
		{"local 16k clamps to quarter window", 16384, false, 4096},
		// Uses a bare registry: the full tool catalog alone exceeds a 2K window,
		// so only an empty catalog isolates the reserve floor from schema size.
		{"tiny window keeps usable floor", 2048, true, 1024},
		{"cloud window keeps full default", 200000, false, config.DefaultToolLoopMaxTokensPerTurn},
		{"unresolved window keeps default", 0, false, config.DefaultToolLoopMaxTokensPerTurn},
	} {
		t.Run(tc.name, func(t *testing.T) {
			prov := &mockProvider{
				scripts: [][]llm.Block{{{Type: llm.BlockText, Text: "hi"}}},
				caps:    inference.Capabilities{SupportsTools: true},
			}
			perms, _ := LoadPermissionStore(t.TempDir() + "/perms.yaml")
			reg := testDefaultRegistry()
			if tc.bareRegistry {
				reg = agenttools.NewRegistry()
			}

			if _, err := RunToolLoop(t.Context(), ToolLoopInput{
				Provider: prov, Registry: reg, Permissions: perms,
				UserInput: "x", ContextWindow: tc.window, ContextWindowKnown: tc.window > 0,
			}); err != nil {
				t.Fatal(err)
			}
			if len(prov.reqs) == 0 {
				t.Fatal("no request recorded")
			}
			if got := prov.reqs[0].MaxTokens; got != tc.wantMaxTokens {
				t.Errorf("MaxTokens = %d, want %d (window=%d)", got, tc.wantMaxTokens, tc.window)
			}
		})
	}
}
