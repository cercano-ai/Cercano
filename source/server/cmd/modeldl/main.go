// Command modeldl downloads a Hugging Face GGUF model through Cercano's
// download stack outside the agent process: the modelcatalog HuggingFace
// backend resolves the repo, the llamacompat gate refuses architectures the
// pinned llama.cpp build cannot load, and the localruntime manager performs
// the multi-shard, resumable fetch into the configured model dir.
//
// It mirrors the server's DownloadRuntimeModel catalog flow (internal/server
// buildCatalogDownloadRecord), including the optional explicit quant file —
// the same semantics the DownloadRuntimeModel RPC gained with its file field.
// Use it for scripted downloads while the running agent predates that field.
//
// Usage:
//
//	modeldl -repo unsloth/Qwen4-35B-A3B-GGUF -list
//	modeldl -repo unsloth/Qwen4-35B-A3B-GGUF -file <variant-file>
//
// A run without -file lists the variants and downloads nothing; the
// default-quant pick stays a server-side concern (DownloadRuntimeModel).
package main

import (
	"context"
	"flag"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"time"

	"cercano/source/server/internal/catalog"
	"cercano/source/server/internal/llamacompat"
	"cercano/source/server/internal/localruntime"
	"cercano/source/server/internal/modelcatalog"
	"cercano/source/server/pkg/config"
)

func main() {
	repo := flag.String("repo", "", "Hugging Face repo id, e.g. unsloth/Qwen4-35B-A3B-GGUF")
	file := flag.String("file", "", "specific quant variant file (any shard of a sharded quant names the group)")
	list := flag.Bool("list", false, "list the repo's variants and exit (also the behavior when -file is empty)")
	flag.Parse()
	if strings.TrimSpace(*repo) == "" {
		fmt.Fprintln(os.Stderr, "-repo is required")
		os.Exit(2)
	}
	if err := run(context.Background(), *repo, *file, *list); err != nil {
		fmt.Fprintln(os.Stderr, "modeldl:", err)
		os.Exit(1)
	}
}

func run(ctx context.Context, repo, wantFile string, list bool) error {
	cfg, err := config.Load(config.DefaultPath())
	if err != nil {
		return fmt.Errorf("load config: %w", err)
	}
	registry := catalog.NewRegistry()
	registry.Register(modelcatalog.NewBackend(&modelcatalog.Client{}))
	dl, got, err := registry.ResolveDownloadable(ctx, catalog.Ref{Source: "huggingface", ID: repo})
	if err != nil {
		return fmt.Errorf("resolve %q: %w", repo, err)
	}
	detail, err := dl.Detail(ctx, got.ID)
	if err != nil {
		return fmt.Errorf("catalog detail for %q: %w", got.ID, err)
	}
	fmt.Printf("repo %s  architecture %q  tools=%v  format=%q\n", got.ID, detail.Architecture, detail.SupportsTools, detail.Format)
	if !llamacompat.Supported(detail.Architecture) {
		return fmt.Errorf("llama_server can't run %q: unsupported architecture %q (pick a compatible model or a newer pinned build)", got.ID, detail.Architecture)
	}
	if list || wantFile == "" {
		fmt.Println("variants:")
		for _, v := range detail.Variants {
			fmt.Printf("  %-60s  %12d bytes  %s\n", v.Name, v.SizeBytes, v.Quantization)
		}
		if !list {
			fmt.Println("no -file given; nothing downloaded")
		}
		return nil
	}
	// Explicit file must name a variant the catalog actually offers (mirrors
	// the server-side refusal).
	file, ok := catalog.Variant{}, false
	for _, v := range detail.Variants {
		if v.Name == wantFile {
			file, ok = v, true
			break
		}
	}
	if !ok {
		return fmt.Errorf("model %q offers no file %q (pick a variant from the listing above)", got.ID, wantFile)
	}
	plan, err := dl.ResolveDownload(ctx, got.ID, file.Name)
	if err != nil {
		return fmt.Errorf("resolve download for %q: %w", got.ID, err)
	}
	if len(plan.URLs) == 0 {
		return fmt.Errorf("no download URLs for %q", got.ID)
	}
	rec := localruntime.ModelRecord{
		ID:                 got.ID,
		Runtime:            "llama_server",
		DisplayName:        got.ID,
		Family:            got.ID,
		Path:               filepath.Join(modelDir(cfg), localruntime.ModelDirName(got.ID), filepath.Base(plan.PrimaryFile)),
		DownloadURLs:       plan.URLs,
		DownloadTotalBytes: plan.TotalBytes,
		DownloadState:      localruntime.DownloadNotStarted,
		Format:             detail.Format,
		SupportsChat:       true,
		SupportsTools:      detail.SupportsTools,
	}
	if rec.Format == "" {
		rec.Format = "gguf"
	}
	fmt.Printf("downloading %d shard(s), %d bytes total, into %s\n", len(rec.DownloadURLs), rec.DownloadTotalBytes, filepath.Dir(rec.Path))
	mgr := localruntime.NewManager()
	mgr.EnrollDownload(rec)
	for {
		m, err := mgr.DownloadModel(ctx, localruntime.DownloadRequest{Runtime: "llama_server", ModelID: rec.ID})
		if err != nil {
			return fmt.Errorf("download: %w", err)
		}
		switch m.DownloadState {
		case localruntime.Downloaded:
			fmt.Printf("downloaded: %s\n", m.Path)
			return nil
		case localruntime.DownloadFailed:
			return fmt.Errorf("download failed for %s", m.Path)
		}
		pct := 0.0
		if m.DownloadTotalBytes > 0 {
			pct = 100 * float64(m.DownloadedBytes) / float64(m.DownloadTotalBytes)
		}
		fmt.Printf("state=%s %.1f%% (%d / %d bytes)\n", m.DownloadState, pct, m.DownloadedBytes, m.DownloadTotalBytes)
		time.Sleep(5 * time.Second)
	}
}

// modelDir mirrors the server's defaultModelDir: the first configured
// llama_server model dir (with ~ expanded), or ~/.cercano/models.
func modelDir(cfg config.Config) string {
	dir := "~/.cercano/models"
	if len(cfg.LlamaServer.ModelDirs) > 0 && strings.TrimSpace(cfg.LlamaServer.ModelDirs[0]) != "" {
		dir = cfg.LlamaServer.ModelDirs[0]
	}
	if strings.HasPrefix(dir, "~/") {
		if home, err := os.UserHomeDir(); err == nil {
			return filepath.Join(home, dir[2:])
		}
	}
	return dir
}
