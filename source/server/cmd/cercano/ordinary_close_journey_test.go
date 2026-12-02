package main

import (
	"crypto/rand"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"os"
	"path/filepath"
	"testing"

	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/server"
	"cercano/source/server/internal/worker"
	"cercano/source/server/pkg/devhostauth"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
	"google.golang.org/protobuf/proto"
)

// Only the generation-pinned child speaks synthetic inference. Its Persist
// frames cross the real worker socket and the installed main-turn write fence.
const journeyManifest = "CERCANO_ORDINARY_CLOSE_MANIFEST"

type journeyWorker struct{ pb.UnimplementedWorkerServer }

func (journeyWorker) RunTurn(s pb.Worker_RunTurnServer) error {
	m, err := s.Recv()
	if err != nil {
		return err
	}
	start := m.GetStart()
	f, err := os.OpenFile(os.Getenv(journeyManifest)+".turns", os.O_CREATE|os.O_APPEND|os.O_WRONLY, 0600)
	if err != nil {
		return err
	}
	_, err = fmt.Fprintln(f, os.Getpid())
	ce := f.Close()
	if err != nil {
		return err
	}
	if ce != nil {
		return ce
	}
	if start.GetInput() != "private prompt" {
		return fmt.Errorf("unexpected start")
	}
	messages := []llm.Message{
		{Role: "user", Blocks: []llm.Block{{Type: llm.BlockText, Text: start.Input}}},
		{Role: "assistant", Blocks: []llm.Block{{Type: llm.BlockText, Text: "private answer"}}},
	}
	for _, msg := range messages {
		wire, err := worker.MarshalMessage(msg)
		if err != nil {
			return err
		}
		if err = s.Send(&pb.WorkerToHost{Msg: &pb.WorkerToHost_Persist{Persist: &pb.PersistTurn{Message: wire, Gen: start.Gen}}}); err != nil {
			return err
		}
	}
	return s.Send(&pb.WorkerToHost{Msg: &pb.WorkerToHost_Done{Done: &pb.TurnDone{FinalText: "private answer"}}})
}
func (w journeyWorker) RunTurnWithAuthentication(s pb.Worker_RunTurnWithAuthenticationServer) error {
	return w.RunTurn(s)
}
func init() {
	if os.Getenv(journeyManifest) == "" || len(os.Args) < 4 || os.Args[1] != "worker" || os.Args[2] != "--socket" {
		return
	}
	if _, err := worker.WatchOwnerLifetime(); err != nil {
		panic(err)
	}
	l, err := net.Listen("unix", os.Args[3])
	if err != nil {
		panic(err)
	}
	s := grpc.NewServer()
	pb.RegisterWorkerServer(s, journeyWorker{})
	if err = s.Serve(l); err != nil {
		panic(err)
	}
	os.Exit(0)
}

// Match the installed close probe's test-only worker-base contract. The
// sandbox decides where sockets are permitted; the caller supplies the base.
func ordinaryJourneyWorkerRoot(t *testing.T) string {
	t.Helper()
	own := func(dir string) string {
		t.Cleanup(func() {
			if err := os.RemoveAll(dir); err != nil {
				t.Errorf("remove journey worker root: %v", err)
			}
		})
		return dir
	}
	const env = "CERCANO_CLOSE_PROBE_WORKER_BASE"
	base := os.Getenv(env)
	if base == "" {
		dir, err := os.MkdirTemp("/tmp", "cdp-")
		if err != nil {
			t.Fatal(err)
		}
		resolved, err := filepath.EvalSymlinks(own(dir))
		if err != nil {
			t.Fatal(err)
		}
		return resolved
	}
	if !filepath.IsAbs(base) {
		t.Fatalf("%s must be an absolute path", env)
	}
	base, err := filepath.EvalSymlinks(base)
	if err != nil {
		t.Fatalf("%s: %v", env, err)
	}
	info, err := os.Stat(base)
	if err != nil {
		t.Fatalf("%s: %v", env, err)
	}
	if !info.IsDir() || info.Mode().Perm()&0077 != 0 {
		t.Fatalf("%s must be a private directory: %s", env, base)
	}
	// MkdirTemp's decimal suffix can exhaust the remaining socket budget.
	if len(filepath.Join(base, "0000")) > worker.MaxWorkerResourceRootBytes {
		t.Fatalf("%s leaves no room for a private host directory within the %d-byte worker resource root limit: %s", env, worker.MaxWorkerResourceRootBytes, base)
	}
	var suffix [2]byte
	for range 32 {
		rand.Read(suffix[:])
		dir := filepath.Join(base, fmt.Sprintf("%x", suffix))
		err := os.Mkdir(dir, 0700)
		if errors.Is(err, os.ErrExist) {
			continue
		}
		if err != nil {
			t.Fatal(err)
		}
		return own(dir)
	}
	t.Fatalf("%s: could not reserve a unique host directory in %s", env, base)
	return ""
}

