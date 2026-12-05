package ui

import (
	"strings"
	"testing"

	"cercano/source/clients/cli/internal/theme"
	proto "cercano/source/server/pkg/proto"
)

func TestHeaderNumberedSlotsWithoutLocal(t *testing.T) {
	m := Model{styles: theme.NewStyles(theme.Cracker()), activeCloudProfile: "primary-account", primarySlotModel: "primary-model", lastModel: "last-served-cloud"}
	out := stripAnsiCSI(m.renderHeaderRight(120))
	if !strings.Contains(out, "1:primary-model") || !strings.Contains(out, "2:—") || strings.Contains(out, "3:") || strings.Contains(out, "last-served") {
		t.Fatalf("want configured primary, unconfigured secondary, and no local slot; got %q", out)
	}
}

func TestHeaderNumberedSlotsConfigTransport(t *testing.T) {
	stub, client := newScenario(t)
	stub.mu.Lock()
	stub.active = "legacy-active-not-primary"
	stub.routing = &proto.RoutingAssignments{Primary: "team-external", Secondary: "personal"}
	stub.mu.Unlock()
	msg := fetchConfigCmd(client)().(configLoadedMsg)
	if !msg.SlotsLoaded || msg.ActiveCloudProfile != "team-external" || msg.SecondaryCloudProfile != "personal" {
		t.Fatalf("routing assignments lost in config transport: %+v", msg)
	}
	m := Model{styles: theme.NewStyles(theme.Cracker()), openModel: "old-local", lastModel: "last-served"}
	updated, _ := m.Update(msg)
	m = updated.(Model)
	out := stripAnsiCSI(m.renderHeaderRight(120))
	if out != "1:team-opus │ 2:claude-sonnet-4" {
		t.Fatalf("unexpected slots: %q", out)
	}
	updated, _ = m.Update(configLoadedMsg{SlotsLoaded: true, ActiveCloudProfile: "personal", SecondaryCloudProfile: "team-external", PrimarySlotModel: "claude-opus-4", SecondarySlotModel: "team-sonnet", OpenModel: "qwen3:8b"})
	m = updated.(Model)
	out = stripAnsiCSI(m.renderHeaderRight(120))
	if out != "1:claude-opus-4 │ 2:team-sonnet │ 3:qwen3:8b" {
		t.Fatalf("unexpected swapped/local slots: %q", out)
	}
	updated, _ = m.Update(configLoadedMsg{Failed: true})
	if got := stripAnsiCSI(updated.(Model).renderHeaderRight(120)); got != out {
		t.Fatalf("failed refresh cleared slots: %q", got)
	}
	updated, _ = m.Update(configLoadedMsg{SlotsLoaded: true})
	if got := stripAnsiCSI(updated.(Model).renderHeaderRight(120)); got != "1:— │ 2:—" {
		t.Fatalf("removed slots remain: %q", got)
	}
}

// Matches the live configuration: secondary is redirected, not unconfigured.
func TestHeaderNumberedSlotsSecondaryRedirect(t *testing.T) {
	stub, client := newScenario(t)
	stub.mu.Lock()
	stub.routing = &proto.RoutingAssignments{Primary: "personal", SecondaryRedirect: "primary"}
	stub.mu.Unlock()
	msg := fetchConfigCmd(client)().(configLoadedMsg)
	m := Model{styles: theme.NewStyles(theme.Cracker())}
	updated, _ := m.Update(msg)
	if got := stripAnsiCSI(updated.(Model).renderHeaderRight(120)); got != "1:claude-opus-4 │ 2:claude-sonnet-4" {
		t.Fatalf("want resolved chat/dispatch models, got %q", got)
	}
}

// Vendor/transport namespaces are routing identity, not part of the model
// name a user recognizes. All numbered slots show the bare model name.
func TestHeaderNumberedSlotsStripVendorNamespace(t *testing.T) {
	m := Model{styles: theme.NewStyles(theme.Cracker()),
		primarySlotModel:   "zai-org/GLM-4.6",
		secondarySlotModel: "openai/gpt-6.1-sol",
		openModel:          "llama_server:catalog:glm-4.5-air-q4_k_m"}
	out := stripAnsiCSI(m.renderHeaderRight(200))
	if out != "1:GLM-4.6 │ 2:gpt-6.1-sol │ 3:glm-4.5-air-q4_k_m" {
		t.Fatalf("want bare model names without namespaces, got %q", out)
	}
}

func TestStripModelNamespace(t *testing.T) {
	cases := []struct{ in, want string }{
		{"", ""},                       // caller substitutes "—"
		{"gpt-6-astra", "gpt-6-astra"}, // bare name untouched
		{"zai-org/GLM-4.6", "GLM-4.6"}, // vendor namespace
		{"openrouter/deepseek/deepseek-r1", "deepseek-r1"}, // nested path
		{"/models/foo/bar.gguf", "bar.gguf"},               // local file path
		{"llama_server:catalog:glm-4.5-air-q4_k_m", "glm-4.5-air-q4_k_m"},
		{"mistralrs:catalog:gemini-ggml", "gemini-ggml"},
		{"qwen3-coder:latest", "qwen3-coder:latest"}, // Ollama tag: NOT stripped here
		{"claude-opus-4", "claude-opus-4"},
	}
	for _, tc := range cases {
		if got := stripModelNamespace(tc.in); got != tc.want {
			t.Errorf("stripModelNamespace(%q) = %q, want %q", tc.in, got, tc.want)
		}
	}
}
