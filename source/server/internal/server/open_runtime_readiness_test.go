package server

import (
	"context"
	"os"
	"strings"
	"testing"

	"cercano/source/server/internal/localruntime"
	"cercano/source/server/pkg/config"
	"cercano/source/server/pkg/proto"
)

// readinessProvider is a minimal provider that reports one model in a chosen
// download state, so we can drive openRuntimeReadinessFor end-to-end through a
// real InMemoryManager inventory.
type readinessProvider struct {
	name  string
	model localruntime.ModelRecord
}

func (p *readinessProvider) Name() string { return p.name }
func (p *readinessProvider) Capabilities() localruntime.RuntimeCapabilities {
	return localruntime.RuntimeCapabilities{}
}
func (p *readinessProvider) Discover(context.Context) ([]localruntime.ModelRecord, error) {
	return []localruntime.ModelRecord{p.model}, nil
}
func (p *readinessProvider) Start(context.Context, localruntime.StartRequest, localruntime.LogSink) (*localruntime.InstanceRecord, error) {
	return &localruntime.InstanceRecord{}, nil
}
func (p *readinessProvider) Stop(context.Context, string) error { return nil }
func (p *readinessProvider) Probe(context.Context, string) (*localruntime.InstanceHealth, error) {
	return &localruntime.InstanceHealth{}, nil
}

// serverWithModel builds a Server whose runtime manager reports one mistralrs
// model in the given download state, and whose config points the mistralrs
// default at that model.
func serverWithModel(t *testing.T, state localruntime.DownloadState) (*Server, config.Config) {
	t.Helper()
	model := localruntime.ModelRecord{
		ID:            "mistralrs:catalog:qwen3-1.7b",
		DisplayName:   "Qwen3 1.7B",
		Runtime:       "mistralrs",
		Source:        "catalog",
		DownloadState: state,
	}
	mgr := localruntime.NewManager()
	mgr.RegisterProvider(&readinessProvider{name: "mistralrs", model: model})

	srv := NewServer(nil, nil, nil, nil, nil)
	srv.SetRuntimeManager(mgr)
	cfg := config.Config{
		OpenRuntime: "mistralrs",
		MistralRS:   config.MistralRSConfig{DefaultModel: model.ID},
	}
	srv.SetConfigPersistence("", cfg)
	return srv, cfg
}

func TestReadiness_MistralRS_Downloaded(t *testing.T) {
	srv, cfg := serverWithModel(t, localruntime.Downloaded)
	r := srv.openRuntimeReadinessFor(context.Background(), cfg, "mistralrs")
	if r.State != readyToServe {
		t.Fatalf("state = %v, want readyToServe", r.State)
	}
	st := srv.openRuntimeStatus(context.Background(), cfg, "mistralrs")
	if !st.Ok || st.Downloading {
		t.Errorf("downloaded model → Ok=true Downloading=false, got %+v", st)
	}
}

func TestReadiness_MistralRS_Downloading(t *testing.T) {
	srv, cfg := serverWithModel(t, localruntime.Downloading)
	r := srv.openRuntimeReadinessFor(context.Background(), cfg, "mistralrs")
	if r.State != readyDownloading {
		t.Fatalf("state = %v, want readyDownloading", r.State)
	}
	st := srv.openRuntimeStatus(context.Background(), cfg, "mistralrs")
	// This is the bug Phase 1 fixes: a downloading model reports downloading,
	// NOT missing/(F1).
	if st.Ok {
		t.Errorf("downloading model must not be Ok, got %+v", st)
	}
	if !st.Downloading {
		t.Errorf("Downloading should be true, got %+v", st)
	}
	if st.Missing != "" {
		t.Errorf("Missing must be empty while downloading, got %q", st.Missing)
	}
}

func TestReadiness_MistralRS_NotDownloaded(t *testing.T) {
	srv, cfg := serverWithModel(t, localruntime.DownloadNotStarted)
	r := srv.openRuntimeReadinessFor(context.Background(), cfg, "mistralrs")
	if r.State != readyMissing {
		t.Fatalf("state = %v, want readyMissing", r.State)
	}
	st := srv.openRuntimeStatus(context.Background(), cfg, "mistralrs")
	if st.Ok || st.Downloading {
		t.Errorf("not-downloaded → Ok=false Downloading=false, got %+v", st)
	}
	if st.Missing != "model" {
		t.Errorf("Missing = %q, want model", st.Missing)
	}
}

// TestReadiness_PullPathNoLongerGatesMistralRS proves the specific regression
// that started Phase 1: GetOpenRuntimeStatus used to return unconditional
// ok=true for any runtime != llama_server, hiding the chip. Now it routes
// through the agnostic readiness, so a not-downloaded mistralrs model reports
// missing on the PULL path too.
func TestReadiness_PullPathNoLongerGatesMistralRS(t *testing.T) {
	srv, _ := serverWithModel(t, localruntime.DownloadNotStarted)
	resp, err := srv.GetOpenRuntimeStatus(context.Background(), &proto.GetOpenRuntimeStatusRequest{Runtime: "mistralrs"})
	if err != nil {
		t.Fatalf("GetOpenRuntimeStatus: %v", err)
	}
	if resp.GetStatus().GetOk() {
		t.Errorf("pull path must report not-ok for a not-downloaded mistralrs model, got %+v", resp.GetStatus())
	}
	if resp.GetStatus().GetMissing() != "model" {
		t.Errorf("pull path Missing = %q, want model", resp.GetStatus().GetMissing())
	}
}

