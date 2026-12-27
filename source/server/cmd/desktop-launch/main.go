// Command desktop-launch connects to or starts the default local Cercano agent,
// or resolves development-mode setup without launching an agent.
package main

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"os"
	"path/filepath"
	"strconv"
	"time"

	"cercano/source/server/internal/secrets"
	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/config"
	"cercano/source/server/pkg/devmode"
)

const launchTimeout = 15 * time.Second

var errPinnedRequired = errors.New("pinned agent selection is required; local launch refused")

func main() {
	os.Exit(launch(context.Background(), os.Args[1:], os.Stdout, os.Stderr, agentclient.SelectInstalledSession))
}

func launch(ctx context.Context, args []string, out, diagnostics io.Writer, selectSession func(context.Context, string, string, bool) (string, error)) int {
	// Repo setup is standalone: it must not discover or start an agent.
	if len(args) > 0 && args[0] == "--dev-repo" {
		return resolveDevRepo(args[1:], out, diagnostics)
	}
	if len(args) != 0 || os.Getenv("CERCANO_LAUNCHED_DEVELOPMENT") == "1" {
		return run(ctx, args, out, diagnostics, os.Getenv, loadLocalPort, dialLocalAgent)
	}
	if secrets.ValidateEnvironment() != nil {
		fmt.Fprintln(diagnostics, "desktop-launch: invalid credential policy")
		return 78
	}
	prepared, err := agentclient.DiscoverInstalledEntry()
	if err != nil {
		fmt.Fprintln(diagnostics, "desktop-launch: cannot inspect local installation")
		return 78
	}
	if !prepared {
		// run checks the record again before loading legacy settings.
		return run(ctx, args, out, diagnostics, os.Getenv, loadLocalPort, dialLocalAgent)
	}
	ctx, cancel := context.WithTimeout(ctx, 35*time.Second)
	defer cancel()
	path, err := selectSession(ctx, "", "", false)
	if err != nil || !filepath.IsAbs(path) || ctx.Err() != nil {
		// Do not forward launcher diagnostics or try the singleton on an ambiguous result.
		fmt.Fprintln(diagnostics, "desktop-launch: installed session unavailable")
		return 78
	}
	if err := json.NewEncoder(out).Encode(struct {
		Session string `json:"session"`
	}{path}); err != nil {
		return 1
	}
	return 0
}

func resolveDevRepo(args []string, out, diagnostics io.Writer) int {
	if len(args) != 1 {
		fmt.Fprintln(diagnostics, "desktop-launch: expected --dev-repo <path-or-empty>")
		return 2
	}
	cwd, _ := os.Getwd()
	repo, err := devmode.ResolveDevRepo(args[0], cwd, os.Getenv("CERCANO_REPO"))
	if err != nil {
		fmt.Fprintln(diagnostics, "desktop-launch: could not resolve the Cercano repo; pass a repo root, run inside the repo, or set CERCANO_REPO")
		return 1
	}
	if err := json.NewEncoder(out).Encode(struct {
		Repo   string `json:"repo"`
		Prompt string `json:"prompt"`
	}{repo, devmode.DesktopDevKickoff(repo)}); err != nil {
		fmt.Fprintln(diagnostics, "desktop-launch: could not write development-mode setup")
		return 1
	}
	return 0
}

func loadLocalPort() (string, error) {
	path := config.DefaultPath()
	// Like the CLI, never fall back to the singleton when a prepared runtime
	// record exists, even if that record is not usable.
	state := os.Getenv("CERCANO_DEVELOPMENT_STATE")
	if state == "" && path != "" {
		state = filepath.Dir(path)
	}
	if state != "" {
		_, err := os.Lstat(filepath.Join(state, "runtime-root.json"))
		if err == nil {
			return "", errPinnedRequired
		}
		if !os.IsNotExist(err) {
			return "", err
		}
	}
	cfg, err := config.Load(path)
	return cfg.Port, err
}

func dialLocalAgent(ctx context.Context, addr string) error {
	client, err := agentclient.Dial(ctx, addr)
	if err != nil {
		return err
	}
	// Drop only the probe's transport; the desktop opens its own connection.
	return client.Close()
}

func run(parent context.Context, args []string, stdout, stderr io.Writer, getenv func(string) string, loadPort func() (string, error), dial func(context.Context, string) error) int {
	if len(args) != 0 {
		fmt.Fprintln(stderr, "desktop-launch: expected no arguments")
		return 2
	}
	if getenv("CERCANO_LAUNCHED_DEVELOPMENT") == "1" || getenv("CERCANO_RUNTIME_ROOT") != "" {
		fmt.Fprintln(stderr, "desktop-launch:", errPinnedRequired)
		return 78
	}
	configuredPort, err := loadPort()
	if errors.Is(err, errPinnedRequired) {
		fmt.Fprintln(stderr, "desktop-launch:", errPinnedRequired)
		return 78
	}
	if err != nil {
		fmt.Fprintln(stderr, "desktop-launch: could not load local configuration")
		return 1
	}
	port, err := strconv.ParseUint(configuredPort, 10, 16)
	if err != nil || port == 0 {
		fmt.Fprintln(stderr, "desktop-launch: invalid local agent port")
		return 1
	}

	ctx, cancel := context.WithTimeout(parent, launchTimeout)
	defer cancel()
	addr := net.JoinHostPort("localhost", strconv.FormatUint(port, 10))
	// The shared launch lock can wait independently of the dial context.
	// Bound the command itself so it exits even if Dial is stuck there.
	done := make(chan error, 1)
	if ctx.Err() == nil {
		go func() { done <- dial(ctx, addr) }()
		select {
		case err = <-done:
		case <-ctx.Done():
		}
	}
	if ctx.Err() != nil {
		fmt.Fprintln(stderr, "desktop-launch: local agent connection timed out or was canceled")
		return 1
	}
	if err != nil {
		fmt.Fprintln(stderr, "desktop-launch: could not connect to or launch the local agent")
		return 1
	}
	if _, err := fmt.Fprintln(stdout, port); err != nil {
		fmt.Fprintln(stderr, "desktop-launch: could not write the local agent port")
		return 1
	}
	return 0
}
