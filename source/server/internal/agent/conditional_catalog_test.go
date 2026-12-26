package agent

import (
	"context"
	"encoding/json"
	"testing"

	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/llm"
)

// conditionalProbe is a tool whose presence is per-conversation, standing in
// for the budget_decide capability.
type conditionalProbe struct{ available map[string]bool }

func (c *conditionalProbe) Name() string                      { return "budget_decide" }
func (c *conditionalProbe) Description() string               { return "probe" }
func (c *conditionalProbe) Permission() agenttools.Permission   { return agenttools.PermR }
func (c *conditionalProbe) Schema() json.RawMessage            { return json.RawMessage(`{"type":"object"}`) }
func (c *conditionalProbe) AvailableFor(convID string) bool    { return c.available[convID] }
func (c *conditionalProbe) Execute(_ context.Context, _ json.RawMessage) (*agenttools.Result, error) {
	return &agenttools.Result{Type: agenttools.ResultText, Text: "ok"}, nil
}

func toolNames(catalog []llm.Tool) map[string]bool {
	out := map[string]bool{}
	for _, t := range catalog {
		out[t.Name] = true
	}
	return out
}

// A per-conversation conditional tool is in the catalog only for conversations
// where it reports itself available, in both the normal and tight-fallback
// catalogs, and never appears in the compact directory when absent.
func TestConditionalToolPresence(t *testing.T) {
	reg := agenttools.NewRegistry()
	probe := &conditionalProbe{available: map[string]bool{"chat-a": true}}
	if err := reg.Register(probe); err != nil {
		t.Fatal(err)
	}
	if err := reg.Register(staticTool{name: "Read", tier: agenttools.PermR}); err != nil {
		t.Fatal(err)
	}

	normal := toolNames(buildCompactToolCatalog(reg, Profile{}, false, map[string]bool{}, "chat-a"))
	if !normal["budget_decide"] || !normal["Read"] {
		t.Fatalf("available conditional tool missing from catalog: %v", normal)
	}
	absent := toolNames(buildCompactToolCatalog(reg, Profile{}, false, map[string]bool{}, "chat-b"))
	if absent["budget_decide"] {
		t.Fatal("absent conditional tool leaked into another conversation's catalog")
	}
	if !absent["Read"] {
		t.Fatal("static tool dropped")
	}
	unbound := toolNames(buildCompactToolCatalog(reg, Profile{}, false, map[string]bool{}, ""))
	if unbound["budget_decide"] {
		t.Fatal("conditional tool present without a conversation binding")
	}

	tight := toolNames(buildCompactToolCatalog(reg, Profile{}, true, map[string]bool{}, "chat-a"))
	if !tight["budget_decide"] {
		t.Fatal("conditional tool must stay in the tight fallback catalog when present")
	}
	tightAbsent := toolNames(buildCompactToolCatalog(reg, Profile{}, true, map[string]bool{}, "chat-b"))
	if tightAbsent["budget_decide"] {
		t.Fatal("conditional tool in tight catalog for a conversation where it is absent")
	}

	if dir := compactToolDirectory(reg, Profile{}, map[string]bool{}, "chat-b", false); contains(dir, "budget_decide") {
		t.Fatal("absent conditional tool listed in the compact tool directory")
	}
}

func contains(haystack, needle string) bool {
	return len(needle) > 0 && len(haystack) >= len(needle) && (func() bool {
		for i := 0; i+len(needle) <= len(haystack); i++ {
			if haystack[i:i+len(needle)] == needle {
				return true
			}
		}
		return false
	})()
}

type staticTool struct {
	name string
	tier agenttools.Permission
}

func (s staticTool) Name() string                     { return s.name }
func (s staticTool) Description() string              { return "static" }
func (s staticTool) Permission() agenttools.Permission { return s.tier }
func (s staticTool) Schema() json.RawMessage          { return json.RawMessage(`{"type":"object"}`) }
func (s staticTool) Execute(_ context.Context, _ json.RawMessage) (*agenttools.Result, error) {
	return &agenttools.Result{Type: agenttools.ResultText, Text: "ok"}, nil
}
