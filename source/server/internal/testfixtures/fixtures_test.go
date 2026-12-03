package testfixtures

import (
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestOpen_ReturnsExistingPath(t *testing.T) {
	dir := Open(t, "_testdata/loader-smoke")
	if _, err := os.Stat(filepath.Join(dir, "a.txt")); err != nil {
		t.Fatalf("expected a.txt inside %s: %v", dir, err)
	}
	if _, err := os.Stat(filepath.Join(dir, "sub", "b.txt")); err != nil {
		t.Fatalf("expected sub/b.txt inside %s: %v", dir, err)
	}
}

func TestOpen_UnknownFixtureFailsWithList(t *testing.T) {
	tt := &capturingT{T: t}
	Open(tt, "no-such-fixture-anywhere")
	if !tt.failed {
		t.Fatal("expected Open to mark test as failed for unknown fixture")
	}
	if !strings.Contains(tt.fatalMsg, "no-such-fixture-anywhere") {
		t.Errorf("fatal msg = %q, want it to name the missing fixture", tt.fatalMsg)
	}
}

func TestCopy_ProducesDistinctSandboxedCopies(t *testing.T) {
	a := Copy(t, "_testdata/loader-smoke")
	b := Copy(t, "_testdata/loader-smoke")
	if a == b {
		t.Fatalf("expected distinct sandbox paths, got %s twice", a)
	}
	for _, dir := range []string{a, b} {
		if filepath.Dir(dir) != filepath.Clean(os.TempDir()) {
			t.Errorf("copy %s is not under the temporary root %s", dir, os.TempDir())
		}
		if _, err := os.Stat(filepath.Join(dir, "a.txt")); err != nil {
			t.Errorf("a.txt missing in copy %s: %v", dir, err)
		}
		if _, err := os.Stat(filepath.Join(dir, "sub", "b.txt")); err != nil {
			t.Errorf("sub/b.txt missing in copy %s: %v", dir, err)
		}
	}

	src := Open(t, "_testdata/loader-smoke")
	original, err := os.ReadFile(filepath.Join(src, "a.txt"))
	if err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(a, "a.txt"), append([]byte("changed: "), original...), 0600); err != nil {
		t.Fatalf("mutate copied fixture: %v", err)
	}
	for _, dir := range []string{src, b} {
		got, err := os.ReadFile(filepath.Join(dir, "a.txt"))
		if err != nil || string(got) != string(original) {
			t.Errorf("mutation leaked to %s: got %q, want %q (err: %v)", dir, got, original, err)
		}
	}
}

func TestCopy_CleansUpAtTestEnd(t *testing.T) {
	t.Setenv("KEEP_SANDBOX", "")
	checkCopyCleanup(t, false, false)
}

func TestCopy_KeepSandboxOnFailureWhenEnvSet(t *testing.T) {
	t.Setenv("KEEP_SANDBOX", "1")
	checkCopyCleanup(t, true, true)
}

func TestCopy_KeepSandboxStillCleansUpOnSuccess(t *testing.T) {
	t.Setenv("KEEP_SANDBOX", "1")
	checkCopyCleanup(t, false, false)
}

func TestCopy_CleansUpOnFailureWithoutKeep(t *testing.T) {
	t.Setenv("KEEP_SANDBOX", "")
	checkCopyCleanup(t, true, false)
}

func checkCopyCleanup(t *testing.T, failed, wantKept bool) {
	t.Helper()
	fake := &fakeTB{TB: t}
	copyPath := Copy(fake, "_testdata/loader-smoke")
	t.Cleanup(func() {
		if err := os.RemoveAll(copyPath); err != nil {
			t.Errorf("remove test sandbox %s: %v", copyPath, err)
		}
	})
	if _, err := os.Stat(copyPath); err != nil {
		t.Fatalf("sandbox copy missing immediately after Copy: %v", err)
	}
	fake.failed = failed
	fake.runCleanups()
	_, err := os.Stat(copyPath)
	if wantKept && err != nil {
		t.Errorf("expected sandbox %s preserved, stat err = %v", copyPath, err)
	} else if !wantKept && !os.IsNotExist(err) {
		t.Errorf("expected sandbox %s removed, stat err = %v", copyPath, err)
	}
}

type capturingT struct {
	*testing.T
	failed   bool
	fatalMsg string
}

func (c *capturingT) Fatal(args ...any) {
	c.failed = true
	if len(args) > 0 {
		if s, ok := args[0].(string); ok {
			c.fatalMsg = s
		}
	}
}

func (c *capturingT) Fatalf(format string, args ...any) {
	c.failed = true
	c.fatalMsg = format
	for _, a := range args {
		c.fatalMsg += " " + asString(a)
	}
}

func asString(v any) string {
	if s, ok := v.(string); ok {
		return s
	}
	return ""
}

// fakeTB lets tests simulate failure and run the registered cleanups without
// failing the enclosing test. Other methods report through the real test.
type fakeTB struct {
	testing.TB
	failed   bool
	cleanups []func()
}

func (f *fakeTB) Failed() bool      { return f.failed }
func (f *fakeTB) Cleanup(fn func()) { f.cleanups = append(f.cleanups, fn) }
func (f *fakeTB) runCleanups() {
	for i := len(f.cleanups) - 1; i >= 0; i-- {
		f.cleanups[i]()
	}
}
