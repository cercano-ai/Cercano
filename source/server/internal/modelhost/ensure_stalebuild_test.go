package modelhost

import (
	"context"
	"errors"
	"sync/atomic"
	"testing"
	"time"

	"cercano/source/server/pkg/proto"
)

// staleBuildHost speaks the current API but reports buildVersion, and removes
// its record on Shutdown.
type staleBuildHost struct {
	proto.UnimplementedModelHostServer
	dir          string
	buildVersion string
	pid          int32
	shutdown     atomic.Int32
}

func (s *staleBuildHost) Hello(_ context.Context, req *proto.HelloRequest) (*proto.HelloResponse, error) {
	return &proto.HelloResponse{ApiVersion: APIVersion, Version: s.buildVersion, Pid: s.pid, Proof: helloProof("tok", req.GetNonce())}, nil
}

func (s *staleBuildHost) Shutdown(context.Context, *proto.ShutdownRequest) (*proto.ShutdownResponse, error) {
	s.shutdown.Add(1)
	_ = RemoveRecord(s.dir, int(s.pid))
	return &proto.ShutdownResponse{}, nil
}

// staleBuildOpts uses a client build that parses on the same release line as
// the fake hosts' versions, with ReplaceOlderBuild set.
func staleBuildOpts(dir string, launch func(context.Context) error) EnsureOptions {
	opts := testOpts(dir, launch)
	opts.ClientVersion = "0.30.0-51-g802f9a2ec"
	opts.ReplaceOlderBuild = true
	return opts
}

func writeFakeHostRecord(t *testing.T, dir, addr string, pid int) {
	t.Helper()
	if err := WriteRecord(dir, Record{PID: pid, Addr: addr, Token: "tok", APIVersion: APIVersion}); err != nil {
		t.Fatal(err)
	}
}

// TestEnsureReplacesStaleBuild: with ReplaceOlderBuild, a live host speaking
// the current API but built from older code is shut down and replaced, and
// Ensure attaches to the launched host.
func TestEnsureReplacesStaleBuild(t *testing.T) {
	dir := t.TempDir()
	host := &staleBuildHost{dir: dir, buildVersion: "0.30.0-45-g802f9a2ec", pid: 4245}
	addr := serve(t, host)
	writeFakeHostRecord(t, dir, addr, 4245)
	var launches atomic.Int32
	var want Record
	got, err := Ensure(context.Background(), staleBuildOpts(dir, func(context.Context) error {
		launches.Add(1)
		if host.shutdown.Load() != 1 {
			t.Errorf("launch before shutdown")
		}
		want = startHost(t)
		return WriteRecord(dir, want)
	}))
	if err != nil {
		t.Fatal(err)
	}
	if host.shutdown.Load() != 1 || launches.Load() != 1 || got.Addr != want.Addr {
		t.Fatalf("shutdown=%d launches=%d got=%+v want=%+v", host.shutdown.Load(), launches.Load(), got, want)
	}
}

// TestEnsureAdoptsStaleBuildWithoutReplace: without ReplaceOlderBuild a
// same-API host built from older code is adopted, as before.
func TestEnsureAdoptsStaleBuildWithoutReplace(t *testing.T) {
	dir := t.TempDir()
	host := &staleBuildHost{dir: dir, buildVersion: "0.30.0-45-g802f9a2ec", pid: 4245}
	addr := serve(t, host)
	writeFakeHostRecord(t, dir, addr, 4245)
	var launches atomic.Int32
	opts := staleBuildOpts(dir, func(context.Context) error { launches.Add(1); return nil })
	opts.ReplaceOlderBuild = false
	got, err := Ensure(context.Background(), opts)
	if err != nil {
		t.Fatal(err)
	}
	if host.shutdown.Load() != 0 || launches.Load() != 0 || got.Addr != addr {
		t.Fatalf("shutdown=%d launches=%d got=%+v", host.shutdown.Load(), launches.Load(), got)
	}
}

// TestEnsureAdoptsUnorderedBuildVersion: a host reporting "dev" is not
// ordered, so ReplaceOlderBuild keeps it.
func TestEnsureAdoptsUnorderedBuildVersion(t *testing.T) {
	dir := t.TempDir()
	host := &staleBuildHost{dir: dir, buildVersion: "dev", pid: 4246}
	addr := serve(t, host)
	writeFakeHostRecord(t, dir, addr, 4246)
	var launches atomic.Int32
	got, err := Ensure(context.Background(), staleBuildOpts(dir, func(context.Context) error { launches.Add(1); return nil }))
	if err != nil {
		t.Fatal(err)
	}
	if host.shutdown.Load() != 0 || launches.Load() != 0 || got.Addr != addr {
		t.Fatalf("shutdown=%d launches=%d got=%+v", host.shutdown.Load(), launches.Load(), got)
	}
}

