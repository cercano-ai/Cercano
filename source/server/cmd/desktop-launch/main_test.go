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
)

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
	selectSession := func(ctx context.Context, state, root string) (string, error) {
		calls++
		if _, ok := ctx.Deadline(); !ok || state != "" || root != "" {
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
