package main

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"cercano/source/server/pkg/devmode"
)

func TestLaunchDevRepo(t *testing.T) {
	// Repo setup does not use launch policy or select a session.
	t.Setenv("CERCANO_LAUNCHED_DEVELOPMENT", "1")
	t.Setenv("CERCANO_DISABLE_CREDENTIALS", "invalid")
	selectSession := func(context.Context, string, string, bool) (string, error) {
		t.Fatal("repo setup selected a session")
		return "", nil
	}

	base, err := filepath.EvalSymlinks(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	makeRepo := func(name string) string {
		repo := filepath.Join(base, name)
		if err := os.MkdirAll(filepath.Join(repo, "source", "server", "cmd", "cercano"), 0700); err != nil {
			t.Fatal(err)
		}
		cli := filepath.Join(repo, "source", "clients", "cli")
		if err := os.MkdirAll(cli, 0700); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(filepath.Join(cli, "main.go"), nil, 0600); err != nil {
			t.Fatal(err)
		}
		return repo
	}
	cwdRepo := makeRepo("cwd repo")
	cwd := filepath.Join(cwdRepo, "source", "server")
	envRepo := makeRepo("env repo")
	explicitRepo := makeRepo("explicit repo")

	for _, tc := range []struct {
		name, cwd, env, wantRepo string
		args                     []string
		wantStatus               int
	}{
		{name: "explicit wins", cwd: cwd, env: envRepo, args: []string{"--dev-repo", explicitRepo}, wantRepo: explicitRepo},
		{name: "walk up before env", cwd: cwd, env: envRepo, args: []string{"--dev-repo", ""}, wantRepo: cwdRepo},
		{name: "env fallback", cwd: base, env: envRepo, args: []string{"--dev-repo", ""}, wantRepo: envRepo},
		{name: "invalid explicit does not fall back", cwd: cwd, env: envRepo, args: []string{"--dev-repo", base}, wantStatus: 1},
		{name: "not found", cwd: base, args: []string{"--dev-repo", ""}, wantStatus: 1},
		{name: "missing value", cwd: cwd, args: []string{"--dev-repo"}, wantStatus: 2},
		{name: "extra value", cwd: cwd, args: []string{"--dev-repo", "", explicitRepo}, wantStatus: 2},
	} {
		t.Run(tc.name, func(t *testing.T) {
			t.Chdir(tc.cwd)
			t.Setenv("CERCANO_REPO", tc.env)
			var out, diagnostic bytes.Buffer
			if code := launch(context.Background(), tc.args, &out, &diagnostic, selectSession); code != tc.wantStatus {
				t.Fatalf("exit %d, want %d; stderr: %q", code, tc.wantStatus, diagnostic.String())
			}
			if tc.wantStatus != 0 {
				if out.Len() != 0 || diagnostic.Len() == 0 {
					t.Fatalf("stdout = %q, stderr = %q; want only a diagnostic", out.String(), diagnostic.String())
				}
				return
			}
			if diagnostic.Len() != 0 {
				t.Fatalf("unexpected stderr: %q", diagnostic.String())
			}
			var result map[string]string
			if err := json.Unmarshal(out.Bytes(), &result); err != nil {
				t.Fatal(err)
			}
			if len(result) != 2 || result["repo"] != tc.wantRepo || result["prompt"] != devmode.DesktopDevKickoff(tc.wantRepo) {
				t.Fatalf("unexpected development-mode setup: %s", out.String())
			}
		})
	}
}

func TestRun(t *testing.T) {
	secretErr := errors.New("secret-value")
	for _, tc := range []struct {
		name, port, key, value, wantOut, wantDiagnostic string
		args                                            []string
		loadErr, dialErr                                error
		wantStatus                                      int
		wantLoad, wantDial                              bool
	}{
		{name: "success", port: "050052", wantOut: "50052\n", wantLoad: true, wantDial: true},
		{name: "arguments", args: []string{"secret-value"}, wantStatus: 2, wantDiagnostic: "expected no arguments"},
		{name: "development", key: "CERCANO_LAUNCHED_DEVELOPMENT", value: "1", wantStatus: 78, wantDiagnostic: "pinned agent selection is required"},
		{name: "installed", key: "CERCANO_RUNTIME_ROOT", value: "secret-value", wantStatus: 78, wantDiagnostic: "pinned agent selection is required"},
		{name: "prepared record", loadErr: errPinnedRequired, wantStatus: 78, wantLoad: true, wantDiagnostic: "pinned agent selection is required"},
		{name: "config error", loadErr: secretErr, wantStatus: 1, wantLoad: true, wantDiagnostic: "could not load local configuration"},
		{name: "not numeric", port: "secret-value", wantStatus: 1, wantLoad: true, wantDiagnostic: "invalid local agent port"},
		{name: "ephemeral port", port: "0", wantStatus: 1, wantLoad: true, wantDiagnostic: "invalid local agent port"},
		{name: "out of range", port: "65536", wantStatus: 1, wantLoad: true, wantDiagnostic: "invalid local agent port"},
		{name: "dial error", port: "50052", dialErr: secretErr, wantStatus: 1, wantLoad: true, wantDial: true, wantDiagnostic: "could not connect to or launch the local agent"},
	} {
		t.Run(tc.name, func(t *testing.T) {
			var stdout, stderr bytes.Buffer
			var loaded, dialed bool
			code := run(context.Background(), tc.args, &stdout, &stderr, func(key string) string {
				if key == tc.key {
					return tc.value
				}
				return ""
			}, func() (string, error) {
				loaded = true
				return tc.port, tc.loadErr
			}, func(ctx context.Context, addr string) error {
				dialed = true
				if addr != "localhost:50052" {
					t.Errorf("dial address = %q", addr)
				}
				if deadline, ok := ctx.Deadline(); !ok || time.Until(deadline) <= 0 || time.Until(deadline) > launchTimeout {
					t.Errorf("invalid dial deadline: %v (set: %t)", deadline, ok)
				}
				return tc.dialErr
			})
			if code != tc.wantStatus || stdout.String() != tc.wantOut {
				t.Errorf("got exit %d, stdout %q; want exit %d, stdout %q", code, stdout.String(), tc.wantStatus, tc.wantOut)
			}
			wantErr := ""
			if tc.wantDiagnostic != "" {
				wantErr = "desktop-launch: " + tc.wantDiagnostic + "\n"
				if tc.wantStatus == 78 {
					wantErr = "desktop-launch: pinned agent selection is required; local launch refused\n"
				}
			}
			if stderr.String() != wantErr {
				t.Errorf("stderr = %q, want %q", stderr.String(), wantErr)
			}
			if loaded != tc.wantLoad || dialed != tc.wantDial {
				t.Errorf("load called: %t, dial called: %t; want %t, %t", loaded, dialed, tc.wantLoad, tc.wantDial)
			}
		})
	}
}

func TestCancellationWhileDialIsBlocked(t *testing.T) {
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	release := make(chan struct{})
	defer close(release)
	var stdout, stderr bytes.Buffer
	status := make(chan int, 1)
	go func() {
		status <- run(ctx, nil, &stdout, &stderr, func(string) string { return "" }, func() (string, error) {
			return "50052", nil
		}, func(context.Context, string) error {
			cancel()
			<-release // Simulate waiting on the shared launch lock.
			return nil
		})
	}()
	select {
	case code := <-status:
		if code == 0 || stdout.Len() != 0 || !strings.Contains(stderr.String(), "timed out or was canceled") {
			t.Fatalf("got exit %d, stdout %q, stderr %q", code, stdout.String(), stderr.String())
		}
	case <-time.After(2 * time.Second):
		t.Fatal("helper did not return after cancellation")
	}
}

func TestLoadLocalPort(t *testing.T) {
	home := t.TempDir()
	t.Setenv("HOME", home)
	t.Setenv("USERPROFILE", home)
	t.Setenv("CERCANO_DEVELOPMENT_STATE", "")
	t.Setenv("CERCANO_DISABLE_CREDENTIALS", "0")
	t.Setenv("CERCANO_PORT", "50123")
	if port, err := loadLocalPort(); err != nil || port != "50123" {
		t.Fatalf("load with absent config: port %q, error %v", port, err)
	}
	state := filepath.Join(home, ".config", "cercano")
	if err := os.MkdirAll(state, 0700); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(state, "runtime-root.json"), []byte("unusable record"), 0600); err != nil {
		t.Fatal(err)
	}
	if _, err := loadLocalPort(); !errors.Is(err, errPinnedRequired) {
		t.Fatalf("load with prepared runtime: got %v, want pinned-selection refusal", err)
	}
}

