//go:build !windows

package main

import (
	"bytes"
	"context"
	"crypto/sha256"
	"fmt"
	"io"
	"net"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"cercano/source/server/internal/conversation"
	"cercano/source/server/pkg/devhostauth"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
)

// The launch behind the CLI stuck-resume relaunch: the generation binary, given --new-instance beside a healthy host of
// the same build, spawns a second host without waiting on any launch lock.
func TestNewInstanceDirectLaunchBesideHealthyHost(t *testing.T) {
	if os.Getenv("CERCANO_NEW_INSTANCE_CHILD") != "1" {
		root := shortFixtureRoot(t, "nd-")
		state, generation, runtime := filepath.Join(root, "state"), filepath.Join(root, "generation"), filepath.Join(root, "rt")
		for _, p := range []string{state, generation, runtime} {
			if err := os.Mkdir(p, 0700); err != nil {
				t.Fatal(err)
			}
		}
		if err := conversation.PrepareDevelopmentStore(context.Background(), filepath.Join(state, "conversations.db")); err != nil {
			t.Fatal(err)
		}
		exe, _ := os.Executable()
		body, err := os.ReadFile(exe)
		if err != nil {
			t.Fatal(err)
		}
		manifest := fmt.Sprintf(`{"build_id":"test-build","binaries":{"cercano":{"sha256":"%x"},"cercano-cli":{"sha256":"%x"}}}`, sha256.Sum256(body), sha256.Sum256([]byte("cli")))
		for path, data := range map[string][]byte{filepath.Join(state, "config.yaml"): []byte("{}"), filepath.Join(generation, "cercano"): body,
			filepath.Join(generation, "cercano-cli"): []byte("cli"), filepath.Join(generation, "manifest.json"): []byte(manifest)} {
			if err := os.WriteFile(path, data, 0700); err != nil {
				t.Fatal(err)
			}
		}
		if err := os.Chmod(filepath.Join(state, "config.yaml"), 0600); err != nil {
			t.Fatal(err)
		}
		cmd := exec.Command(filepath.Join(generation, "cercano"), "-test.run=^TestNewInstanceDirectLaunchBesideHealthyHost$", "-test.v")
		cmd.Env = append(os.Environ(), "CERCANO_NEW_INSTANCE_CHILD=1", "CERCANO_NEW_INSTANCE_ROOT="+root)
		out, err := cmd.CombinedOutput()
		t.Logf("%s", out)
		if err != nil {
			t.Fatal(err)
		}
		return
	}
	root := os.Getenv("CERCANO_NEW_INSTANCE_ROOT")
	state, generation := filepath.Join(root, "state"), filepath.Join(root, "generation")
	d := conversation.DevelopmentCoexistenceDeclaration()
	spawned := 0
	command := func(_, _, _, host, token, record, _ string, _ io.Writer, authority ...string) *exec.Cmd {
		spawned++
		auth, err := devhostauth.Load(host, token)
		if err != nil {
			t.Fatal(err)
		}
		l, err := net.Listen("tcp", "127.0.0.1:0")
		if err != nil {
			t.Fatal(err)
		}
		id := &pb.LifecycleIdentity{Host: host, Build: "test-build", Store: filepath.Join(state, "conversations.db"), Contract: d.Contract, Schema: int32(d.SchemaVersion)}
		srv := grpc.NewServer(auth.ServerOptions()...)
		pb.RegisterAgentServer(srv, &launchTestHost{identity: id})
		go srv.Serve(l)
		t.Cleanup(srv.Stop)
		if err := launchExclusive(record, launchSelection{ConfigAuthority: authority[0], Endpoint: l.Addr().String(), TokenFile: token, Identity: id}); err != nil {
			t.Fatal(err)
		}
		return exec.Command("/usr/bin/true")
	}
	refuse := func(_ context.Context, _, _, _ string, _ launchSelection, cause error) error { return cause }
	launch := func(extra ...string) string {
		ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
		defer cancel()
		var out bytes.Buffer
		args := append([]string{"--state", state, "--generation", generation, "--runtime-root", filepath.Join(root, "rt"), "--config-authority", filepath.Join(state, "config.yaml")}, extra...)
		start := time.Now()
		if err := runDevelopmentLaunchWithHooks(ctx, args, &out, refuse, command); err != nil {
			t.Fatalf("launch %v: %v", extra, err)
		}
		var s launchSelection
		if err := launchRead(strings.TrimSpace(out.String()), &s); err != nil {
			t.Fatal(err)
		}
		t.Logf("launch %v: host=%s elapsed=%s", extra, s.Identity.Host, time.Since(start))
		return s.Identity.Host
	}
	first := launch()
	if reused := launch(); reused != first {
		t.Fatal("ordinary launch did not reuse the healthy host")
	}
	if fresh := launch("--new-instance"); fresh == first || spawned != 2 {
		t.Fatalf("no separate host: %s %s spawned=%d", first, fresh, spawned)
	}
}