// TestRuntimeDefaultModel_Fallback pins the seam: an explicit pin is a
// deliberate override and always wins; an unpinned runtime resolves to its
// most-capable tier's model (tier override → catalog default by RAM).
func TestRuntimeDefaultModel_Fallback(t *testing.T) {
	cfg := config.Config{}
	cfg.Models.SetOverride("llama_server", config.TierMostCapable, "llama_server:catalog:qwen4-35b-a3b-q4_k_m")
	cfg.Models.SetOverride("mistralrs", config.TierMostCapable, "mistralrs:catalog:qwen3-14b")

	if got := runtimeDefaultModel(cfg, "llama_server"); got != "llama_server:catalog:qwen4-35b-a3b-q4_k_m" {
		t.Errorf("unpinned llama_server = %q, want most-capable tier override", got)
	}
	if got := runtimeDefaultModel(cfg, "mistralrs"); got != "mistralrs:catalog:qwen3-14b" {
		t.Errorf("unpinned mistralrs = %q, want most-capable tier override", got)
	}

	pinned := cfg
	pinned.LlamaServer.DefaultModel = "/models/pin.gguf"
	if got := runtimeDefaultModel(pinned, "llama_server"); got != "/models/pin.gguf" {
		t.Errorf("pinned llama_server = %q, want the pin to win over the tier override", got)
	}

	// No pin, no override: the curated catalog default for this machine's RAM.
	if got := runtimeDefaultModel(config.Config{}, "llama_server"); got == "" {
		t.Error("llama_server with no pin and no override must fall back to a non-empty catalog default")
	}
	// Runtimes without a default-model concept resolve empty.
	if got := runtimeDefaultModel(config.Config{}, "ollama"); got != "" {
		t.Errorf("ollama = %q, want empty", got)
	}
}

// llamaServerWithTierModel builds a Server whose runtime manager reports one
// llama_server model (the most-capable tier override) in the given download
// state, with NO default_model pin — the configuration this feature targets.
func llamaServerWithTierModel(t *testing.T, state localruntime.DownloadState) (*Server, config.Config) {
	t.Helper()
	model := localruntime.ModelRecord{
		ID:            "llama_server:catalog:qwen4-35b-a3b-q4_k_m",
		DisplayName:   "Qwen4-35B-A3B Q4_K_M",
		Runtime:       "llama_server",
		Source:        "catalog",
		Path:          "/models/qwen4-35b-a3b-q4_k_m/Qwen4-35B-A3B-UD-Q4_K_M-00001-of-00002.gguf",
		DownloadState: state,
	}
	mgr := localruntime.NewManager()
	mgr.RegisterProvider(&readinessProvider{name: "llama_server", model: model})

	srv := NewServer(nil, nil, nil, nil, nil)
	srv.SetRuntimeManager(mgr)
	binary, err := os.Executable()
	if err != nil {
		t.Fatalf("os.Executable: %v", err)
	}
	cfg := config.Config{
		OpenRuntime: "llama_server",
		LlamaServer: config.LlamaServerConfig{
			// A real executable keeps Detect's binary check hermetic; the
			// tier model's path is never stat'ed (Detect trusts a set model).
			Binary:    binary,
			ModelDirs: []string{t.TempDir()},
		},
	}
	cfg.Models.SetOverride("llama_server", config.TierMostCapable, model.ID)
	srv.SetConfigPersistence("", cfg)
	return srv, cfg
}

// TestReadiness_LlamaServer_UnpinnedTracksTierModel proves the unpinned
// runtime's readiness tracks the most-capable tier model's download state
// instead of failing to disambiguate between on-disk GGUFs.
func TestReadiness_LlamaServer_UnpinnedTracksTierModel(t *testing.T) {
	t.Run("downloading", func(t *testing.T) {
		srv, cfg := llamaServerWithTierModel(t, localruntime.Downloading)
		r := srv.openRuntimeReadinessFor(context.Background(), cfg, "llama_server")
		if r.State != readyDownloading {
			t.Fatalf("state = %v, want readyDownloading", r.State)
		}
	})
	t.Run("not-downloaded", func(t *testing.T) {
		srv, cfg := llamaServerWithTierModel(t, localruntime.DownloadNotStarted)
		r := srv.openRuntimeReadinessFor(context.Background(), cfg, "llama_server")
		if r.State != readyMissing {
			t.Fatalf("state = %v, want readyMissing", r.State)
		}
		if r.Missing != "model" {
			t.Errorf("Missing = %q, want model", r.Missing)
		}
		if !strings.Contains(r.Message, "not downloaded") {
			t.Errorf("Message = %q, want a not-downloaded diagnostic", r.Message)
		}
	})
	t.Run("downloaded", func(t *testing.T) {
		srv, cfg := llamaServerWithTierModel(t, localruntime.Downloaded)
		r := srv.openRuntimeReadinessFor(context.Background(), cfg, "llama_server")
		if r.State != readyToServe {
			t.Fatalf("state = %v, want readyToServe", r.State)
		}
		if r.Model.ID != "llama_server:catalog:qwen4-35b-a3b-q4_k_m" {
			t.Errorf("Model.ID = %q, want the tier model's record", r.Model.ID)
		}
	})
}
