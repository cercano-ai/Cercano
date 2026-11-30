package mcpstdio

import (
	"context"
	"fmt"
	"reflect"
	"strings"
	"testing"
)

func TestLaunchConfigFormatRedacted(t *testing.T) {
	config := LaunchConfig{
		Executable:  "/MCPSTDIO_REVIEW_EXECUTABLE_SYNTHETIC_ONLY",
		Socket:      "/MCPSTDIO_REVIEW_SOCKET_SYNTHETIC_ONLY",
		Environment: []string{"MCPSTDIO_REVIEW_SECRET=SYNTHETIC_ONLY_SENTINEL"},
	}
	for _, tc := range []struct {
		name  string
		value any
	}{
		{"value", config},
		{"pointer", &config},
	} {
		t.Run(tc.name, func(t *testing.T) {
			// Include every standard verb dispatched to Format, diagnostic flags,
			// width, precision, and an unsupported verb. No real environment is read.
			// %T and %p bypass Format; see the documented fmt limitation.
			for _, format := range []string{
				"%v", "%+v", "%#v", "%s", "%q", "%x", "%X", "%d",
				"%b", "%o", "%O", "%c", "%U", "%e", "%E", "%f", "%F",
				"%g", "%G", "%t", "%020.5v", "%Z",
			} {
				t.Run(format, func(t *testing.T) {
					got := fmt.Sprintf(format, tc.value)
					for _, sentinel := range []string{config.Executable, config.Socket, "MCPSTDIO_REVIEW_SECRET", "SYNTHETIC_ONLY_SENTINEL"} {
						if strings.Contains(got, sentinel) {
							t.Errorf("synthetic configuration disclosed: %s", got)
						}
					}
					if got != "mcpstdio.LaunchConfig[REDACTED]" {
						t.Errorf("got %q; want static redacted output", got)
					}
				})
			}
		})
	}
}

func TestLaunchValidationBeforeFactory(t *testing.T) {
	base := LaunchConfig{Executable: "/fake-test-executable", Socket: "/fake-socket", Environment: optOutEnvironment()}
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
			// Keep the required controls present in syntax-error cases so this
			// also exercises the existing explicit environment validation.
			if config.Environment != nil && !reflect.DeepEqual(config.Environment, base.Environment) {
				config.Environment = append(config.Environment, optOutEnvironment()...)
			}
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
	for _, env := range [][]string{optOutEnvironment(), append(optOutEnvironment(), "KEY=a=b=c", "key=", "OTHER=value")} {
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

// A fresh slice on every call, never a mutable global default.
func optOutEnvironment() []string {
	return []string{TelemetryDisabledEnv, DoNotTrackEnv, UpdateCheckDisabledEnv}
}

func TestCuaOptOutBeforeFactory(t *testing.T) {
	check := func(t *testing.T, env []string) {
		t.Helper()
		before := append([]string{}, env...)
		called := false
		e, err := newProcess(context.Background(), LaunchConfig{
			Executable: "/fake-test-executable", Socket: "/fake-socket", Environment: env,
		}, limits(), func(LaunchConfig) Factory { called = true; return nil })
		if e != nil || err != ErrConfig || called {
			t.Fatalf("opt-out rejection reached factory: %v %v %v", e, err, called)
		}
		if !reflect.DeepEqual(env, before) {
			t.Fatal("caller environment changed")
		}
	}
	t.Run("empty", func(t *testing.T) { check(t, []string{}) })
	for i, assignment := range optOutEnvironment() {
		key, _, _ := strings.Cut(assignment, "=")
		t.Run(key, func(t *testing.T) {
			env := optOutEnvironment()
			check(t, append(env[:i:i], env[i+1:]...))
			for _, value := range []string{"", "true", "0", "false", "1", "off", "FALSE", " false", "false ", " 1", "1 "} {
				if key+"="+value == assignment {
					continue
				}
				env = optOutEnvironment()
				env[i] = key + "=" + value
				check(t, env)
			}
			check(t, append(optOutEnvironment(), assignment))
			check(t, append(optOutEnvironment(), key+"=true"))
			check(t, append([]string{key + "=true"}, optOutEnvironment()...))
		})
	}
}

func TestGenericLaunchValidationStillAllowsEmptyEnvironment(t *testing.T) {
	if !validLaunchConfig(LaunchConfig{Executable: "/fake", Socket: "/socket", Environment: []string{}}) {
		t.Fatal("generic environment syntax must allow explicit empty slices")
	}
}
