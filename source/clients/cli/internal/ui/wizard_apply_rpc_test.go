package ui

import (
	"context"
	"path/filepath"
	"strings"
	"sync"
	"testing"

	"cercano/source/clients/cli/internal/theme"
	"cercano/source/clients/cli/internal/wizard"
	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
)

// wizardApplyRPCStub is a recording agent for the apply-RPC scoping tests:
// it owns only the sparse config the wizard is allowed to touch, records
// every UpdateConfig, and reports credentials disabled.
type wizardApplyRPCStub struct {
	proto.UnimplementedAgentServer
	mu         sync.Mutex
	modelTiers map[string]string
	updates    []*proto.UpdateConfigRequest
}

func newApplyRPCStub() *wizardApplyRPCStub {
	return &wizardApplyRPCStub{modelTiers: map[string]string{}}
}

func (s *wizardApplyRPCStub) GetConfig(context.Context, *proto.GetConfigRequest) (*proto.GetConfigResponse, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	tiers := map[string]string{}
	for k, v := range s.modelTiers {
		tiers[k] = v
	}
	return &proto.GetConfigResponse{ModelTiers: tiers}, nil
}

func (s *wizardApplyRPCStub) UpdateConfig(_ context.Context, req *proto.UpdateConfigRequest) (*proto.UpdateConfigResponse, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.updates = append(s.updates, req)
	if k := req.GetModelTierKey(); k != "" {
		s.modelTiers[k] = req.GetModelTierValue()
	}
	return &proto.UpdateConfigResponse{Success: true}, nil
}

func (s *wizardApplyRPCStub) GetCredentialPolicy(context.Context, *proto.GetCredentialPolicyRequest) (*proto.GetCredentialPolicyResponse, error) {
	return &proto.GetCredentialPolicyResponse{CredentialsDisabled: true}, nil
}

// newApplyRPCFixture spins up the stub over loopback gRPC (the same path
// production uses) and dials a real agentclient at it.
func newApplyRPCFixture(t *testing.T) (*wizardApplyRPCStub, *agentclient.Client) {
	t.Helper()
	dir := t.TempDir()
	t.Setenv("HOME", dir)
	t.Setenv("CERCANO_WIZARD_STATE", filepath.Join(dir, "wizard_state.yaml"))
	listener, err := listenUIFixture()
	if err != nil {
		t.Fatalf("listen for wizard apply fixture: %v", err)
	}
	endpoint := listener.Addr().String()
	server := grpc.NewServer()
	stub := newApplyRPCStub()
	proto.RegisterAgentServer(server, stub)
	served := make(chan error, 1)
	go func() { served <- server.Serve(listener) }()
	t.Cleanup(func() {
		server.Stop()
		if err := <-served; err != nil && err != grpc.ErrServerStopped {
			t.Errorf("serve wizard apply fixture at %s: %v", endpoint, err)
		}
	})
	client, err := agentclient.DialExisting(context.Background(), endpoint)
	if err != nil {
		t.Fatalf("dial wizard apply fixture at %s: %v", endpoint, err)
	}
	t.Cleanup(func() {
		if err := client.Close(); err != nil {
			t.Errorf("close wizard apply client at %s: %v", endpoint, err)
		}
	})
	return stub, client
}

func applyRPCWizard(t *testing.T, client *agentclient.Client) *wizardPage {
	t.Helper()
	p := theme.BuiltinThemes()[0]
	return newWizardPage(client, p.Palette, theme.NewStyles(p.Palette), 100, 40)
}

// TestWizardApplyRejectsConflictingCloudChoicesBeforeWrites pins applyConfig's
// first guard: inconsistent cloud picks (fast/light sharing two different
// Economy overrides) abort before any server write happens.
func TestWizardApplyRejectsConflictingCloudChoicesBeforeWrites(t *testing.T) {
	stub, client := newApplyRPCFixture(t)
	wp := applyRPCWizard(t, client)
	wp.state = wizard.State{
		Step:         wizard.StepDone,
		CloudProfile: "personal",
		TierPicks: map[string]string{
			"fast_light.cloud":      "economy-a",
			"fast_light_text.cloud": "economy-b",
		},
		CloudPicksEdited: map[string]bool{
			"fast_light.cloud":      true,
			"fast_light_text.cloud": true,
		},
	}
	err := wp.applyConfig()
	if err == nil || !strings.Contains(err.Error(), "share Economy") {
		t.Fatalf("expected economy conflict error, got %v", err)
	}
	if got := len(stub.updates); got != 0 {
		t.Fatalf("expected zero config writes before validation, got %d: %+v", got, stub.updates)
	}
}

