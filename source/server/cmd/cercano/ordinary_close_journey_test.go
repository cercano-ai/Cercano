package main

import (
	"encoding/json"
	"fmt"
	"io"
	"net"
	"os"
	"path/filepath"
	"strconv"
	"strings"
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

const closeJourneyDeniedPortsEnv = "CERCANO_TEST_DENIED_LOOPBACK_PORTS"

// Match the cutover fixture's bounded allocation: binding can succeed even
// when the qualification profile denies outbound connections to that port.
func listenOrdinaryCloseBridge(_, _ string) (net.Listener, error) {
	const attempts = 32
	denied := make(map[int]bool)
	if csv := os.Getenv(closeJourneyDeniedPortsEnv); csv != "" {
		for _, field := range strings.Split(csv, ",") {
			port, err := strconv.ParseUint(field, 10, 16)
			if err != nil || port == 0 {
				return nil, fmt.Errorf("%s: invalid port %q", closeJourneyDeniedPortsEnv, field)
			}
			denied[int(port)] = true
		}
	}
	for range attempts {
		lis, err := net.ListenTCP("tcp", &net.TCPAddr{IP: net.IPv4(127, 0, 0, 1)})
		if err != nil {
			return nil, fmt.Errorf("bind ordinary-close bridge: %w", err)
		}
		addr := lis.Addr().(*net.TCPAddr)
		if !denied[addr.Port] {
			return lis, nil
		}
		if err := lis.Close(); err != nil {
			return nil, fmt.Errorf("close denied ordinary-close bridge listener on %s: %w", addr, err)
		}
	}
	return nil, fmt.Errorf("ordinary-close bridge: all %d listener allocations matched %s", attempts, closeJourneyDeniedPortsEnv)
}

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
	sourceRoot, destinationRoot := shortFixtureRoot(t, "cdp-"), shortFixtureRoot(t, "cdp-")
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
		startOrdinaryGenerationFixtureWithPolicy(t, opts, a, true, listenOrdinaryCloseBridge, func(_ *server.Server, _ developmentHostOptions, ep string, _ func()) {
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