// Cross-module bridge. The CLI owns the lifetime via stdin; neither host is
// terminated to manufacture availability. Both open the same fixture DB.
func TestOrdinaryCloseJourneyBridge(t *testing.T) {
	manifest := os.Getenv(journeyManifest)
	if manifest == "" {
		t.Skip("requires CLI driver")
	}
	check := func(err error) {
		t.Helper()
		if err != nil {
			t.Fatal(err)
		}
	}
	// Register resource cleanup before either host starts so their joined
	// teardown runs first (test cleanups run in reverse order).
	sourceRoot, destinationRoot := ordinaryJourneyWorkerRoot(t), ordinaryJourneyWorkerRoot(t)
	o, auth := developmentProductionFixtureWithResources(t, sourceRoot)
	o.TokenFile = filepath.Join(filepath.Dir(o.State), "token")
	exe, err := os.Executable()
	check(err)
	srcBin, err := os.Open(exe)
	check(err)
	defer srcBin.Close()
	childBin, err := os.OpenFile(filepath.Join(o.Generation, "cercano"), os.O_TRUNC|os.O_WRONLY, 0700)
	check(err)
	_, err = io.Copy(childBin, srcBin)
	closeErr := childBin.Close()
	check(err)
	check(closeErr)
	start := func(opts developmentHostOptions, a *devhostauth.Auth) (sel launchSelection) {
		startOrdinaryGenerationFixtureWithPolicy(t, opts, a, true, func(_ *server.Server, _ developmentHostOptions, ep string, _ func()) {
			sel = launchSelection{Endpoint: ep, TokenFile: opts.TokenFile, Identity: opts.Identity}
		})
		return
	}
	src := start(o, auth)
	d := o
	d.RuntimeRoot = destinationRoot
	d.Host = "journey-destination"
	d.Identity = proto.Clone(o.Identity).(*pb.LifecycleIdentity)
	d.Identity.Host = d.Host
	d.TokenFile = filepath.Join(o.State, "destination.token")
	check(devhostauth.Create(d.TokenFile))
	da, err := devhostauth.Load(d.Host, d.TokenFile)
	check(err)
	binding := developmentBinding(d)
	d.startupAdmission.bounded = &binding
	dst := start(d, da)
	ctx := t.Context()
	controls, err := launchControls(ctx, src)
	check(err)
	defer controls.Close()
	src.Conversation = "ordinary-journey"
	r, err := controls.LifecycleAcquire(ctx, &pb.LifecycleControlRequest{Target: o.Identity, Owner: &pb.LifecycleOwner{Conversation: src.Conversation}})
	check(err)
	src.Epoch = r.GetOwner().GetEpoch()
	publish := func(path string, s launchSelection) {
		b, err := json.Marshal(s)
		check(err)
		check(os.WriteFile(path+".tmp", b, 0600))
		check(os.Rename(path+".tmp", path))
	}
	publish(filepath.Join(o.State, "current-target.json"), dst)
	publish(manifest, src)
	_, err = io.Copy(io.Discard, os.Stdin)
	check(err)
}
