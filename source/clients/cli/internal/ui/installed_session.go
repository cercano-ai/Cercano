package ui

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"strings"

	"cercano/source/server/pkg/config"
)

// The agent owns admission, acquisition and persistence. The independently
// installed CLI only selects an executable and consumes its existing binding.
//
// newInstance starts a separate host instance of the same build instead of
// reusing the running one: recovery flows use it when the current host is
// stuck holding a conversation, so a fresh destination can take it over while
// the old host and its conversations stay untouched.
func SelectInstalledSession(ctx context.Context, state, runtime string, newInstance bool) (string, error) {
	state, runtime, err := preparedSessionRoots(state, runtime)
	if err != nil {
		return "", err
	}
	binary, err := exec.LookPath("cercano")
	if err != nil {
		return "", err
	}
	binary, err = filepath.EvalSymlinks(binary)
	if err != nil {
		return "", err
	}
	args := []string{"development-launch", "--installed"}
	if newInstance {
		args = append(args, "--new-instance")
	}
	args = append(args, "--state", state, "--runtime-root", runtime)
	if authority := os.Getenv("CERCANO_DEVELOPMENT_CONFIG_AUTHORITY"); authority != "" {
		args = append(args, "--config-authority", authority)
	}
	return launchSession(ctx, binary, args)
}

func preparedSessionRoots(state, runtime string) (string, string, error) {
	// Reuse source-launcher discovery, without provisioning or legacy adoption.
	// The agent remains the authority for private paths and store admission.
	if state == "" {
		state = os.Getenv("CERCANO_DEVELOPMENT_STATE")
		if state == "" {
			state = filepath.Dir(config.DefaultPath())
		}
	}
	if override := os.Getenv("CERCANO_CONVERSATIONS_DB"); override != "" && override != filepath.Join(state, "conversations.db") {
		return "", "", fmt.Errorf("CERCANO_CONVERSATIONS_DB conflicts with selected state; no migration or fallback")
	}
	if runtime == "" {
		runtime = os.Getenv("CERCANO_RUNTIME_ROOT")
		if runtime == "" {
			record := filepath.Join(state, "runtime-root.json")
			info, err := os.Lstat(record)
			if err != nil {
				return "", "", fmt.Errorf("existing prepared runtime record required: %w", err)
			}
			if !info.Mode().IsRegular() || info.Mode().Perm()&0077 != 0 {
				return "", "", fmt.Errorf("private regular runtime record required")
			}
			data, err := os.ReadFile(record)
			if err != nil {
				return "", "", err
			}
			if err := json.Unmarshal(data, &runtime); err != nil {
				return "", "", err
			}
		}
	}
	if !filepath.IsAbs(state) || !filepath.IsAbs(runtime) {
		return "", "", fmt.Errorf("absolute prepared --installed-state and --installed-runtime-root required")
	}
	return state, runtime, nil
}

func launchSession(ctx context.Context, binary string, args []string) (string, error) {
	cmd := exec.CommandContext(ctx, binary, args...)
	var stderr bytes.Buffer
	cmd.Stderr = &stderr
	output, err := cmd.Output()
	if err != nil {
		return "", fmt.Errorf("selected agent did not admit a session (no singleton fallback): %w: %s", err, strings.TrimSpace(stderr.String()))
	}
	path := strings.TrimSpace(string(output))
	if !filepath.IsAbs(path) {
		return "", fmt.Errorf("selected agent returned invalid session path")
	}
	selection, err := ReadDevHostSelection(path)
	if err != nil {
		return "", err
	}
	if selection.Fixture {
		return "", fmt.Errorf("installed agent returned a fixture selection")
	}
	return path, nil
}
