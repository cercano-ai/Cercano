package builtins

import (
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"testing"
)

// The vendored-ripgrep lookup must prefer an rg placed beside the server
// binary (what scripts/fetch-rg.sh installs) over any system rg on PATH, and
// must degrade to PATH-or-absent without erroring when nothing is vendored.

// TestRgExecutable_PrefersVendoredCopyBesideBinary writes a fake rg next to
// the test binary and asserts the lookup resolves to it.
func TestRgExecutable_PrefersVendoredCopyBesideBinary(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("shell-script fixture is not executable on windows")
	}
	exe, err := os.Executable()
	if err != nil {
		t.Skipf("cannot locate test binary: %v", err)
	}
	vendored := filepath.Join(filepath.Dir(exe), rgBinaryName())
	if _, err := os.Stat(vendored); err == nil {
		t.Skip("an rg already exists beside the test binary")
	}
	if err := os.WriteFile(vendored, []byte("#!/bin/sh\nexit 0\n"), 0o755); err != nil {
		t.Skipf("cannot write beside test binary: %v", err)
	}
	t.Cleanup(func() { _ = os.Remove(vendored) })
	if got := rgExecutable(); got != vendored {
		t.Fatalf("rgExecutable() = %q, want vendored %q", got, vendored)
	}
}

// TestRgExecutable_SkipsNonExecutableBesideBinary asserts a non-executable
// file beside the binary does not shadow a real ripgrep on PATH.
func TestRgExecutable_SkipsNonExecutableBesideBinary(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("exec-bit semantics differ on windows")
	}
	exe, err := os.Executable()
	if err != nil {
		t.Skipf("cannot locate test binary: %v", err)
	}
	vendored := filepath.Join(filepath.Dir(exe), rgBinaryName())
	if _, err := os.Stat(vendored); err == nil {
		t.Skip("an rg already exists beside the test binary")
	}
	if err := os.WriteFile(vendored, []byte("not executable\n"), 0o644); err != nil {
		t.Skipf("cannot write beside test binary: %v", err)
	}
	t.Cleanup(func() { _ = os.Remove(vendored) })

	got := rgExecutable()
	if pathRg, lookErr := exec.LookPath(rgBinaryName()); lookErr == nil {
		if got != pathRg {
			t.Fatalf("rgExecutable() = %q, want PATH ripgrep %q", got, pathRg)
		}
	} else if got != "" {
		t.Fatalf("rgExecutable() = %q, want empty when no rg is available", got)
	}
}
