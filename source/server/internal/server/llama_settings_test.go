package server

import (
	"bytes"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"testing"

	"cercano/source/server/internal/localruntime"
	"cercano/source/server/pkg/config"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

func newLlamaSettingsTestServer(t *testing.T) (*Server, string) {
	t.Helper()
	path := filepath.Join(t.TempDir(), "config.yaml")
	if err := os.WriteFile(path, []byte("open_runtime: llama_server\n"), 0600); err != nil {
		t.Fatal(err)
	}
	c, err := config.Load(path)
	if err != nil {
		t.Fatal(err)
	}
	s, _ := newTestServer()
	if err := s.SetConfigPersistence(path, c); err != nil {
		t.Fatal(err)
	}
	return s, path
}

func checkLlamaSettings(t *testing.T, s *Server, wantContext, wantGPU string) {
	t.Helper()
	resp, err := s.GetConfig(t.Context(), &proto.GetConfigRequest{})
	if err != nil {
		t.Fatal(err)
	}
	if !resp.SupportsLlamaSettings || resp.LlamaContextSize != wantContext || resp.LlamaGpuLayers != wantGPU {
		t.Fatalf("GetConfig llama settings = %q/%q (supported=%v), want %q/%q (supported)",
			resp.LlamaContextSize, resp.LlamaGpuLayers, resp.SupportsLlamaSettings, wantContext, wantGPU)
	}
}

func TestLlamaSettingsSparseUpdate(t *testing.T) {
	s, path := newLlamaSettingsTestServer(t)
	mgr := &lifecycleRecorder{InMemoryManager: localruntime.NewManager()}
	mgr.UpdateInstance(localruntime.InstanceRecord{ID: "llama:running", Runtime: "llama_server", ModelID: "test", State: localruntime.InstanceRunning})
	s.SetRuntimeManager(mgr)
	checkLlamaSettings(t, s, "auto", "auto")

	for _, tc := range []struct {
		name           string
		req            *proto.UpdateConfigRequest
		wantContext    string
		wantContextInt int // 0 denotes nil on disk.
		wantGPU        string
		wantRestart    bool
	}{
		{"both", &proto.UpdateConfigRequest{LlamaContextSize: "8192", LlamaGpuLayers: "016"}, "8192", 8192, "16", true},
		{"context only", &proto.UpdateConfigRequest{LlamaContextSize: "16384"}, "16384", 16384, "16", true},
		{"unrelated", &proto.UpdateConfigRequest{ToolLoopMaxIterations: "22"}, "16384", 16384, "16", false},
		{"gpu zero", &proto.UpdateConfigRequest{LlamaGpuLayers: "0"}, "16384", 16384, "0", true},
		{"gpu all", &proto.UpdateConfigRequest{LlamaGpuLayers: " ALL "}, "16384", 16384, "all", true},
		{"reset both", &proto.UpdateConfigRequest{LlamaContextSize: "auto", LlamaGpuLayers: "auto"}, "auto", 0, "auto", true},
		{"unrelated after reset", &proto.UpdateConfigRequest{ToolLoopMaxIterations: "23"}, "auto", 0, "auto", false},
	} {
		t.Run(tc.name, func(t *testing.T) {
			resp, err := s.UpdateConfig(t.Context(), tc.req)
			if err != nil || !resp.GetSuccess() {
				t.Fatalf("UpdateConfig: %v, %v", resp, err)
			}
			if got := strings.Contains(resp.Message, "takes effect on runtime restart"); got != tc.wantRestart {
				t.Fatalf("restart notice = %v, want %v; response: %q", got, tc.wantRestart, resp.Message)
			}
			checkLlamaSettings(t, s, tc.wantContext, tc.wantGPU)

			c, err := config.Load(path)
			if err != nil {
				t.Fatal(err)
			}
			size := c.LlamaServer.ContextSize
			if tc.wantContextInt == 0 && size != nil || tc.wantContextInt != 0 && (size == nil || *size != tc.wantContextInt) {
				t.Fatalf("saved context size presence=%v, value=%d; want %d (0 is absent)", size != nil, c.LlamaServer.ContextOverride(), tc.wantContextInt)
			}
			if c.LlamaServer.GPULayers != tc.wantGPU {
				t.Fatalf("saved GPU layers = %q, want %q", c.LlamaServer.GPULayers, tc.wantGPU)
			}
			if want := tc.req.ToolLoopMaxIterations; want != "" && strconv.Itoa(c.ToolLoop.MaxIterations) != want {
				t.Fatalf("unrelated patch did not persist: tool loop max iterations = %d, want %s", c.ToolLoop.MaxIterations, want)
			}
		})
	}
	mgr.mu.Lock()
	defer mgr.mu.Unlock()
	if len(mgr.starts)+len(mgr.stops)+len(mgr.restarts) != 0 {
		t.Fatalf("launch settings touched runtime lifecycle: starts=%v stops=%v restarts=%v", mgr.starts, mgr.stops, mgr.restarts)
	}
}

func TestLlamaSettingsRejectInvalidPatch(t *testing.T) {
	s, path := newLlamaSettingsTestServer(t)
	before, err := os.ReadFile(path)
	if err != nil {
		t.Fatal(err)
	}
	for field, invalid := range map[string][]string{
		"llama_context_size": {"0", "-1", "all", "1.5", " ", "999999999999999999999"},
		"llama_gpu_layers":   {"-1", "+1", "1.5", "0x10", " ", "999999999999999999999"},
	} {
		for _, v := range invalid {
			t.Run(field+"/"+v, func(t *testing.T) {
				req := &proto.UpdateConfigRequest{LlamaContextSize: "8192", LlamaGpuLayers: "all", ToolLoopMaxIterations: "25"}
				if field == "llama_context_size" {
					req.LlamaContextSize = v
				} else {
					req.LlamaGpuLayers = v
				}
				resp, err := s.UpdateConfig(t.Context(), req)
				if err != nil || resp.GetSuccess() || !strings.Contains(resp.GetMessage(), "invalid "+field) {
					t.Fatalf("UpdateConfig did not reject invalid %s: %v, %v", field, resp, err)
				}
				checkLlamaSettings(t, s, "auto", "auto")
				if s.cfgSvc.Get().ToolLoop.MaxIterations == 25 {
					t.Fatal("invalid patch applied unrelated field")
				}
				after, err := os.ReadFile(path)
				if err != nil || !bytes.Equal(before, after) {
					t.Fatalf("invalid patch changed config file: %v", err)
				}
			})
		}
	}
}

func TestLlamaSettingsSaveFailure(t *testing.T) {
	s, path := newLlamaSettingsTestServer(t)
	// Simulate another writer changing the file after the live snapshot was loaded.
	external := []byte("open_runtime: llama_server\nllama_server:\n  context_size: 4096\n  gpu_layers: '7'\n")
	if err := os.WriteFile(path, external, 0600); err != nil {
		t.Fatal(err)
	}
	resp, err := s.UpdateConfig(t.Context(), &proto.UpdateConfigRequest{LlamaContextSize: "16384", LlamaGpuLayers: "all"})
	if status.Code(err) != codes.InvalidArgument || resp != nil {
		t.Fatalf("failed save was not surfaced: %v, %v", resp, err)
	}
	checkLlamaSettings(t, s, "auto", "auto")
	after, err := os.ReadFile(path)
	if err != nil || !bytes.Equal(external, after) {
		t.Fatalf("failed patch overwrote external config: %v", err)
	}
}
