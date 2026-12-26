//go:build darwin && cgo

package brewrestart

import (
	"bufio"
	"context"
	"errors"
	"os"
	"os/exec"
	"path/filepath"
	"syscall"
	"testing"
)

var errUnreadableMap = errors.New("memory map unreadable")

func unreadableMap(context.Context, int) ([]mappedFile, error) { return nil, errUnreadableMap }

// A process that cannot be named by path is decided by its memory map: the
// generation binary refuses, a readable map without it admits, doubt refuses.
func TestPreparedAbsenceMemoryMapDecision(t *testing.T) {
	other := mappedFile{Path: "/work/target/release/tool", Device: 1, Inode: 2}
	library := mappedFile{Path: "/usr/lib/dyld", Device: 1, Inode: 3}
	image := mappedFile{Path: "/prepared/cercano", Device: 1, Inode: 4}
	for _, tc := range []struct {
		name, executable string
		argv             []string
		files            []mappedFile
		mapErr           error
		admitted         bool
		present          bool
	}{
		{"relative-unrelated", "target/release/tool", []string{"target/release/tool"}, []mappedFile{other, library}, nil, true, false},
		{"empty-unrelated", "", nil, []mappedFile{other, library}, nil, true, false},
		{"relative-generation", "./cercano", []string{"./cercano", "development-host"}, []mappedFile{image, library}, nil, false, true},
		{"relative-generation-not-first", "./cercano", []string{"./cercano"}, []mappedFile{library, image}, nil, false, true},
		{"relative-generation-model-host", "./cercano", []string{"./cercano", "model-host"}, []mappedFile{image, library}, nil, true, false},
		{"relative-generation-no-argv", "./cercano", nil, []mappedFile{image}, nil, false, true},
		{"map-unreadable", "target/release/tool", nil, nil, errUnreadableMap, false, false},
		{"map-denied", "target/release/tool", nil, nil, syscall.EPERM, false, false},
		{"map-empty", "target/release/tool", nil, nil, nil, false, false},
		{"unnamed-mapped-file", "target/release/tool", nil, []mappedFile{other, {Device: 1, Inode: 9}}, nil, false, false},
		{"exited-during-scan", "target/release/tool", nil, nil, syscall.ESRCH, true, false},
	} {
		t.Run(tc.name, func(t *testing.T) {
			err := verifyPreparedWritersAbsent(context.Background(), "/prepared",
				func() ([]int, error) { return []int{123}, nil },
				func(int) (string, []string, error) { return tc.executable, tc.argv, nil },
				func(int) (Identity, error) { t.Fatal("identity fallback used"); return Identity{}, nil },
				func(_ context.Context, pid int) ([]mappedFile, error) {
					if pid != 123 {
						t.Fatal(pid)
					}
					return tc.files, tc.mapErr
				})
			if (err == nil) != tc.admitted || errors.Is(err, ErrPreparedProcessPresent) != tc.present {
				t.Fatalf("admitted=%v present=%v, got %v", tc.admitted, tc.present, err)
			}
			if tc.mapErr != nil && !tc.admitted && !errors.Is(err, tc.mapErr) {
				t.Fatalf("lost cause: %v", err)
			}
		})
	}
}

// A path that is an absolute name needs no memory map.
func TestPreparedAbsenceAbsolutePathSkipsMemoryMap(t *testing.T) {
	for _, executable := range []string{"/other/cercano", "/prepared/cercano"} {
		err := verifyPreparedWritersAbsent(context.Background(), "/prepared",
			func() ([]int, error) { return []int{123}, nil },
			func(int) (string, []string, error) { return executable, nil, nil },
			func(int) (Identity, error) { return Identity{}, nil },
			func(context.Context, int) ([]mappedFile, error) { t.Fatal("memory map read"); return nil, nil })
		if errors.Is(err, ErrPreparedProcessPresent) != (executable == "/prepared/cercano") {
			t.Fatalf("%s: %v", executable, err)
		}
	}
}

