package mcpstdio

import (
	"context"
	"path/filepath"
	"strings"
)

// LaunchConfig explicitly selects the child executable, socket and complete
// environment. Environment must be non-nil; an empty slice means no inherited
// variables. NewProcess copies it before using a process factory.
// Limits are configured separately.
type LaunchConfig struct {
	Executable  string
	Socket      string
	Environment []string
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

// Keep validation and the environment snapshot ahead of even factory creation.
func newProcess(ctx context.Context, config LaunchConfig, limits Limits, factory func(LaunchConfig) Factory) (*Exchange, error) {
	if ctx == nil || factory == nil || !validLimits(limits) || !validLaunchConfig(config) {
		return nil, ErrConfig
	}
	env := make([]string, len(config.Environment))
	copy(env, config.Environment)
	config.Environment = env
	return New(ctx, limits, factory(config))
}
