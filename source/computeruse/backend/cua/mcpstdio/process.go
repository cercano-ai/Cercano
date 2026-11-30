package mcpstdio

import (
	"context"
	"fmt"
	"io"
	"path/filepath"
	"strings"
)

const (
	// TelemetryDisabledEnv is the exact required Cua telemetry opt-out assignment.
	TelemetryDisabledEnv = "CUA_DRIVER_RS_TELEMETRY_ENABLED=false"
	// DoNotTrackEnv is the exact required cross-tool opt-out assignment.
	DoNotTrackEnv = "DO_NOT_TRACK=1"
	// UpdateCheckDisabledEnv is the exact required startup update-check opt-out.
	UpdateCheckDisabledEnv = "CUA_DRIVER_RS_UPDATE_CHECK=false"
)

// LaunchConfig explicitly selects the child executable, socket and complete
// environment. Environment must explicitly contain TelemetryDisabledEnv,
// DoNotTrackEnv and UpdateCheckDisabledEnv exactly once. Empty environments
// are not supported for Cua launches. Nothing is inherited, inserted or
// overwritten. NewProcess copies the environment before using a process factory.
// Limits are configured separately.
type LaunchConfig struct {
	Executable  string
	Socket      string
	Environment []string
}

// Format redacts diagnostic formatting of both values and pointers. Direct field
// access and serialization remain sensitive and are not protected by this method.
func (LaunchConfig) Format(s fmt.State, _ rune) {
	_, _ = io.WriteString(s, "mcpstdio.LaunchConfig[REDACTED]")
}

func validLaunchConfig(config LaunchConfig) bool {
	if !filepath.IsAbs(config.Executable) || !filepath.IsAbs(config.Socket) ||
		strings.ContainsRune(config.Executable, 0) || strings.ContainsRune(config.Socket, 0) || config.Environment == nil {
		return false
	}
	keys := make(map[string]bool, len(config.Environment))
	for _, entry := range config.Environment {
		key, _, ok := strings.Cut(entry, "=")
		if !ok || key == "" || strings.ContainsRune(entry, 0) || keys[key] {
			return false
		}
		keys[key] = true
	}
	return true
}

// validCuaEnvironment adds the approved Cua launch intent to generic syntax
// validation. validLaunchConfig has already rejected duplicate exact keys.
func validCuaEnvironment(env []string) bool {
	var telemetry, tracking, update bool
	for _, entry := range env {
		switch entry {
		case TelemetryDisabledEnv:
			telemetry = true
		case DoNotTrackEnv:
			tracking = true
		case UpdateCheckDisabledEnv:
			update = true
		}
	}
	return telemetry && tracking && update
}

// Keep validation and the environment snapshot ahead of even factory creation.
func newProcess(ctx context.Context, config LaunchConfig, limits Limits, factory func(LaunchConfig) Factory) (*Exchange, error) {
	if ctx == nil || factory == nil || !validLimits(limits) || !validLaunchConfig(config) || !validCuaEnvironment(config.Environment) {
		return nil, ErrConfig
	}
	env := make([]string, len(config.Environment))
	copy(env, config.Environment)
	config.Environment = env
	return New(ctx, limits, factory(config))
}
