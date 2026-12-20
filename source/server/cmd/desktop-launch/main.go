// Command desktop-launch connects to or starts the default local Cercano agent.
package main

import (
	"context"
	"errors"
	"fmt"
	"io"
	"net"
	"os"
	"path/filepath"
	"strconv"
	"time"

	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/config"
)

const launchTimeout = 15 * time.Second

var errPinnedRequired = errors.New("pinned agent selection is required; local launch refused")

func main() {
	os.Exit(run(context.Background(), os.Args[1:], os.Stdout, os.Stderr, os.Getenv, loadLocalPort, dialLocalAgent))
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
