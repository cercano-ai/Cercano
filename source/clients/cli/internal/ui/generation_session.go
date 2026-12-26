package ui

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"strings"

	"google.golang.org/protobuf/proto"
)

// selectFreshInstance starts a separate host of the stuck host's own build.
// Packaged hosts keep PATH selection. A development host launches its published
// generation directly: PATH's cercano may be the source launcher, which builds
// the checkout and opens the interactive CLI instead of returning a selection.
func selectFreshInstance(ctx context.Context, stuck DevHostSelection) (string, error) {
	// installedGeneration on the server mints this prefix for packaged builds.
	if strings.HasPrefix(stuck.Identity.GetBuild(), "installed-") {
		return SelectInstalledSession(ctx, "", "", true)
	}
	state := filepath.Dir(stuck.Identity.GetStore())
	binary, err := verifiedGenerationAgent(state, stuck)
	if err != nil {
		return "", fmt.Errorf("cannot relaunch the stuck host's build: %w", err)
	}
	if stuck.ConfigAuthority == "" {
		return "", fmt.Errorf("cannot relaunch the stuck host's build: its config authority is not recorded")
	}
	state, runtime, err := preparedSessionRoots(state, "")
	if err != nil {
		return "", err
	}
	path, err := launchSession(ctx, binary, []string{"development-launch", "--generation", stuck.Generation, "--new-instance",
		"--state", state, "--runtime-root", runtime, "--config-authority", stuck.ConfigAuthority})
	if err != nil {
		return "", err
	}
	fresh, err := ReadDevHostSelection(path)
	if err != nil {
		return "", err
	}
	// Same build, store and contract; only the host instance may differ.
	want := proto.CloneOf(stuck.Identity)
	want.Host = fresh.Identity.Host
	if fresh.Identity.Host == stuck.Identity.Host || !proto.Equal(fresh.Identity, want) || fresh.Generation != stuck.Generation || fresh.ConfigAuthority != stuck.ConfigAuthority {
		return "", fmt.Errorf("relaunch did not return a separate host of the same build")
	}
	return path, nil
}

// verifiedGenerationAgent returns the cercano inside the selection's generation
// after matching it to the recorded build. The launch itself rechecks digests.
func verifiedGenerationAgent(state string, s DevHostSelection) (string, error) {
	if s.Generation == "" {
		return "", fmt.Errorf("its published generation is not recorded")
	}
	resolved, err := filepath.EvalSymlinks(s.Generation)
	if err != nil {
		return "", err
	}
	if resolved != s.Generation || filepath.Dir(s.Generation) != filepath.Join(state, "generations") {
		return "", fmt.Errorf("canonical generation in the selected state required: %s", s.Generation)
	}
	data, err := os.ReadFile(filepath.Join(s.Generation, "manifest.json"))
	if err != nil {
		return "", err
	}
	var manifest struct {
		Generation string `json:"generation"`
		Build      string `json:"build_id"`
		Binaries   map[string]struct {
			SHA256 string `json:"sha256"`
		} `json:"binaries"`
	}
	if err := json.Unmarshal(data, &manifest); err != nil {
		return "", err
	}
	if manifest.Generation != filepath.Base(s.Generation) || manifest.Build != s.Identity.GetBuild() {
		return "", fmt.Errorf("generation manifest does not match build %s", s.Identity.GetBuild())
	}
	binary := filepath.Join(s.Generation, "cercano")
	info, err := os.Lstat(binary)
	if err != nil {
		return "", err
	}
	if !info.Mode().IsRegular() {
		return "", fmt.Errorf("regular generation binary required: %s", binary)
	}
	if data, err = os.ReadFile(binary); err != nil {
		return "", err
	}
	if sum := sha256.Sum256(data); hex.EncodeToString(sum[:]) != manifest.Binaries["cercano"].SHA256 {
		return "", fmt.Errorf("generation binary digest mismatch: %s", binary)
	}
	return binary, nil
}
