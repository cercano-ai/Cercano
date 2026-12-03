package main

import (
	"crypto/rand"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"testing"

	"cercano/source/server/internal/worker"
)

// newShortFixtureRoot allocates a private root for fixtures that spawn workers.
// Qualification supplies a short base inside its sandbox; direct test runs
// retain the short /tmp fallback. The caller owns cleanup of the child only.
func newShortFixtureRoot(t *testing.T, prefix string) string {
	t.Helper()
	const env = "CERCANO_CLOSE_PROBE_WORKER_BASE"
	base := os.Getenv(env)
	if base == "" {
		dir, err := os.MkdirTemp("/tmp", prefix)
		if err != nil {
			t.Fatal(err)
		}
		return dir
	}
	if !filepath.IsAbs(base) {
		t.Fatalf("%s must be an absolute path", env)
	}
	base, err := filepath.EvalSymlinks(base)
	if err != nil {
		t.Fatalf("%s: %v", env, err)
	}
	info, err := os.Stat(base)
	if err != nil {
		t.Fatalf("%s: %v", env, err)
	}
	if !info.IsDir() || info.Mode().Perm()&0077 != 0 {
		t.Fatalf("%s must be a private directory: %s", env, base)
	}
	// MkdirTemp's decimal suffix can exhaust the remaining socket budget.
	if len(filepath.Join(base, "0000")) > worker.MaxWorkerResourceRootBytes {
		t.Fatalf("%s leaves no room for a private host directory within the %d-byte worker resource root limit: %s", env, worker.MaxWorkerResourceRootBytes, base)
	}
	var suffix [2]byte
	for range 32 {
		rand.Read(suffix[:])
		dir := filepath.Join(base, fmt.Sprintf("%x", suffix))
		err := os.Mkdir(dir, 0700)
		if errors.Is(err, os.ErrExist) {
			continue
		}
		if err != nil {
			t.Fatal(err)
		}
		return dir
	}
	t.Fatalf("%s: could not reserve a unique host directory in %s", env, base)
	return ""
}

func shortFixtureRoot(t *testing.T, prefix string) string {
	t.Helper()
	dir := newShortFixtureRoot(t, prefix)
	t.Cleanup(func() {
		if err := os.RemoveAll(dir); err != nil {
			t.Errorf("remove fixture root: %v", err)
		}
	})
	resolved, err := filepath.EvalSymlinks(dir)
	if err != nil {
		t.Fatal(err)
	}
	return resolved
}
