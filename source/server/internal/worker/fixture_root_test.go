package worker

import (
	"crypto/rand"
	"encoding/hex"
	"os"
	"path/filepath"
	"testing"
)

const workerFixtureBaseEnv = "CERCANO_WORKER_TEST_FIXTURE_BASE"

// ShortFixtureRootForTest allocates a private fixture without t.TempDir's
// test-name components or the potentially long TMPDIR. A protected harness
// can supply a private short parent; an explicit override never falls back.
// Exported only in tests for the subprocess fixtures in package worker_test.
func ShortFixtureRootForTest(t *testing.T, prefix string, maxBytes int) string {
	t.Helper()
	parent, configured := os.LookupEnv(workerFixtureBaseEnv)
	if !configured {
		parent = "/tmp" // short default for ordinary Unix test runs
	} else if !filepath.IsAbs(parent) {
		t.Fatalf("%s must be an absolute path", workerFixtureBaseEnv)
	}
	parent, err := filepath.EvalSymlinks(parent)
	if err != nil {
		t.Fatal(err)
	}

	var allocated string
	if !configured {
		allocated, err = os.MkdirTemp(parent, prefix)
	} else {
		info, statErr := os.Stat(parent)
		if statErr != nil {
			t.Fatal(statErr)
		}
		if !info.IsDir() || info.Mode().Perm() != 0700 {
			t.Fatalf("%s must resolve to a private directory (0700): %q", workerFixtureBaseEnv, parent)
		}
		// Use as many random hex digits as fit, reserving names atomically.
		// The policy fixture also has to leave room for its resources child.
		n := min(8, maxBytes-len(filepath.Join(parent, "x"))+1)
		if n < 2 {
			t.Fatalf("%s resolved path %q leaves no room for a private fixture within %d bytes", workerFixtureBaseEnv, parent, maxBytes)
		}
		for range 32 {
			var nonce [4]byte
			if _, err := rand.Read(nonce[:]); err != nil {
				t.Fatal(err)
			}
			allocated = filepath.Join(parent, hex.EncodeToString(nonce[:])[:n])
			err = os.Mkdir(allocated, 0700)
			if !os.IsExist(err) {
				break
			}
		}
	}
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() {
		if err := os.RemoveAll(allocated); err != nil {
			t.Errorf("remove worker fixture root: %v", err)
		}
	})
	root, err := filepath.EvalSymlinks(allocated)
	if err != nil {
		t.Fatal(err)
	}
	if root != allocated || filepath.Dir(root) != parent {
		t.Fatalf("worker fixture root escaped its allocation: %q", root)
	}
	info, err := os.Stat(root)
	if err != nil {
		t.Fatal(err)
	}
	if !info.IsDir() || info.Mode().Perm() != 0700 || len(root) > maxBytes {
		t.Fatalf("worker fixture root must be private and at most %d bytes: %q (%v)", maxBytes, root, info.Mode())
	}
	return root
}
