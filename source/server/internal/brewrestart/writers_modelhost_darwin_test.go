//go:build darwin && cgo

package brewrestart

import (
	"bufio"
	"context"
	"errors"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"syscall"
	"testing"
)

// A role child must hold its role in argv[1], so it cannot use a -test.run
// flag. It parks here before the test framework reads the arguments.
func init() {
	if os.Getenv("PREPARED_ROLE_CHILD") != "1" {
		return
	}
	fmt.Println("ready")
	io.Copy(io.Discard, os.Stdin)
	os.Exit(0)
}

// The shared model host outlives the host that launched it and never opens the
// conversation store. It must not block recovery of that host's conversations.
func TestPreparedAbsenceModelHostRole(t *testing.T) {
	for _, tc := range []struct {
		name    string
		argv    []string
		cause   error
		present bool
	}{
		{"model-host", []string{"/prepared/cercano", "model-host"}, nil, false},
		{"development-host", []string{"/prepared/cercano", "development-host", "--host", "h"}, nil, true},
		{"worker", []string{"/prepared/cercano", "worker", "--socket", "s"}, nil, true},
		{"mcp-client", []string{"/prepared/cercano", "--mcp", "--grpc-addr", "a"}, nil, true},
		{"agent", []string{"/prepared/cercano"}, nil, true},
		{"flag-before-role", []string{"/prepared/cercano", "--server", "model-host"}, nil, true},
		{"no-argv", nil, nil, true},
		{"argv-denied", []string{"/prepared/cercano", "model-host"}, syscall.EPERM, true},
	} {
		t.Run(tc.name, func(t *testing.T) {
			err := verifyPreparedWritersAbsent(context.Background(), "/prepared",
				func() ([]int, error) { return []int{123}, nil },
				func(int) (string, []string, error) {
					if tc.cause != nil {
						return "", nil, tc.cause
					}
					return "/prepared/cercano", tc.argv, nil
				},
				func(int) (Identity, error) { return Identity{Executable: "/prepared/cercano"}, nil }, unreadableMap)
			if errors.Is(err, ErrPreparedProcessPresent) != tc.present {
				t.Fatalf("present=%v, got %v", tc.present, err)
			}
			if !tc.present && err != nil {
				t.Fatalf("model host refused: %v", err)
			}
		})
	}
}

// Native check: real processes and real kernel arguments. The process list is
// limited to the children started here, so unrelated processes on the machine
// cannot change the result.
func TestPreparedGenerationModelHostSurvivor(t *testing.T) {
	root, err := filepath.EvalSymlinks(t.TempDir())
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
	binary := filepath.Join(root, "cercano")
	if err := os.WriteFile(binary, body, 0700); err != nil {
		t.Fatal(err)
	}
	start := func(role string) (int, func()) {
		child := exec.Command(binary, role)
		child.Env = append(os.Environ(), "PREPARED_ROLE_CHILD=1")
		in, _ := child.StdinPipe()
		out, _ := child.StdoutPipe()
		if err := child.Start(); err != nil {
			t.Fatal(err)
		}
		if line, err := bufio.NewReader(out).ReadString('\n'); err != nil || line != "ready\n" {
			t.Fatalf("%s readiness: %q %v", role, line, err)
		}
		return child.Process.Pid, func() { in.Close(); child.Wait() }
	}
	check := func(pids ...int) error {
		return verifyPreparedWritersAbsent(context.Background(), root, func() ([]int, error) { return pids, nil }, recoveryProcessArguments, Inspect, mappedFiles)
	}
	model, stopModel := start("model-host")
	defer stopModel()
	if err := check(model); err != nil {
		t.Fatalf("surviving model host blocked recovery: %v", err)
	}
	host, stopHost := start("development-host")
	err = check(model, host)
	stopHost()
	if !errors.Is(err, ErrPreparedProcessPresent) {
		t.Fatalf("live host of the same generation admitted: %v", err)
	}
	if err := check(model, host); err != nil {
		t.Fatalf("model host blocked recovery after the host exited: %v", err)
	}
}