// Native check with real processes and the real kernel memory map.
func TestPreparedGenerationRelativeLaunch(t *testing.T) {
	temp, err := filepath.EvalSymlinks(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	self, err := os.Executable()
	if err != nil {
		t.Fatal(err)
	}
	body, err := os.ReadFile(self)
	if err != nil {
		t.Fatal(err)
	}
	generation, work := filepath.Join(temp, "generation"), filepath.Join(temp, "work")
	install := func(path string) {
		t.Helper()
		if err := os.MkdirAll(filepath.Dir(path), 0700); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(path, body, 0700); err != nil {
			t.Fatal(err)
		}
	}
	install(filepath.Join(generation, "cercano"))
	install(filepath.Join(work, "target", "release", "tool"))
	store := filepath.Join(temp, "store.db")
	// Start by a relative name, as a shell does for "target/release/tool".
	start := func(dir, name string, args ...string) (int, func()) {
		t.Helper()
		child := &exec.Cmd{Path: name, Args: append([]string{name}, args...), Dir: dir, Env: append(os.Environ(), "PREPARED_ROLE_CHILD=1")}
		in, _ := child.StdinPipe()
		out, _ := child.StdoutPipe()
		if err := child.Start(); err != nil {
			t.Fatal(err)
		}
		if line, err := bufio.NewReader(out).ReadString('\n'); err != nil || line != "ready\n" {
			t.Fatalf("%s readiness: %q %v", name, line, err)
		}
		if saved, _, err := recoveryProcessArguments(child.Process.Pid); err != nil || filepath.IsAbs(saved) {
			t.Fatalf("%s: fixture needs a relative saved path, got %q %v", name, saved, err)
		}
		stopped := false
		return child.Process.Pid, func() {
			if !stopped {
				stopped = true
				in.Close()
				child.Wait()
			}
		}
	}
	check := func(pids ...int) error {
		return verifyPreparedWritersAbsent(context.Background(), generation, func() ([]int, error) { return pids, nil }, recoveryProcessArguments, Inspect, mappedFiles)
	}

	tool, stopTool := start(work, "target/release/tool", "--flag")
	defer stopTool()
	if err := check(tool); err != nil {
		t.Fatalf("unrelated program started by a relative path blocked recovery: %v", err)
	}
	if err := os.Remove(filepath.Join(work, "target", "release", "tool")); err != nil {
		t.Fatal(err)
	}
	if _, err := Inspect(tool); err == nil {
		t.Fatal("fixture: path lookup still works after unlink")
	}
	if err := check(tool); err != nil {
		t.Fatalf("unrelated program with a deleted binary blocked recovery: %v", err)
	}
	// Production wiring, all processes of this user, with that program running.
	if err := VerifyPreparedWritersAbsent(context.Background(), generation, store); err != nil {
		t.Fatalf("whole-machine check refused: %v", err)
	}

	model, stopModel := start(generation, "./cercano", "model-host")
	defer stopModel()
	if err := check(tool, model); err != nil {
		t.Fatalf("model host started by a relative path blocked recovery: %v", err)
	}
	host, stopHost := start(generation, "./cercano", "development-host")
	defer stopHost()
	if err := check(tool, model, host); !errors.Is(err, ErrPreparedProcessPresent) {
		t.Fatalf("generation host started by a relative path admitted: %v", err)
	}
	// The kernel keeps naming an unlinked image.
	if err := os.Remove(filepath.Join(generation, "cercano")); err != nil {
		t.Fatal(err)
	}
	if err := check(tool, model, host); !errors.Is(err, ErrPreparedProcessPresent) {
		t.Fatalf("unlinked generation host started by a relative path admitted: %v", err)
	}
	stopHost()
	if err := check(tool, model, host); err != nil {
		t.Fatalf("recovery still blocked after the host exited: %v", err)
	}
}

// While the generation binary is on disk, file identity decides, not the name.
// The kernel may report either name of a file that has two.
func TestPreparedGenerationSecondName(t *testing.T) {
	temp, err := filepath.EvalSymlinks(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	self, err := os.Executable()
	if err != nil {
		t.Fatal(err)
	}
	body, err := os.ReadFile(self)
	if err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(temp, "cercano"), body, 0700); err != nil {
		t.Fatal(err)
	}
	if err := os.Link(filepath.Join(temp, "cercano"), filepath.Join(temp, "alias")); err != nil {
		t.Fatal(err)
	}
	child := &exec.Cmd{Path: "./alias", Args: []string{"./alias", "development-host"}, Dir: temp, Env: append(os.Environ(), "PREPARED_ROLE_CHILD=1")}
	in, _ := child.StdinPipe()
	out, _ := child.StdoutPipe()
	if err := child.Start(); err != nil {
		t.Fatal(err)
	}
	defer func() { in.Close(); child.Wait() }()
	if line, err := bufio.NewReader(out).ReadString('\n'); err != nil || line != "ready\n" {
		t.Fatalf("readiness: %q %v", line, err)
	}
	check := func() error {
		return verifyPreparedWritersAbsent(context.Background(), temp, func() ([]int, error) { return []int{child.Process.Pid}, nil }, recoveryProcessArguments, Inspect, mappedFiles)
	}
	if err := check(); !errors.Is(err, ErrPreparedProcessPresent) {
		t.Fatalf("generation binary under a second name admitted: %v", err)
	}
	if err := os.Remove(filepath.Join(temp, "alias")); err != nil {
		t.Fatal(err)
	}
	if err := check(); !errors.Is(err, ErrPreparedProcessPresent) {
		t.Fatalf("generation binary admitted after its second name was removed: %v", err)
	}
}
