package server

import (
	"context"
	"strings"
	"testing"

	"cercano/source/server/internal/catalog"
)

// fakeCatalogBackend stubs catalog.Downloadable for the download-resolution
// tests, capturing the file ResolveDownload is asked for.
type fakeCatalogBackend struct {
	arch         string
	tools        bool
	files        []catalog.Variant
	urls         []string
	primary      string
	total        int64
	resolvedFile string
}

func (f *fakeCatalogBackend) Name() string { return "fake" }
func (f *fakeCatalogBackend) List(context.Context, catalog.ListOptions) ([]catalog.Model, error) {
	return nil, nil
}
func (f *fakeCatalogBackend) Detail(_ context.Context, id string) (catalog.Detail, error) {
	return catalog.Detail{Source: "fake", ID: id, Architecture: f.arch, SupportsTools: f.tools, Variants: f.files}, nil
}
func (f *fakeCatalogBackend) ResolveDownload(_ context.Context, _, file string) (catalog.DownloadPlan, error) {
	f.resolvedFile = file
	return catalog.DownloadPlan{URLs: f.urls, PrimaryFile: f.primary, TotalBytes: f.total}, nil
}

// TestBuildCatalogDownloadRecord_GatesUnsupportedArch is the safety net: an
// architecture llama.cpp can't load is refused before any download, even from
// a backend that happily offers it. nemochonk is the live example: support
// landed upstream after the pinned 1.2.0 tag.
func TestBuildCatalogDownloadRecord_GatesUnsupportedArch(t *testing.T) {
	b := &fakeCatalogBackend{arch: "nemochonk", files: []catalog.Variant{{Name: "x-Q4_K_M.gguf"}}}
	_, err := buildCatalogDownloadRecord(context.Background(), b, "some/repo", "", "mid", "llama_server", "/models")
	if err == nil {
		t.Fatal("expected refusal for unsupported architecture nemochonk")
	}
	if !strings.Contains(err.Error(), "architecture") {
		t.Errorf("error = %v, want an architecture-refusal message", err)
	}
}

// TestBuildCatalogDownloadRecord_Compatible checks the happy path: default
// quant chosen, URLs/size/tools carried, path placed under the model dir.
func TestBuildCatalogDownloadRecord_Compatible(t *testing.T) {
	b := &fakeCatalogBackend{
		arch:    "qwen2",
		tools:   true,
		files:   []catalog.Variant{{Name: "x-Q2_K.gguf"}, {Name: "x-Q4_K_M.gguf"}},
		urls:    []string{"https://hf/x-Q4_K_M.gguf"},
		primary: "x-Q4_K_M.gguf",
		total:   123,
	}
	rec, err := buildCatalogDownloadRecord(context.Background(), b, "unsloth/x-GGUF", "", "mid", "llama_server", "/models")
	if err != nil {
		t.Fatalf("buildCatalogDownloadRecord: %v", err)
	}
	if b.resolvedFile != "x-Q4_K_M.gguf" {
		t.Errorf("resolved file = %q, want x-Q4_K_M.gguf (default-quant preference over first)", b.resolvedFile)
	}
	if len(rec.DownloadURLs) != 1 || rec.DownloadURLs[0] != "https://hf/x-Q4_K_M.gguf" {
		t.Errorf("DownloadURLs = %v", rec.DownloadURLs)
	}
	if rec.Path != "/models/unsloth-x-GGUF/x-Q4_K_M.gguf" {
		t.Errorf("Path = %q, want /models/unsloth-x-GGUF/x-Q4_K_M.gguf", rec.Path)
	}
	if rec.DownloadTotalBytes != 123 {
		t.Errorf("total = %d, want 123", rec.DownloadTotalBytes)
	}
	if !rec.SupportsTools {
		t.Error("SupportsTools should carry through from Detail")
	}
}

func TestPickDefaultQuant(t *testing.T) {
	f, ok := pickDefaultQuant([]catalog.Variant{{Name: "m-IQ2.gguf"}, {Name: "m-Q4_K_M.gguf"}, {Name: "m-Q8_0.gguf"}})
	if !ok || f.Name != "m-Q4_K_M.gguf" {
		t.Errorf("pickDefaultQuant = %+v/%v, want m-Q4_K_M.gguf", f, ok)
	}
	f2, ok2 := pickDefaultQuant([]catalog.Variant{{Name: "a.gguf"}, {Name: "b.gguf"}})
	if !ok2 || f2.Name != "a.gguf" {
		t.Errorf("fallback = %+v, want first file a.gguf", f2)
	}
	if _, ok3 := pickDefaultQuant(nil); ok3 {
		t.Error("empty files should return ok=false")
	}
}

