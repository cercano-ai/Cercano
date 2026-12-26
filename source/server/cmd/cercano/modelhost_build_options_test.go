package main

import (
	"context"
	"crypto/hmac"
	"crypto/sha256"
	"net"
	"path/filepath"
	"sync/atomic"
	"testing"
	"time"

	"google.golang.org/grpc"
	"google.golang.org/grpc/metadata"

	"cercano/source/server/internal/modelhost"
	"cercano/source/server/pkg/proto"
)

// staleBuildFake speaks the current API but reports an older build version,
// and removes its record on Shutdown.
type staleBuildFake struct {
	proto.UnimplementedModelHostServer
	dir, token, buildVersion string
	shutdown                 atomic.Bool
}

func (s *staleBuildFake) Hello(_ context.Context, req *proto.HelloRequest) (*proto.HelloResponse, error) {
	mac := hmac.New(sha256.New, []byte(s.token))
	mac.Write(req.GetNonce())
	return &proto.HelloResponse{ApiVersion: modelhost.APIVersion, Version: s.buildVersion, Pid: 4247, Proof: mac.Sum(nil)}, nil
}

func (s *staleBuildFake) Shutdown(context.Context, *proto.ShutdownRequest) (*proto.ShutdownResponse, error) {
	s.shutdown.Store(true)
	_ = modelhost.RemoveRecord(s.dir, 4247)
	return &proto.ShutdownResponse{}, nil
}

// Attach confirms the attach with the header the client waits for, then
// holds the stream open until the client goes away.
func (s *staleBuildFake) Attach(_ *proto.AttachRequest, stream grpc.ServerStreamingServer[proto.ManagerEvent]) error {
	if err := stream.SendHeader(metadata.Pairs("x-cercano-modelhost-attached", "1")); err != nil {
		return err
	}
	<-stream.Context().Done()
	return nil
}

func writeStaleBuildHost(t *testing.T, dir, buildVersion string) (*staleBuildFake, string) {
	t.Helper()
	fake := &staleBuildFake{dir: dir, token: "tok", buildVersion: buildVersion}
	lis, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	g := grpc.NewServer()
	proto.RegisterModelHostServer(g, fake)
	go g.Serve(lis)
	t.Cleanup(g.Stop)
	addr := lis.Addr().String()
	if err := modelhost.WriteRecord(dir, modelhost.Record{PID: 4247, Addr: addr, Token: "tok", APIVersion: modelhost.APIVersion, StartedAt: time.Now()}); err != nil {
		t.Fatal(err)
	}
	return fake, addr
}

func stubConnectBudgets(t *testing.T, launches *atomic.Int32) {
	t.Helper()
	oldBudget, oldTimeout, oldLaunch := modelHostConnectBudget, modelHostEnsureTimeout, launchModelHost
	oldVersion := version
	version = "0.30.0-51-g802f9a2ec"
	t.Cleanup(func() {
		modelHostConnectBudget, modelHostEnsureTimeout, launchModelHost, version = oldBudget, oldTimeout, oldLaunch, oldVersion
	})
	modelHostConnectBudget = 3 * time.Second
	modelHostEnsureTimeout = 300 * time.Millisecond
	launchModelHost = func(string) func(context.Context) error {
		return func(context.Context) error { launches.Add(1); return nil }
	}
}

// TestModelHostEnsureOptionsReplaceOlderBuild: the option helper is one
// construction place, and only the development connector replaces same-API
// hosts built from older code.
func TestModelHostEnsureOptionsReplaceOlderBuild(t *testing.T) {
	ordinary := modelHostEnsureOptions(filepath.Join(t.TempDir(), "run"), false)
	if ordinary.ReplaceOlderBuild {
		t.Fatal("ordinary connector must keep adopting same-API hosts")
	}
	if !ordinary.RefuseOlderHost {
		t.Fatal("ordinary connector must keep refusing API-older hosts")
	}
	dev := modelHostEnsureOptions(ordinary.RunDir, true)
	if !dev.ReplaceOlderBuild {
		t.Fatal("development connector must replace same-API hosts built from older code")
	}
	if dev.RefuseOlderHost != ordinary.RefuseOlderHost || dev.ClientVersion != ordinary.ClientVersion || dev.RunDir != ordinary.RunDir || dev.Timeout != ordinary.Timeout {
		t.Fatal("the development connector must differ only in ReplaceOlderBuild")
	}
}

// TestReplaceStaleBuildOverridesRemoteOnly: the development-generation
// dependencies swap only the remote connector; ordinary installed agents keep
// productionRuntimeDefaults.
func TestReplaceStaleBuildOverridesRemoteOnly(t *testing.T) {
	home := t.TempDir()
	t.Setenv("HOME", home)
	dir := filepath.Join(home, ".cercano", "run", "modelhost")
	fake, addr := writeStaleBuildHost(t, dir, "0.30.0-45-g802f9a2ec")
	var launches atomic.Int32
	stubConnectBudgets(t, &launches)

	// The ordinary connector adopts the host built from older code.
	remote, err := newModelHostRemote(context.Background())
	if err != nil {
		t.Fatalf("ordinary remote: %v", err)
	}
	defer remote.Close()
	if launches.Load() != 0 || fake.shutdown.Load() {
		t.Fatalf("ordinary connector replaced: shutdown=%v launches=%d", fake.shutdown.Load(), launches.Load())
	}

	// The development connector shuts it down and launches its own binary.
	if err := modelhost.WriteRecord(dir, modelhost.Record{PID: 4247, Addr: addr, Token: "tok", APIVersion: modelhost.APIVersion, StartedAt: time.Now()}); err != nil {
		t.Fatal(err)
	}
	if _, err := newModelHostRemoteOpts(context.Background(), true); err == nil {
		t.Fatal("development connector must not attach to a stale build")
	}
	if launches.Load() != 1 || !fake.shutdown.Load() {
		t.Fatalf("development connector: shutdown=%v launches=%d", fake.shutdown.Load(), launches.Load())
	}
}

func fake2Addr(t *testing.T, dir string) string {
	t.Helper()
	rec, err := modelhost.ReadRecord(dir)
	if err != nil {
		t.Fatal(err)
	}
	return rec.Addr
}
