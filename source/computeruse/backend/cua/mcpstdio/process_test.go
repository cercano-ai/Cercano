package mcpstdio

import (
	"context"
	"reflect"
	"testing"
)

func TestLaunchValidationBeforeFactory(t *testing.T) {
	base := LaunchConfig{Executable: "/fake-test-executable", Socket: "/fake-socket", Environment: []string{}}
	for _, tc := range []struct {
		name   string
		change func(*LaunchConfig, *Limits)
	}{
		{"relative executable", func(c *LaunchConfig, _ *Limits) { c.Executable = "relative" }},
		{"relative socket", func(c *LaunchConfig, _ *Limits) { c.Socket = "relative" }},
		{"executable NUL", func(c *LaunchConfig, _ *Limits) { c.Executable += "\x00" }},
		{"socket NUL", func(c *LaunchConfig, _ *Limits) { c.Socket += "\x00" }},
		{"nil environment", func(c *LaunchConfig, _ *Limits) { c.Environment = nil }},
		{"empty entry", func(c *LaunchConfig, _ *Limits) { c.Environment = []string{""} }},
		{"empty key", func(c *LaunchConfig, _ *Limits) { c.Environment = []string{"=value"} }},
		{"missing equals", func(c *LaunchConfig, _ *Limits) { c.Environment = []string{"KEY"} }},
		{"key NUL", func(c *LaunchConfig, _ *Limits) { c.Environment = []string{"K\x00EY=value"} }},
		{"value NUL", func(c *LaunchConfig, _ *Limits) { c.Environment = []string{"KEY=val\x00ue"} }},
		{"duplicate key", func(c *LaunchConfig, _ *Limits) { c.Environment = []string{"KEY=first", "KEY=second"} }},
		{"frame", func(_ *LaunchConfig, l *Limits) { l.FrameBytes = 0 }},
		{"session", func(_ *LaunchConfig, l *Limits) { l.SessionBytes = l.FrameBytes - 1 }},
		{"response", func(_ *LaunchConfig, l *Limits) { l.ResponseBytes = 0 }},
		{"init", func(_ *LaunchConfig, l *Limits) { l.InitTimeout = 0 }},
		{"call", func(_ *LaunchConfig, l *Limits) { l.CallTimeout = 0 }},
		{"close", func(_ *LaunchConfig, l *Limits) { l.CloseTimeout = 0 }},
	} {
		t.Run(tc.name, func(t *testing.T) {
			config, bounds := base, limits()
			tc.change(&config, &bounds)
			called := false
			e, err := newProcess(context.Background(), config, bounds, func(LaunchConfig) Factory {
				called = true
				return nil
			})
			if e != nil || err != ErrConfig || called {
				t.Fatalf("invalid configuration reached factory: %v %v %v", e, err, called)
			}
		})
	}
}

func TestLaunchEnvironmentSnapshot(t *testing.T) {
	for _, env := range [][]string{{}, {"KEY=a=b=c", "key=", "OTHER=value"}} {
		original := append([]string{}, env...)
		config := LaunchConfig{Executable: "/fake-test-executable", Socket: "/fake-socket", Environment: env}
		called := false
		_, err := newProcess(context.Background(), config, limits(), func(snapshot LaunchConfig) Factory {
			called = true
			if len(env) > 0 {
				env[0] = "KEY=mutated"
			}
			return func(context.Context) (*Child, error) {
				if snapshot.Environment == nil || !reflect.DeepEqual(snapshot.Environment, original) {
					t.Fatal("environment was not independently copied")
				}
				return nil, ErrExchange
			}
		})
		if !called || err != ErrExchange {
			t.Fatalf("valid configuration rejected: %v", err)
		}
	}
}