func TestPreparedDesktopLaunch(t *testing.T) {
	t.Setenv("CERCANO_LAUNCHED_DEVELOPMENT", "0")
	t.Setenv("CERCANO_DISABLE_CREDENTIALS", "1")
	t.Setenv("CERCANO_RUNTIME_ROOT", t.TempDir())
	path := filepath.Join(t.TempDir(), "a session.json")
	var out, diagnostic bytes.Buffer
	calls := 0
	selectSession := func(ctx context.Context, state, root string, newInstance bool) (string, error) {
		calls++
		if _, ok := ctx.Deadline(); !ok || state != "" || root != "" || newInstance {
			t.Fatal("expected bounded environmental discovery")
		}
		if calls == 1 {
			return "", errors.New("private-detail")
		}
		return path, nil
	}
	if launch(context.Background(), nil, &out, &diagnostic, selectSession) != 78 || calls != 1 || out.Len() != 0 || strings.Contains(diagnostic.String(), "private-detail") {
		t.Fatal("unexpected fallback or disclosure")
	}
	if launch(context.Background(), nil, &out, &diagnostic, selectSession) != 0 || calls != 2 {
		t.Fatal("selection failed")
	}
	var result struct{ Session string }
	if json.Unmarshal(out.Bytes(), &result) != nil || result.Session != path {
		t.Fatal("wrong session")
	}
	t.Setenv("CERCANO_LAUNCHED_DEVELOPMENT", "1")
	if launch(context.Background(), nil, &out, &diagnostic, selectSession) != 78 || calls != 2 {
		t.Fatal("bypassed explicit pin requirement")
	}
}
