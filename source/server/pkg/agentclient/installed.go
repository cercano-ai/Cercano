package agentclient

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

// DiscoverInstalledEntry reports whether installed routing is selected. Only
// absence permits singleton startup; a discovered record still requires admission
// by SelectInstalledSession.
func DiscoverInstalledEntry() (bool, error) {
	if os.Getenv("CERCANO_RUNTIME_ROOT") != "" {
		return true, nil
	}
	state := os.Getenv("CERCANO_DEVELOPMENT_STATE")
	if state == "" {
		state = filepath.Dir(config.DefaultPath())
	}
	_, err := os.Lstat(filepath.Join(state, "runtime-root.json"))
	if os.IsNotExist(err) {
		return false, nil
	}
	if err != nil {
		return false, fmt.Errorf("inspect prepared runtime record: %w", err)
	}
	return true, nil
}

// SelectInstalledSession asks the installed agent to admit a session and
// returns the absolute path to its non-fixture selection. It does not fall back
// to singleton startup or validate the full selection.
//
// newInstance starts a separate host instance of the selected build instead of
// reusing the running one: recovery flows use it when the current host is stuck
// holding a conversation, so a fresh destination can take it over while the old
// host and its conversations stay untouched.
func SelectInstalledSession(ctx context.Context, state, runtime string, newInstance bool) (string, error) {
	// Reuse source-launcher discovery, without provisioning or legacy adoption.
	// The agent remains the authority for private paths and store admission.
	if state == "" {
		state = os.Getenv("CERCANO_DEVELOPMENT_STATE")
		if state == "" {
			state = filepath.Dir(config.DefaultPath())
		}
	}
	if override := os.Getenv("CERCANO_CONVERSATIONS_DB"); override != "" && override != filepath.Join(state, "conversations.db") {
		return "", fmt.Errorf("CERCANO_CONVERSATIONS_DB conflicts with selected state; no migration or fallback")
	}
	if runtime == "" {
		runtime = os.Getenv("CERCANO_RUNTIME_ROOT")
		if runtime == "" {
			record := filepath.Join(state, "runtime-root.json")
			info, err := os.Lstat(record)
			if err != nil {
				return "", fmt.Errorf("existing prepared runtime record required: %w", err)
			}
			if !info.Mode().IsRegular() || info.Mode().Perm()&0077 != 0 {
				return "", fmt.Errorf("private regular runtime record required")
			}
			data, err := os.ReadFile(record)
			if err != nil {
				return "", err
			}
			if err := json.Unmarshal(data, &runtime); err != nil {
				return "", err
			}
		}
	}
	if !filepath.IsAbs(state) || !filepath.IsAbs(runtime) {
		return "", fmt.Errorf("absolute prepared --installed-state and --installed-runtime-root required")
	}
	binary, err := exec.LookPath("cercano")
	if err != nil {
		return "", err
	}
	binary, err = filepath.EvalSymlinks(binary)
	if err != nil {
		return "", err
	}
	cmd := exec.CommandContext(ctx, binary, developmentLaunchArgs(state, runtime, newInstance)...)
	if authority := os.Getenv("CERCANO_DEVELOPMENT_CONFIG_AUTHORITY"); authority != "" {
		cmd.Args = append(cmd.Args, "--config-authority", authority)
	}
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
	data, err := os.ReadFile(path)
	if err != nil {
		return "", err
	}
	var selection struct{ Fixture bool }
	if err := json.Unmarshal(data, &selection); err != nil {
		return "", err
	}
	if selection.Fixture {
		return "", fmt.Errorf("installed agent returned a fixture selection")
	}
	return path, nil
}

// developmentLaunchArgs builds the installed-agent admission command. The
// --new-instance flag sits immediately after --installed so recovery flows can
// match on it without parsing the rest of the command line.
func developmentLaunchArgs(state, runtime string, newInstance bool) []string {
	args := []string{"development-launch", "--installed"}
	if newInstance {
		args = append(args, "--new-instance")
	}
	return append(args, "--state", state, "--runtime-root", runtime)
}
