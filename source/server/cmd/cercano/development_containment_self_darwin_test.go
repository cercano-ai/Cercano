//go:build darwin && cgo

package main

import (
	"context"
	"crypto/sha256"
	"errors"
	"fmt"
	"io"
	"net"
	"net/netip"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"cercano/source/server/internal/brewrestart"
	pb "cercano/source/server/pkg/proto"
)

const (
	selfContainmentScenario = "CERCANO_SELF_CONTAINMENT"
	selfContainmentState    = "CERCANO_SELF_CONTAINMENT_STATE"
	selfContainmentHost     = "0123456789abcdef0123456789abcdef"
)

// The child must carry its role in argv[1], so it is entered before the test
// framework parses arguments. It is the destination host executing recovery.
func init() {
	switch scenario := os.Getenv(selfContainmentScenario); scenario {
	case "":
		return
	case "park":
		fmt.Println("ready")
		io.Copy(io.Discard, os.Stdin)
		os.Exit(0)
	default:
		if err := runSelfContainment(scenario, os.Getenv(selfContainmentState)); err != nil {
			fmt.Println("RESULT", err)
			os.Exit(1)
		}
		fmt.Println("RESULT used")
		os.Exit(0)
	}
}

func runSelfContainment(scenario, state string) error {
	executable, err := os.Executable()
	if err != nil {
		return err
	}
	generation := filepath.Dir(executable)
	source := &pb.LifecycleIdentity{Host: "source", Build: "build", Store: filepath.Join(state, "store.db"), Contract: "contract", Schema: 2}
	destination := &pb.LifecycleIdentity{Host: selfContainmentHost, Build: "build", Store: source.Store, Contract: "contract", Schema: 2}
	listener, err := net.Listen("tcp4", "127.0.0.1:0")
	if err != nil {
		return err
	}
	defer listener.Close()
	base := filepath.Join(state, "hosts", fmt.Sprintf("%x", sha256.Sum256([]byte(generation))))
	if err := launchExclusive(base+".json", launchSelection{Identity: source, Endpoint: "127.0.0.1:1"}); err != nil {
		return err
	}
	if err := launchExclusive(base+".starting", map[string]string{"host": source.Host, "generation": generation}); err != nil {
		return err
	}
	if err := os.WriteFile(base+".lock", nil, 0600); err != nil {
		return err
	}
	record := launchSelection{Identity: destination, Endpoint: listener.Addr().String()}
	switch scenario {
	case "foreign-endpoint":
		record.Endpoint = "127.0.0.1:2"
	case "changed-build":
		record.Identity = &pb.LifecycleIdentity{Host: destination.Host, Build: "other", Store: source.Store, Contract: "contract", Schema: 2}
	}
	if scenario != "unrecorded" {
		if err := launchExclusive(base+"-"+destination.Host+".json", record); err != nil {
			return err
		}
	}
	// None of these other processes may inherit the destination's exclusion.
	others := map[string][]string{
		"live-source":  {"development-host", "--generation", generation, "--host", source.Host},
		"other-host":   {"development-host", "--generation", generation, "--host", "other"},
		"same-argv":    os.Args[1:],
		"child-worker": {"worker", "--socket", filepath.Join(state, "w.sock")},
	}
	if args, ok := others[scenario]; ok {
		child := exec.Command(executable, args...)
		child.Env = append(os.Environ(), selfContainmentScenario+"=park")
		in, err := child.StdinPipe()
		if err != nil {
			return err
		}
		out, err := child.StdoutPipe()
		if err != nil {
			return err
		}
		if err := child.Start(); err != nil {
			return err
		}
		defer func() { in.Close(); child.Wait() }()
		if _, err := io.ReadFull(out, make([]byte, len("ready\n"))); err != nil {
			return err
		}
	}

	adapter := newDevelopmentContainedSource(state, destination)
	adapter.authenticate = nil
	stopped := scenario == "already-dead"
	adapter.inspect = func(context.Context, string, netip.AddrPort) (brewrestart.Identity, error) {
		if stopped {
			return brewrestart.Identity{}, errors.New("source listener not found")
		}
		return brewrestart.Identity{PID: 42, StartSeconds: 1, Executable: executable}, nil
	}
	adapter.stop = func(context.Context, string, netip.AddrPort, brewrestart.Identity, func() error) error {
		stopped = true
		return nil
	}
	ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
	defer cancel()
	snapshot, err := adapter.Prepare(ctx, source)
	if err != nil {
		return fmt.Errorf("prepare: %w", err)
	}
	used := false
	err = adapter.WithStoppedSource(ctx, source, snapshot, func() error { return nil }, func(context.Context) error { used = true; return nil })
	if (err == nil) != used {
		return fmt.Errorf("inconsistent use=%v: %w", used, err)
	}
	if err != nil {
		// The deadline can expire inside a scan, which hides the blocking process.
		// Observe once more, so an unrelated failure cannot pass as a refusal.
		if again := adapter.preparedAbsent(context.Background(), source.Host, generation, source.Store); !errors.Is(again, brewrestart.ErrPreparedProcessPresent) {
			return fmt.Errorf("unexpected refusal: %w; then %v", err, again)
		}
		return fmt.Errorf("%w: %w", brewrestart.ErrPreparedProcessPresent, err)
	}
	return nil
}

// A fresh host of the same build runs recovery itself. It must not wait for its
// own exit, and every other process of that generation must still refuse.
func TestSameGenerationDestinationRecovery(t *testing.T) {
	self, err := os.Executable()
	if err != nil {
		t.Fatal(err)
	}
	for _, tc := range []struct {
		scenario string
		admitted bool
	}{
		{"self", true},
		{"already-dead", true},
		{"live-source", false},
		{"other-host", false},
		{"same-argv", false},
		{"child-worker", false},
		{"unrecorded", false},
		{"foreign-endpoint", false},
		{"changed-build", false},
	} {
		t.Run(tc.scenario, func(t *testing.T) {
			state, err := filepath.EvalSymlinks(t.TempDir())
			if err != nil {
				t.Fatal(err)
			}
			generation := filepath.Join(state, "generation")
			for _, dir := range []string{generation, filepath.Join(state, "hosts")} {
				if err := os.Mkdir(dir, 0700); err != nil {
					t.Fatal(err)
				}
			}
			binary := filepath.Join(generation, "cercano")
			if err := copyDevHostExecutable(self, binary); err != nil {
				t.Fatal(err)
			}
			ctx, cancel := context.WithTimeout(context.Background(), 20*time.Second)
			defer cancel()
			child := exec.CommandContext(ctx, binary, "development-host", "--state", state, "--generation", generation, "--host", selfContainmentHost)
			child.Env = append(os.Environ(), selfContainmentScenario+"="+tc.scenario, selfContainmentState+"="+state)
			out, err := child.CombinedOutput()
			admitted := err == nil && strings.Contains(string(out), "RESULT used")
			refused := err != nil && strings.Contains(string(out), brewrestart.ErrPreparedProcessPresent.Error()) && !strings.Contains(string(out), "unexpected refusal")
			if admitted != tc.admitted || refused == tc.admitted {
				t.Fatalf("admitted=%v refused=%v err=%v\n%s", admitted, refused, err, out)
			}
		})
	}
}
