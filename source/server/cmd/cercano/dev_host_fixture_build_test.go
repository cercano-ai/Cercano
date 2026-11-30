package main

import (
	"errors"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"sync"
	"testing"
)

// Only the tagged host executables are shared. The cache is lazy so selecting
// an untagged or short test never builds either fixture.
var (
	devHostFixtureA = devHostFixtureBuild{version: "fixture-build-exact"}
	devHostFixtureB = devHostFixtureBuild{version: "fixture-build-B"}
)

type devHostFixtureBuild struct {
	version string
	once    sync.Once
	dir     string
	err     error
}

func TestMain(m *testing.M) {
	code := m.Run()
	for _, fixture := range []*devHostFixtureBuild{&devHostFixtureA, &devHostFixtureB} {
		if fixture.dir != "" {
			if err := os.RemoveAll(fixture.dir); err != nil {
				fmt.Fprintf(os.Stderr, "remove %s build directory: %v\n", fixture.version, err)
				code = 1
			}
		}
	}
	os.Exit(code)
}

// copyTo installs a regular executable in the caller's private generation.
// Hosts and workers never execute from the cache or share runtime files.
func (f *devHostFixtureBuild) copyTo(t *testing.T, dst string) {
	t.Helper()
	f.once.Do(func() {
		f.dir, f.err = os.MkdirTemp("", "cercano-"+f.version+"-")
		if f.err != nil {
			return
		}
		build := exec.Command("go", "build", "-tags=devhostfixture", "-ldflags=-X main.version="+f.version, "-o", filepath.Join(f.dir, "cercano"), ".")
		if output, err := devHostBuild(t, build, f.dir); err != nil {
			f.err = fmt.Errorf("compile %s: %w\n%s", f.version, err, output)
		}
	})
	if f.err != nil {
		t.Fatal(f.err)
	}
	if err := copyDevHostExecutable(filepath.Join(f.dir, "cercano"), dst); err != nil {
		t.Fatalf("copy %s into generation: %v", f.version, err)
	}
}

func copyDevHostExecutable(src, dst string) error {
	in, err := os.Open(src)
	if err != nil {
		return err
	}
	defer in.Close()
	out, err := os.OpenFile(dst, os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0700)
	if err != nil {
		return err
	}
	_, err = io.Copy(out, in)
	return errors.Join(err, out.Close())
}

func TestDevHostFixtureExecutableCopy(t *testing.T) {
	src := filepath.Join(t.TempDir(), "cercano")
	if err := os.WriteFile(src, []byte("fixture bytes"), 0600); err != nil {
		t.Fatal(err)
	}
	original, err := os.Stat(src)
	if err != nil {
		t.Fatal(err)
	}
	for i := 0; i < 2; i++ {
		dst := filepath.Join(t.TempDir(), "cercano")
		if err := copyDevHostExecutable(src, dst); err != nil {
			t.Fatal(err)
		}
		info, err := os.Lstat(dst)
		if err != nil {
			t.Fatal(err)
		}
		if !info.Mode().IsRegular() || os.SameFile(info, original) {
			t.Fatalf("%s is not an independent regular file", dst)
		}
		if got, err := os.ReadFile(dst); err != nil || string(got) != "fixture bytes" {
			t.Fatalf("copied bytes = %q, %v", got, err)
		}
		if err := os.WriteFile(dst, []byte("changed copy"), 0600); err != nil {
			t.Fatal(err)
		}
		if got, err := os.ReadFile(src); err != nil || string(got) != "fixture bytes" {
			t.Fatalf("copy aliases shared build: %q, %v", got, err)
		}
	}
}
