package inference

import (
	"context"
	"strings"
	"testing"

	"cercano/source/server/internal/llm"
	"cercano/source/server/pkg/config"
)

type stubLLM struct{ n string }

func (s stubLLM) Name() string             { return s.n }
func (stubLLM) Capabilities() Capabilities { return Capabilities{} }
func (stubLLM) Chat(context.Context, llm.ChatRequest) (llm.ChatResponse, error) {
	return llm.ChatResponse{}, nil
}
func (stubLLM) StreamChat(context.Context, llm.ChatRequest) (llm.StreamReader, error) {
	return nil, nil
}

// Local-classified work prefers the local runtime whenever it is part of the
// configured provider set, regardless of role.
func TestSelectPrefersLocalRuntimeWhenPresent(t *testing.T) {
	local := stubLLM{"local"}
	cloud := stubLLM{"cloud"}
	for _, role := range []Role{RoleMain, RoleCoproc} {
		sel, err := Select(role, Tiers{Cloud: cloud, Open: local})
		if err != nil {
			t.Fatal(err)
		}
		if sel.IsCloud || sel.Provider.Name() != "local" {
			t.Fatalf("role %v must run local when it is in the set, got %+v", role, sel)
		}
	}
}

func TestSelectFallbackNotice(t *testing.T) {
	cloud := stubLLM{"cloud"}
	// local runtime absent -> the set's chain crosses to cloud, with a notice.
	sel, err := Select(RoleCoproc, Tiers{Cloud: cloud, Open: nil})
	if err != nil {
		t.Fatal(err)
	}
	if !sel.FellBack || !sel.IsCloud {
		t.Fatalf("expected cloud fallback, got %+v", sel)
	}
	if !strings.Contains(sel.Notice, "local runtime unavailable") {
		t.Fatalf("missing fallback notice: %q", sel.Notice)
	}
}

func TestSelectNoProviderErrors(t *testing.T) {
	if _, err := Select(RoleCoproc, Tiers{}); err == nil {
		t.Fatal("expected error when no provider is available")
	}
}

func TestSelectMainFallbackNotice(t *testing.T) {
	cloud := stubLLM{"cloud"}
	// no local runtime, RoleMain -> fall back to cloud; notice labels the work.
	sel, err := Select(RoleMain, Tiers{Cloud: cloud, Open: nil})
	if err != nil {
		t.Fatal(err)
	}
	if !sel.FellBack || !sel.IsCloud {
		t.Fatalf("expected cloud fallback for main role, got %+v", sel)
	}
	if !strings.Contains(sel.Notice, "(main work)") {
		t.Fatalf("missing main fallback notice: %q", sel.Notice)
	}
}

func TestSelectDestinationPrimaryFallsBackToLocalWhenCloudConfigured(t *testing.T) {
	// The primary set is cloud-first: with a cloud chain configured, a local
	// runtime covers its absence and the wrap is flagged as a fallback.
	cfg := config.Defaults()
	cfg.ActiveCloudProfile = "primary"
	sel, err := SelectDestination(config.DestinationPrimary, Tiers{Open: stubLLM{"local"}, Cloud: nil, DeveloperConfig: &cfg})
	if err != nil {
		t.Fatal(err)
	}
	if sel.IsCloud || !sel.FellBack {
		t.Fatalf("expected fallback to local runtime, got %+v", sel)
	}
	if !strings.Contains(sel.Notice, "primary cloud unavailable") {
		t.Fatalf("missing primary fallback notice: %q", sel.Notice)
	}
}

func TestSelectDestinationPrimaryLocalSetIsPlacementNotFallback(t *testing.T) {
	// A provider set with no cloud entry makes the local runtime the
	// configured primary placement — serving it must not be flagged as
	// fallback, or the startup wrapper would spuriously re-wrap it.
	cfg := config.Defaults()
	cfg.CloudProfiles = nil
	sel, err := SelectDestination(config.DestinationPrimary, Tiers{Open: stubLLM{"local"}, Cloud: nil, DeveloperConfig: &cfg})
	if err != nil {
		t.Fatal(err)
	}
	if sel.IsCloud || sel.FellBack || sel.Notice != "" {
		t.Fatalf("want plain local placement, got %+v", sel)
	}
}

func TestSelectDestinationPrimaryCloudConfiguredPrefersCloud(t *testing.T) {
	// With a cloud chain configured, the cloud entry serves first; the set's
	// chain covers its failure.
	cfg := config.Defaults()
	cfg.ActiveCloudProfile = "primary"
	sel, err := SelectDestination(config.DestinationPrimary, Tiers{Open: stubLLM{"local"}, Cloud: stubLLM{"cloud"}, DeveloperConfig: &cfg})
	if err != nil {
		t.Fatal(err)
	}
	if !sel.IsCloud || sel.FellBack {
		t.Fatalf("want cloud placement, got %+v", sel)
	}
}