// TestWizardApplyRPCPatchesOpenRuntimeAndTiers pins the exact patch set the
// wizard issues over RPC: patches[0] is the sparse open-runtime patch (set
// only when open picks exist), followed by one UpdateConfig per present
// llama_server.<tier> key in sorted order. Retired or unrelated keys are
// never written.
func TestWizardApplyRPCPatchesOpenRuntimeAndTiers(t *testing.T) {
	t.Run("open picks", func(t *testing.T) {
		stub, client := newApplyRPCFixture(t)
		wp := applyRPCWizard(t, client)
		wp.state = wizard.State{
			Step: wizard.StepDone,
			TierPicks: map[string]string{
				"llama_server.everyday":  "selected",
				"llama_server.embedding": "embedded",
				// Retired/unrelated keys must not produce writes.
				"everyday.cloud": "autofilled",
				"unrelated.key":  "stale",
			},
		}
		if err := wp.applyConfig(); err != nil {
			t.Fatalf("applyConfig: %v", err)
		}
		if got := len(stub.updates); got != 3 {
			t.Fatalf("expected 3 updates (runtime + 2 tier keys), got %d: %+v", got, stub.updates)
		}
		if rt := stub.updates[0].GetOpenRuntime(); rt != "llama_server" {
			t.Fatalf("updates[0] open runtime = %q, want llama_server", rt)
		}
		if k, v := stub.updates[1].GetModelTierKey(), stub.updates[1].GetModelTierValue(); k != "llama_server.embedding" || v != "embedded" {
			t.Fatalf("updates[1] = (%q, %q), want sorted llama_server.embedding/embedded", k, v)
		}
		if k, v := stub.updates[2].GetModelTierKey(), stub.updates[2].GetModelTierValue(); k != "llama_server.everyday" || v != "selected" {
			t.Fatalf("updates[2] = (%q, %q), want llama_server.everyday/selected", k, v)
		}
	})
	t.Run("cloud only", func(t *testing.T) {
		stub, client := newApplyRPCFixture(t)
		wp := applyRPCWizard(t, client)
		wp.state = wizard.State{
			Step:      wizard.StepDone,
			TierPicks: map[string]string{"everyday.cloud": "autofilled"},
		}
		if err := wp.applyConfig(); err != nil {
			t.Fatalf("applyConfig: %v", err)
		}
		if got := len(stub.updates); got != 1 {
			t.Fatalf("expected exactly the finish patch, got %d: %+v", got, stub.updates)
		}
		if rt := stub.updates[0].GetOpenRuntime(); rt != "" {
			t.Fatalf("cloud-only finish must not set open runtime, got %q", rt)
		}
	})
}

// TestWizardResumeDiscoversOverridesBeforeAutofill pins that a resumed open
// step seeds its tier picks from the live server config before any edit, so
// a rerunning user's local model choices survive a rerun.
func TestWizardResumeDiscoversOverridesBeforeAutofill(t *testing.T) {
	stub, client := newApplyRPCFixture(t)
	stub.mu.Lock()
	stub.modelTiers["llama_server.everyday"] = "existing-custom"
	stub.mu.Unlock()
	if err := wizard.Save(wizard.State{Step: wizard.StepOpen, FlowVersion: 2, Preference: "balanced"}); err != nil {
		t.Fatalf("save resumed state: %v", err)
	}
	wp := applyRPCWizard(t, client)
	if got := wp.state.TierPicks["llama_server.everyday"]; got != "existing-custom" {
		t.Fatalf("expected resumed pick seeded from config, got %q", got)
	}
	if wp.state.Step != wizard.StepOpen {
		t.Fatalf("resumed step = %s, want StepOpen", wp.state.Step)
	}
}