// TestBuildCatalogDownloadRecord_RuntimeAwareGate pins the runtime-specific
// gate: mistral is refused for llama-server (llamacompat — the arch name is
// absent from the pinned 1.2.0 table) but admitted for mistral.rs
// (mistralrscompat has a "mistral" loader). Same model, opposite verdicts
// by target runtime.
func TestBuildCatalogDownloadRecord_RuntimeAwareGate(t *testing.T) {
	newBackend := func() *fakeCatalogBackend {
		return &fakeCatalogBackend{
			arch:    "mistral",
			files:   []catalog.Variant{{Name: "model-Q4_K_M.gguf"}},
			urls:    []string{"https://hf/model-Q4_K_M.gguf"},
			primary: "model-Q4_K_M.gguf",
			total:   1,
		}
	}
	if _, err := buildCatalogDownloadRecord(context.Background(), newBackend(), "some/repo", "", "mid", "llama_server", "/models"); err == nil {
		t.Error("mistral must be refused for llama_server")
	}
	if _, err := buildCatalogDownloadRecord(context.Background(), newBackend(), "some/repo", "", "mid", "mistralrs", "/models"); err != nil {
		t.Errorf("mistral must be admitted for mistralrs, got: %v", err)
	}
}

// TestBuildCatalogDownloadRecord_ExplicitQuant pins the requested-file path:
// a named quant variant overrides the default-quant pick, and its URL set
// (here a multi-shard group) is what gets enrolled.
func TestBuildCatalogDownloadRecord_ExplicitQuant(t *testing.T) {
	b := &fakeCatalogBackend{
		arch: "qwen4exp",
		files: []catalog.Variant{
			{Name: "m-Q2_K.gguf"},
			{Name: "m-UD-Q4_K_M-00001-of-00002.gguf"},
			{Name: "m-UD-Q8_K_XL-00001-of-00002.gguf"},
		},
		urls:    []string{"https://hf/m-UD-Q8_K_XL-00001-of-00002.gguf", "https://hf/m-UD-Q8_K_XL-00002-of-00002.gguf"},
		primary: "m-UD-Q8_K_XL-00001-of-00002.gguf",
		total:   2,
	}
	rec, err := buildCatalogDownloadRecord(context.Background(), b, "unsloth/m-GGUF", "m-UD-Q8_K_XL-00001-of-00002.gguf", "mid", "llama_server", "/models")
	if err != nil {
		t.Fatalf("buildCatalogDownloadRecord: %v", err)
	}
	if b.resolvedFile != "m-UD-Q8_K_XL-00001-of-00002.gguf" {
		t.Errorf("resolved file = %q, want the requested m-UD-Q8_K_XL-00001-of-00002.gguf (not the default quant)", b.resolvedFile)
	}
	if len(rec.DownloadURLs) != 2 {
		t.Errorf("DownloadURLs = %v, want both shards of the requested group", rec.DownloadURLs)
	}
	if rec.Path != "/models/unsloth-m-GGUF/m-UD-Q8_K_XL-00001-of-00002.gguf" {
		t.Errorf("Path = %q, want the requested quant's primary file", rec.Path)
	}
}

// TestBuildCatalogDownloadRecord_UnknownQuantFile is the refusal net: a file
// the catalog doesn't offer is rejected before any download starts.
func TestBuildCatalogDownloadRecord_UnknownQuantFile(t *testing.T) {
	b := &fakeCatalogBackend{
		arch:  "qwen2",
		files: []catalog.Variant{{Name: "x-Q4_K_M.gguf"}},
		urls:  []string{"https://hf/x-Q4_K_M.gguf"},
	}
	_, err := buildCatalogDownloadRecord(context.Background(), b, "unsloth/x-GGUF", "x-UD-Q8_K_XL.gguf", "mid", "llama_server", "/models")
	if err == nil {
		t.Fatal("expected refusal for a file the catalog doesn't offer")
	}
	if !strings.Contains(err.Error(), "offers no file") {
		t.Errorf("error = %v, want an unknown-file refusal message", err)
	}
	if b.resolvedFile != "" {
		t.Errorf("ResolveDownload must not run on refusal, got %q", b.resolvedFile)
	}
}