// TestEnsureAdoptsEqualBuildVersion: a host on the same build is not older.
func TestEnsureAdoptsEqualBuildVersion(t *testing.T) {
	dir := t.TempDir()
	host := &staleBuildHost{dir: dir, buildVersion: "0.30.0-51-g802f9a2ec", pid: 4246}
	addr := serve(t, host)
	writeFakeHostRecord(t, dir, addr, 4246)
	var launches atomic.Int32
	got, err := Ensure(context.Background(), staleBuildOpts(dir, func(context.Context) error { launches.Add(1); return nil }))
	if err != nil {
		t.Fatal(err)
	}
	if host.shutdown.Load() != 0 || launches.Load() != 0 || got.Addr != addr {
		t.Fatalf("shutdown=%d launches=%d got=%+v", host.shutdown.Load(), launches.Load(), got)
	}
}

// TestEnsureReplacesStaleBuildDespiteRefuseOlderHost: RefuseOlderHost gates
// only hosts speaking an older API, so it does not stop replacing a stale
// build that speaks the current API.
func TestEnsureReplacesStaleBuildDespiteRefuseOlderHost(t *testing.T) {
	dir := t.TempDir()
	host := &staleBuildHost{dir: dir, buildVersion: "0.30.0-45-g802f9a2ec", pid: 4245}
	addr := serve(t, host)
	writeFakeHostRecord(t, dir, addr, 4245)
	var launches atomic.Int32
	var want Record
	opts := staleBuildOpts(dir, func(context.Context) error {
		launches.Add(1)
		want = startHost(t)
		return WriteRecord(dir, want)
	})
	opts.RefuseOlderHost = true
	got, err := Ensure(context.Background(), opts)
	if err != nil {
		t.Fatal(err)
	}
	if host.shutdown.Load() != 1 || launches.Load() != 1 || got.Addr != want.Addr {
		t.Fatalf("shutdown=%d launches=%d got=%+v want=%+v", host.shutdown.Load(), launches.Load(), got, want)
	}
}

// TestEnsureRefuseOlderHostStillGatesOlderAPIWithReplaceOlderBuild: the new
// flag adds nothing to the older-API path, so RefuseOlderHost keeps refusing
// it.
func TestEnsureRefuseOlderHostStillGatesOlderAPIWithReplaceOlderBuild(t *testing.T) {
	dir := t.TempDir()
	old := &oldHost{dir: dir}
	addr := serve(t, old)
	writeFakeHostRecord(t, dir, addr, 4242)
	var launches atomic.Int32
	opts := staleBuildOpts(dir, func(context.Context) error { launches.Add(1); return nil })
	opts.RefuseOlderHost = true
	_, err := Ensure(context.Background(), opts)
	if !errors.Is(err, ErrOlderModelHost) {
		t.Fatalf("err = %v, want ErrOlderModelHost", err)
	}
	if old.shutdown.Load() != 0 || launches.Load() != 0 {
		t.Fatalf("older host: shutdown=%d launches=%d, want 0 and 0", old.shutdown.Load(), launches.Load())
	}
}

// TestEnsureTimesOutWhenStaleBuildPersists: a stubborn host that keeps
// answering with an older build blocks Ensure until the deadline, like a
// stubborn older-API host without RefuseOlderHost.
func TestEnsureTimesOutWhenStaleBuildPersists(t *testing.T) {
	dir := t.TempDir()
	host := &staleBuildHost{dir: dir, buildVersion: "0.30.0-45-g802f9a2ec", pid: 4245}
	addr := serve(t, host)
	writeFakeHostRecord(t, dir, addr, 4245)
	opts := staleBuildOpts(dir, func(context.Context) error { return nil })
	opts.Timeout = 400 * time.Millisecond
	_, err := Ensure(context.Background(), opts)
	if err == nil {
		t.Fatal("want timeout error")
	}
	if host.shutdown.Load() != 1 {
		t.Fatalf("shutdown=%d, want 1", host.shutdown.Load())
	}
}
