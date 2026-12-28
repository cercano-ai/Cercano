package agent

import (
	"context"
	"encoding/json"
	"testing"

	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/llm"
)

// conditionalProbe is a tool whose presence is per-conversation, standing in
// for the budget review capabilities.
type conditionalProbe struct {
	name      string
	available map[string]bool
}

func (c *conditionalProbe) Name() string                      { return c.name }
func (c *conditionalProbe) Description() string               { return "probe" }
func (c *conditionalProbe) Permission() agenttools.Permission { return agenttools.PermR }
func (c *conditionalProbe) Schema() json.RawMessage           { return json.RawMessage(`{"type":"object"}`) }
func (c *conditionalProbe) AvailableFor(convID string) bool   { return c.available[convID] }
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
	names := []string{"budget_list", "budget_decide"}
	for _, name := range names {
		reg.MustRegister(&conditionalProbe{name: name, available: map[string]bool{"chat-a": true}})
	}
	if err := reg.Register(staticTool{name: "Read", tier: agenttools.PermR}); err != nil {
		t.Fatal(err)
	}

	normal := toolNames(buildCompactToolCatalog(reg, Profile{}, false, map[string]bool{}, "chat-a"))
	absent := toolNames(buildCompactToolCatalog(reg, Profile{}, false, map[string]bool{}, "chat-b"))
	if !normal["Read"] || !absent["Read"] {
		t.Fatal("static tool dropped")
	}
	unbound := toolNames(buildCompactToolCatalog(reg, Profile{}, false, map[string]bool{}, ""))
	tight := toolNames(buildCompactToolCatalog(reg, Profile{}, true, map[string]bool{}, "chat-a"))
	tightAbsent := toolNames(buildCompactToolCatalog(reg, Profile{}, true, map[string]bool{}, "chat-b"))
	dir := compactToolDirectory(reg, Profile{}, map[string]bool{}, "chat-b", false)
	for _, name := range names {
		if !normal[name] || !tight[name] {
			t.Errorf("%s missing from normal or tight catalog when present", name)
		}
		if absent[name] || unbound[name] || tightAbsent[name] || contains(dir, name) {
			t.Errorf("%s leaked into a catalog or directory where absent", name)
		}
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

func (s staticTool) Name() string                      { return s.name }
func (s staticTool) Description() string               { return "static" }
func (s staticTool) Permission() agenttools.Permission { return s.tier }
func (s staticTool) Schema() json.RawMessage           { return json.RawMessage(`{"type":"object"}`) }
func (s staticTool) Execute(_ context.Context, _ json.RawMessage) (*agenttools.Result, error) {
	return &agenttools.Result{Type: agenttools.ResultText, Text: "ok"}, nil
}
