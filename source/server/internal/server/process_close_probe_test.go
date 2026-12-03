package server

// This probe uses production callback installation; fault injection is at
// the store, SQLite, or worker peer, not in a replacement host callback.
import (
	"context"
	"crypto/rand"
	"database/sql"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	persistsvc "cercano/source/server/internal/hostsvc/persistence"
	"cercano/source/server/internal/runner"
	"cercano/source/server/internal/secrets"
	"cercano/source/server/internal/worker"
	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/config"
	"cercano/source/server/pkg/devhostauth"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/credentials/insecure"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/status"
)

// Only the worker protocol peer is synthetic. The host runner, spawn policy,
// callback wiring, SQLite and authenticated control transport are production.
type closeProbePeer struct{ pb.UnimplementedWorkerServer }

func (closeProbePeer) RunTurn(stream pb.Worker_RunTurnServer) error {
	start, err := stream.Recv()
	if err != nil {
		return err
	}
	raw, _ := json.Marshal(conversation.AutonomyRun{ConversationID: "parent", State: "running"})
	mode := os.Getenv("CERCANO_CLOSE_PROBE_MODE")
	if mode == descendantCleanupMode {
		return runCloseProbeDescendantPeer(stream)
	}
	if strings.HasPrefix(mode, "dispatch-") {
		if mode == "dispatch-independent-unknown" && start.GetStart().GetInput() == "independent create" {
			return runCloseProbeIndependentCreate(stream, raw)
		}
		return runCloseProbeDispatch(stream)
	}
	op := "create"
	if strings.HasPrefix(mode, "ledger-") {
		if strings.HasSuffix(mode, "-unknown") {
			if err := stream.Send(&pb.WorkerToHost{Msg: &pb.WorkerToHost_AutonomyRequest{AutonomyRequest: &pb.AutonomyLedgerRequest{Id: 2, Op: "create", RunJson: raw}}}); err != nil {
				return err
			}
			resp, err := stream.Recv()
			if err != nil {
				return err
			}
			if resp.GetAutonomyResponse().GetError() != "lost create acknowledgement" {
				return fmt.Errorf("unexpected create response: %v", resp)
			}
		}
		op = "update" // valid owner, missing run ID
		if strings.HasPrefix(mode, "ledger-read") {
			op = "get_active"
		}
	}
	if strings.HasPrefix(os.Getenv("CERCANO_CLOSE_PROBE_MODE"), "update-") {
		var err error
		raw, err = os.ReadFile(filepath.Join(os.Getenv("CERCANO_CLOSE_PROBE_ROOT"), "autonomy-run"))
		if err != nil {
			return err
		}
		op = "update"
	}
	request := &pb.WorkerToHost{Msg: &pb.WorkerToHost_AutonomyRequest{AutonomyRequest: &pb.AutonomyLedgerRequest{Id: 1, Op: op, RunJson: raw, ConversationId: "parent"}}}
	if strings.HasPrefix(os.Getenv("CERCANO_CLOSE_PROBE_MODE"), "route-") {
		request = &pb.WorkerToHost{Msg: &pb.WorkerToHost_SessionModelRequest{SessionModelRequest: &pb.SessionModelRequest{Id: "1", ConversationId: "parent", Action: "set", Profile: "fixture", Model: "exact-model"}}}
	}
	if err := stream.Send(request); err != nil {
		return err
	}
	response, err := stream.Recv()
	if err != nil {
		return err
	}
	if strings.HasPrefix(mode, "ledger-") {
		want := "autonomy run id required"
		if op == "get_active" {
			want = "injected active ledger read failure"
		}
		if got := response.GetAutonomyResponse().GetError(); got != want {
			return fmt.Errorf("ledger response error = %q, want %q", got, want)
		}
	}
	fmt.Fprintf(os.Stderr, "callback response: %v\n", response)
	if mode := os.Getenv("CERCANO_CLOSE_PROBE_MODE"); mode == "blocked-completed" {
		return stream.Send(&pb.WorkerToHost{Msg: &pb.WorkerToHost_Done{Done: &pb.TurnDone{FinalText: "fixture completion"}}})
	} else if mode == "blocked-execution-failure" {
		return status.Error(codes.Internal, "injected worker execution failure")
	}
	root := os.Getenv("CERCANO_CLOSE_PROBE_ROOT")
	if err := os.WriteFile(filepath.Join(root, "callback-returned"), []byte(response.String()), 0600); err != nil {
		return err
	}
	deadline := time.NewTimer(15 * time.Second)
	defer deadline.Stop()
	for {
		if _, err := os.Stat(filepath.Join(root, "drop-response")); err == nil {
			return nil
		}
		select {
		case <-deadline.C:
			return fmt.Errorf("probe gate timeout")
		case <-stream.Context().Done():
			return stream.Context().Err()
		case <-time.After(time.Millisecond):
		}
	}
}

// Hold the peer before dispatch so the authenticated terminal close runs with
// an active prepared ticket. Dispatch errors retire the turn after sending the
// sanitized response, so the host asserts the exact error instead of waiting
// for the retiring peer to write a response marker.
func runCloseProbeDispatch(stream pb.Worker_RunTurnServer) error {
	root := os.Getenv("CERCANO_CLOSE_PROBE_ROOT")
	if err := os.WriteFile(filepath.Join(root, "callback-returned"), nil, 0600); err != nil {
		return err
	}
	for {
		if _, err := os.Stat(filepath.Join(root, "drop-response")); err == nil {
			break
		}
		select {
		case <-stream.Context().Done():
			return stream.Context().Err()
		case <-time.After(time.Millisecond):
		}
	}
	const child = "dispatch-child"
	if err := stream.Send(&pb.WorkerToHost{Msg: &pb.WorkerToHost_EnsureSubagent{EnsureSubagent: &pb.EnsureSubagentConversation{Id: child, ParentId: "parent"}}}); err != nil {
		return err
	}
	if err := stream.Send(&pb.WorkerToHost{Msg: &pb.WorkerToHost_DispatchEvent{DispatchEvent: &pb.DispatchEventRequest{
		Id: 1, ConversationId: child, Seq: 0, Kind: "probe", PayloadJson: `{}`,
	}}}); err != nil {
		return err
	}
	_, err := stream.Recv()
	return err
}

// Use a separate prepared turn so the parent failure has its own sealed ticket.
func runCloseProbeIndependentCreate(stream pb.Worker_RunTurnServer, raw []byte) error {
	if err := stream.Send(&pb.WorkerToHost{Msg: &pb.WorkerToHost_AutonomyRequest{AutonomyRequest: &pb.AutonomyLedgerRequest{Id: 2, Op: "create", RunJson: raw}}}); err != nil {
		return err
	}
	resp, err := stream.Recv()
	if err != nil {
		return err
	}
	if resp.GetAutonomyResponse().GetError() != "lost create acknowledgement" {
		return fmt.Errorf("unexpected create response: %v", resp)
	}
	return stream.Send(&pb.WorkerToHost{Msg: &pb.WorkerToHost_Done{Done: &pb.TurnDone{}}})
}

func init() {
	if os.Getenv("CERCANO_CLOSE_PROBE_WORKER") != "1" || len(os.Args) < 4 || os.Args[1] != "worker" {
		return
	}
	time.AfterFunc(22*time.Second, func() { os.Exit(94) }) // self-bound test-owned worker even if host watchdog fires
	lis, err := net.Listen("unix", os.Args[3])
	if err != nil {
		os.Exit(91)
	}
	if err := os.WriteFile(filepath.Join(os.Getenv("CERCANO_CLOSE_PROBE_ROOT"), "worker-socket"), []byte(os.Args[3]), 0600); err != nil {
		os.Exit(93)
	}
	g := grpc.NewServer()
	pb.RegisterWorkerServer(g, closeProbePeer{})
	if g.Serve(lis) != nil {
		os.Exit(92)
	}
	os.Exit(0)
}

// Each case runs in a disposable independent host process. A parent watchdog
// bounds even a broken synchronous Shutdown/join (the regression under probe).
func TestProcessCloseInstalledCallbacks(t *testing.T) {
	for _, mode := range []string{"success", "write-failure", "update-success", "update-write-failure", "blocked-success", "blocked-completed", "blocked-execution-failure", "route-success", "route-write-failure", "ledger-read", "ledger-invalid", "ledger-read-unknown", "ledger-invalid-unknown", "dispatch-invalid", "dispatch-independent-unknown", descendantCleanupMode} {
		t.Run(mode, func(t *testing.T) {
			root := t.TempDir()
			exe, err := os.Executable()
			if err != nil {
				t.Fatal(err)
			}
			ctx, cancel := context.WithTimeout(t.Context(), 25*time.Second)
			defer cancel()
			cmd := exec.CommandContext(ctx, exe, "-test.run=^TestProcessCloseHostProbe$", "-test.v")
			cmd.Env = append(os.Environ(), "CERCANO_CLOSE_PROBE_ROOT="+root, "CERCANO_CLOSE_PROBE_MODE="+mode, "CERCANO_DISABLE_CREDENTIALS=1", "HOME="+root, "XDG_CONFIG_HOME="+root)
			out, err := cmd.CombinedOutput()
			if err != nil {
				t.Fatalf("disposable host %s: %v (watchdog=%v)\n%s", mode, err, ctx.Err(), out)
			}
			t.Logf("%s", out)
		})
	}
}

// Keep the portable short /tmp default. An isolated harness can instead
// supply an existing private directory whose resolved path is socket-allowed.
// resourceSubdir is empty when the allocation itself is the resource root.
func newShortWorkerFixtureRoot(prefix, resourceSubdir string) (string, error) {
	const env = "CERCANO_CLOSE_PROBE_WORKER_BASE"
	base := os.Getenv(env)
	if base == "" {
		return os.MkdirTemp("/tmp", prefix)
	}
	if !filepath.IsAbs(base) {
		return "", fmt.Errorf("%s must be an absolute path", env)
	}
	base, err := filepath.EvalSymlinks(base)
	if err != nil {
		return "", fmt.Errorf("%s: %w", env, err)
	}
	info, err := os.Stat(base)
	if err != nil {
		return "", fmt.Errorf("%s: %w", env, err)
	}
	if !info.IsDir() || info.Mode().Perm()&0077 != 0 {
		return "", fmt.Errorf("%s must be a private directory: %s", env, base)
	}
	// Four hex digits plus the separator fit where MkdirTemp's decimal
	// suffix would exceed the worker budget. Reserve atomically; never reuse.
	var suffix [2]byte
	if len(filepath.Join(base, "0000", resourceSubdir)) > worker.MaxWorkerResourceRootBytes {
		return "", fmt.Errorf("%s: resolved base %q leaves no room for a private host directory within the %d-byte worker resource root limit", env, base, worker.MaxWorkerResourceRootBytes)
	}
	for range 32 {
		rand.Read(suffix[:])
		dir := filepath.Join(base, fmt.Sprintf("%x", suffix))
		if err := os.Mkdir(dir, 0700); !errors.Is(err, os.ErrExist) {
			if err != nil {
				return "", err
			}
			return dir, nil
		}
	}
	return "", fmt.Errorf("%s: could not reserve a unique host directory in %s", env, base)
}

func TestProcessCloseHostProbe(t *testing.T) {
	root := os.Getenv("CERCANO_CLOSE_PROBE_ROOT")
	if root == "" {
		return
	} // helper, not a skipped acceptance
	ctx, cancel := context.WithTimeout(t.Context(), 18*time.Second)
	defer cancel()
	cfg := config.Config{OpenRuntime: "synthetic"}
	cfg.CloudProfiles = []config.CloudProfile{{Name: "fixture", Provider: "deepinfra", Flavor: "chat_completions", Model: "default", BaseURL: "https://example.invalid/v1"}}
	s, owned, owner, _ := preparedWakeFixtureWithConfig(t, cfg)
	must := func(err error) {
		t.Helper()
		if err != nil {
			t.Fatal(err)
		}
	}
	resourceDir, err := newShortWorkerFixtureRoot("cp-", "")
	must(err)
	defer func() {
		if err := os.RemoveAll(resourceDir); err != nil {
			t.Errorf("remove worker resource directory: %v", err)
		}
	}()
	short, err := filepath.EvalSymlinks(resourceDir)
	must(err)
	gen := filepath.Join(short, "gen")
	must(os.Mkdir(gen, 0700))
	exe, err := os.Executable()
	must(err)
	data, err := os.ReadFile(exe)
	must(err)
	must(os.WriteFile(filepath.Join(gen, "cercano"), data, 0700))
	manifest := filepath.Join(gen, "manifest.json")
	must(os.WriteFile(manifest, []byte(`{"fixture":true}`), 0600))
	must(s.persistSvc.Store().Append(owned, conversation.Turn{ConversationID: owner.Conversation, Role: "assistant", Content: "process close evidence"}))
	policy, err := worker.NewSpawnPolicy(worker.SpawnOptions{GenerationDir: gen, ManifestPath: manifest, ResourceRoot: short, HostInstance: owner.Host})
	must(err)
	t.Setenv("CERCANO_CLOSE_PROBE_WORKER", "1")
	s.SetPermissions(agent.NewStaticPermissionStore(agent.ModeBypass), nil)
	entered, unblock := make(chan struct{}), make(chan struct{})
	blocked := strings.HasPrefix(os.Getenv("CERCANO_CLOSE_PROBE_MODE"), "blocked-")
	if blocked {
		s.persistSvc = closeProbePersistence{Service: s.persistSvc, store: closeProbeBlockedStore{Store: s.persistSvc.Store(), entered: entered, unblock: unblock}}
	}
	mode := os.Getenv("CERCANO_CLOSE_PROBE_MODE")
	if strings.HasPrefix(mode, "ledger-") {
		s.persistSvc = closeProbePersistence{Service: s.persistSvc, store: closeProbeLedgerStore{s.persistSvc.Store()}}
	}
	if mode == descendantCleanupMode {
		probeCloseDescendantCleanup(t, ctx, s, owned, owner, policy)
		return
	}
	dispatch := strings.HasPrefix(mode, "dispatch-")
	var observed *closeProbeDispatchStore
	if dispatch {
		st := s.persistSvc.Store()
		events := st.(conversation.DispatchEventStore)
		observed = &closeProbeDispatchStore{closeProbeLedgerStore: closeProbeLedgerStore{st}, DispatchEventStore: events}
		s.persistSvc = closeProbePersistence{Service: s.persistSvc, store: observed}
	}
	must(s.ConfigurePreparedWorker(policy))
	defer s.workerRunner.(interface{ CleanupOwnedWorkers() }).CleanupOwnedWorkers()
	operation := "INSERT"
	table := "autonomy_runs"
	if strings.HasPrefix(mode, "route-") {
		t.Setenv("CERCANO_DISABLE_CREDENTIALS", "0")
		table = "conversation_chat_routes"
		cfg := config.Defaults()
		cfg.CloudProfiles = []config.CloudProfile{{Name: "fixture", Provider: "deepinfra", Flavor: "chat_completions", Model: "default", BaseURL: "https://example.invalid/v1"}}
		s.SetConfigPersistence("", cfg)
		keys := secrets.NewMemory()
		must(keys.Set("fixture", "test-only"))
		s.SetSecrets(keys)
	}
	if strings.HasPrefix(mode, "update-") {
		run, err := s.persistSvc.Store().CreateAutonomyRun(owned, conversation.AutonomyRun{ConversationID: owner.Conversation, State: "running"})
		must(err)
		run.State = "completed"
		raw, err := json.Marshal(run)
		must(err)
		must(os.WriteFile(filepath.Join(root, "autonomy-run"), raw, 0600))
		operation = "UPDATE"
	}
	if strings.HasSuffix(os.Getenv("CERCANO_CLOSE_PROBE_MODE"), "write-failure") {
		db, err := sql.Open("sqlite", s.coexistence.options.StorePath)
		must(err)
		defer db.Close()
		_, err = db.Exec(fmt.Sprintf(`CREATE TRIGGER injected BEFORE %s ON %s BEGIN SELECT RAISE(ABORT, 'real callback failure'); END`, operation, table))
		must(err)
	}
	var independentTicket string
	if mode == "dispatch-independent-unknown" {
		_, err := s.workerRunner.RunTurn(owned, runner.Request{ConversationID: owner.Conversation, Input: "independent create"}, nil, nil, nil)
		must(err)
		snap := s.coexistence.admission.Snapshot(owner)
		if snap.UnresolvedWork != 1 || len(snap.Tickets) != 1 || !snap.Tickets[0].Scope.Sealed || snap.Tickets[0].Scope.UnknownWrites != 1 {
			t.Fatalf("independent create did not leave one sealed unknown: %+v", snap)
		}
		independentTicket = snap.Tickets[0].ID
	}
	turnCtx, cancelTurn := context.WithCancel(owned)
	defer cancelTurn()
	done := make(chan error, 1)
	go func() {
		_, err := s.workerRunner.RunTurn(turnCtx, runner.Request{ConversationID: owner.Conversation, Input: "probe"}, nil, nil, nil)
		done <- err
	}()
	wait := func(check func() bool) {
		t.Helper()
		for !check() {
			select {
			case <-ctx.Done():
				t.Fatal(ctx.Err())
			case <-time.After(time.Millisecond):
			}
		}
	}
	if blocked {
		select {
		case <-entered:
		case <-ctx.Done():
			t.Fatal("callback entry deadline")
		}
	} else {
		marker := filepath.Join(root, "callback-returned")
		ready := func() bool { _, err := os.Stat(marker); return err == nil }
		early := done
		for !ready() {
			select {
			case err := <-early:
				// Check again in case the peer wrote the marker after the poll.
				if err != nil && !ready() {
					t.Fatalf("RunTurn failed before callback marker: %v", err)
				}
				// Preserve the outcome for the completion assertions. A normal
				// return alone does not make the probe ready.
				done <- err
				early = nil
			case <-ctx.Done():
				t.Fatalf("waiting for callback marker: %v", ctx.Err())
			case <-time.After(time.Millisecond):
			}
		}
	}

	pid, waitExit, err := s.workerRunner.(interface {
		ObserveWorkerExit(string) (int, func(context.Context) (*os.ProcessState, error), error)
	}).ObserveWorkerExit(owner.Conversation)
	must(err)
	assertExit := func(deadline context.Context) {
		t.Helper()
		state, err := waitExit(deadline)
		if state == nil || state.Pid() != pid || state.Success() {
			t.Fatalf("exact pooled child %d not reaped with unsuccessful exit: %v %v", pid, state, err)
		}
		t.Logf("owned Wait for pooled child pid=%d: %v", pid, state)
	}
	t.Setenv("CERCANO_DISABLE_CREDENTIALS", "1")
	attachment, err := s.coexistence.admission.AttachTerminal(owner, "probe")
	must(err)
	defer attachment.Detach()
	token := filepath.Join(root, "token")
	must(devhostauth.Create(token))
	auth, err := devhostauth.Load(owner.Host, token)
	must(err)
	s.coexistence.options.ControlAuthorize = auth.Authorize
	lis, err := net.Listen("tcp", "127.0.0.1:0")
	must(err)
	g := grpc.NewServer(auth.ServerOptions()...)
	pb.RegisterAgentServer(g, s)
	served := make(chan struct{})
	go func() { defer close(served); _ = g.Serve(lis) }()
	defer func() { g.Stop(); <-served }()
	opts := append(auth.DialOptions(), grpc.WithTransportCredentials(insecure.NewCredentials()))
	conn, err := grpc.NewClient(lis.Addr().String(), opts...)
	must(err)
	defer conn.Close()
	identity, err := pb.NewAgentClient(conn).GetDevelopmentHostIdentity(ctx, &pb.GetDevelopmentHostIdentityRequest{})
	must(err)
	pinned, err := agentclient.DialAuthenticatedPinnedSession(ctx, agentclient.PinnedSessionIntent{Endpoint: lis.Addr().String(), HostInstance: owner.Host, Contract: identity.GetContract(), SchemaVersion: identity.GetSchemaVersion(), ConversationID: owner.Conversation, OwnershipEpoch: owner.Epoch}, token)
	must(err)
	defer pinned.Close()
	must(pinned.ReconnectPinnedSession(ctx))
	rpcctx := metadata.AppendToOutgoingContext(ctx, agentclient.PinnedHostMetadata, owner.Host, agentclient.PinnedConversationMetadata, owner.Conversation, agentclient.PinnedEpochMetadata, owner.Epoch, agentclient.PinnedTerminalMetadata, "probe")
	_, err = pb.NewAgentClient(conn).LifecycleRelease(rpcctx, &pb.LifecycleControlRequest{Target: s.coexistence.controlIdentity(), Source: s.coexistence.controlIdentity(), Owner: wireOwner(owner)})
	must(err)
	// Transport close has not granted authority: the pending worker still owns a ticket.
	row, err := conversation.ReadOwnership(ctx, s.coexistence.store, owner.Conversation)
	must(err)
	if row.State != "owned" {
		t.Fatalf("released before worker completion: %+v", row)
	}
	cap, err := conversation.AcquireOwnership(ctx, s.coexistence.store, owner.Conversation, "replacement")
	if cap != nil {
		_ = cap.Close()
	}
	if err == nil {
		t.Fatal("acquired before drain")
	}
	if blocked && mode != "blocked-success" {
		close(unblock)
	}
	if mode == "blocked-success" {
		// Model a canceled active turn after terminal close. The deliberately
		// context-ignoring store operation must retain authority beyond retirement.
		budget, stop := context.WithTimeout(ctx, 5*time.Second) // production 4s + scheduler/reap slack
		defer stop()
		cancelTurn()
		assertExit(budget)
		select {
		case err := <-done:
			t.Fatalf("callback not joined but turn returned: %v", err)
		default:
		}
		row, err := conversation.ReadOwnership(ctx, s.coexistence.store, owner.Conversation)
		must(err)
		if row.State != "owned" || row.Owner != owner.Host || row.Epoch != owner.Epoch {
			t.Fatalf("lost original authority: %+v", row)
		}
		cap, err := conversation.AcquireOwnership(ctx, s.coexistence.store, owner.Conversation, "replacement")
		if cap != nil {
			_ = cap.Close()
		}
		if err == nil {
			t.Fatal("successor admitted while callback blocked after child Wait")
		}
		close(unblock)
	}
	must(os.WriteFile(filepath.Join(root, "drop-response"), nil, 0600))
	select {
	case err := <-done:
		t.Logf("worker outcome: %v", err)
		if dispatch {
			const want = "prepared worker evidence: dispatch event append failed"
			// Unsafe retirement can close the transport before the rejection ack
			// is sent. Either return is a failed turn, not a successful append.
			if err == nil || (!errors.Is(err, io.EOF) && err.Error() != want) {
				t.Fatalf("dispatch turn: %v, want %q or EOF during retirement", err, want)
			}
		}
		if mode == "blocked-completed" && err != nil {
			t.Fatalf("completed turn: %v", err)
		}
		if mode == "blocked-execution-failure" && (err == nil || !strings.Contains(err.Error(), "injected worker execution failure")) {
			t.Fatalf("execution failure missing: %v", err)
		}
	case <-ctx.Done():
		t.Fatal("worker completion join exceeded deadline")
	}
	s.workerRunner.(interface{ CleanupOwnedWorkers() }).CleanupOwnedWorkers()
	assertExit(ctx)
	socket, err := os.ReadFile(filepath.Join(root, "worker-socket"))
	must(err)
	if _, err := os.Stat(string(socket)); !os.IsNotExist(err) {
		t.Fatalf("old worker socket remains: %v", err)
	}
	resumeProbe := func(conflict bool) {
		t.Helper()
		cmd := exec.CommandContext(ctx, exe, "-test.run=^TestProcessResumeProbe$", "-test.v")
		cmd.Env = append(os.Environ(), "CERCANO_RESUME_PROBE_STORE="+s.coexistence.options.StorePath, "CERCANO_RESUME_PROBE_OLD="+owner.Epoch, fmt.Sprintf("CERCANO_RESUME_PROBE_CONFLICT=%t", conflict))
		out, err := cmd.CombinedOutput()
		if err != nil {
			t.Fatalf("replacement: %v: %s", err, out)
		}
		t.Logf("replacement: %s", out)
	}
	if dispatch {
		db, err := sql.Open("sqlite", s.coexistence.options.StorePath)
		must(err)
		defer db.Close()
		var count int
		must(db.QueryRow(`SELECT COUNT(*) FROM dispatch_events`).Scan(&count))
		if count != 0 {
			t.Fatalf("dispatch rows = %d, want 0", count)
		}
		if mode == "dispatch-independent-unknown" {
			must(db.QueryRow(`SELECT COUNT(*) FROM autonomy_runs WHERE conversation_id='parent'`).Scan(&count))
			if count != 1 {
				t.Fatalf("lost-ack creates = %d", count)
			}
		}
		if observed.calls != 1 || observed.event.ConversationID != "dispatch-child" || observed.event.Seq != 0 || observed.result.Err == nil || observed.result.Evidence() != conversation.OutcomeNotEntered {
			t.Fatalf("expected one SQLite pre-entry rejection of child append: %+v", observed)
		}
		child, err := conversation.ReadOwnership(ctx, s.coexistence.store, "dispatch-child")
		must(err)
		if child.State != "released" {
			t.Fatalf("child retained after SQLite rejected append before mutation (zero dispatch rows): %+v; parent: %+v", child, s.coexistence.admission.Snapshot(owner))
		}
		wantUnknown := 0
		if strings.HasSuffix(mode, "-unknown") {
			wantUnknown = 1
		}
		snap := s.coexistence.admission.Snapshot(owner)
		if snap.UnresolvedWork != 0 {
			row, err := conversation.ReadOwnership(ctx, s.coexistence.store, owner.Conversation)
			must(err)
			if row.State != "owned" || row.Owner != owner.Host || row.Epoch != owner.Epoch {
				t.Fatalf("dispatch blocker lost original authority: %+v", row)
			}
			resumeProbe(true)
		}
		if snap.UnresolvedHostWork != 0 || snap.UnresolvedWork != wantUnknown || len(snap.Tickets) != wantUnknown ||
			(wantUnknown == 1 && (!snap.Tickets[0].Scope.Sealed || snap.Tickets[0].Scope.UnknownWrites != 1)) {
			t.Fatalf("dispatch expected %d sealed unknown write(s): %+v", wantUnknown, snap)
		}
		if independentTicket != "" && snap.Tickets[0].ID != independentTicket {
			t.Fatalf("lost independent create ticket %s: %+v", independentTicket, snap)
		}
		if wantUnknown == 0 {
			wait(func() bool {
				row, err := conversation.ReadOwnership(ctx, s.coexistence.store, owner.Conversation)
				return err == nil && row.State == "released"
			})
			resumeProbe(false)
		}
		return
	}
	if strings.HasSuffix(mode, "write-failure") || strings.HasSuffix(mode, "-unknown") {
		snap := s.coexistence.admission.Snapshot(owner)
		blocked := snap.UnresolvedWork != 0
		if strings.HasSuffix(mode, "-unknown") {
			resumeProbe(true)
			blocked = snap.UnresolvedWork == 1 && len(snap.Tickets) == 1 && snap.Tickets[0].Scope.UnknownWrites == 1 && snap.Tickets[0].Scope.Sealed
			db, err := sql.Open("sqlite", s.coexistence.options.StorePath)
			must(err)
			defer db.Close()
			var count int
			must(db.QueryRow(`SELECT count(*) FROM autonomy_runs WHERE conversation_id='parent'`).Scan(&count))
			if count != 1 {
				t.Fatalf("lost-ack creates = %d", count)
			}
		}
		if mode == "route-write-failure" {
			// The route transaction proved rollback. Its required write is
			// still pending, not an unknown commit or a legacy ticket latch.
			blocked = len(snap.Tickets) == 1 && snap.Tickets[0].Scope.Sealed && snap.Tickets[0].Scope.RequiredWritesPending == 1
		}
		if !blocked {
			response, _ := os.ReadFile(filepath.Join(root, "callback-returned"))
			t.Logf("response: %s", response)
			t.Fatalf("production callback lost mutation uncertainty: %+v", snap)
		}
		cap, err := conversation.AcquireOwnership(ctx, s.coexistence.store, owner.Conversation, "replacement")
		if cap != nil {
			_ = cap.Close()
		}
		if err == nil {
			t.Fatal("acquired uncertain mutation")
		}
		row, err := conversation.ReadOwnership(ctx, s.coexistence.store, owner.Conversation)
		must(err)
		if row.State != "owned" || row.Owner != owner.Host || row.Epoch != owner.Epoch {
			t.Fatalf("mutation failure lost original authority after Wait: %+v", row)
		}
	} else {
		snap := s.coexistence.admission.Snapshot(owner)
		if snap.UnresolvedWork != 0 || snap.UnresolvedHostWork != 0 {
			t.Fatalf("clean callback retained uncertainty: %+v", snap)
		}
		db, err := sql.Open("sqlite", s.coexistence.options.StorePath)
		must(err)
		defer db.Close()
		var count int
		if strings.HasPrefix(mode, "route-") {
			must(db.QueryRowContext(ctx, `SELECT COUNT(*) FROM conversation_chat_routes WHERE conversation_id='parent' AND profile='fixture' AND model='exact-model'`).Scan(&count))
		} else if strings.HasPrefix(mode, "update-") {
			must(db.QueryRowContext(ctx, `SELECT COUNT(*) FROM autonomy_runs WHERE conversation_id='parent' AND state='completed'`).Scan(&count))
		} else {
			must(db.QueryRowContext(ctx, `SELECT COUNT(*) FROM autonomy_runs WHERE conversation_id='parent'`).Scan(&count))
		}
		want := 1
		if strings.HasPrefix(mode, "ledger-") {
			want = 0
		}
		if count != want {
			t.Fatalf("actual persisted callback rows = %d", count)
		}
		wait(func() bool {
			row, err := conversation.ReadOwnership(ctx, s.coexistence.store, owner.Conversation)
			return err == nil && row.State == "released"
		})
		resumeProbe(false)
		messages, chatErr := pinned.StreamChatWithRecovery(ctx, owner.Conversation, "stale chat must not run", "")
		if chatErr == nil {
			for msg := range messages {
				if msg.Err != nil {
					chatErr = msg.Err
				}
			}
		}
		// The closed source rejects admission before pin validation. Require that
		// exact authority denial, not an arbitrary transport failure.
		if status.Code(chatErr) != codes.Unknown || status.Convert(chatErr).Message() != broker.ErrAdmissionBusy.Error() {
			t.Fatalf("stale Chat not denied: %v", chatErr)
		}
		history, err := s.GenerationStore().ReadHistory(ctx, owner.Conversation, conversation.HistoryQuery{Query: "stale chat must not run", Limit: 10})
		must(err)
		if len(history) != 0 {
			t.Fatal("denied stale Chat persisted input")
		}
		if err := pinned.ReconnectPinnedSession(ctx); !errors.Is(err, agentclient.ErrPinnedSession) {
			t.Fatalf("stale source binding accepted after replacement: %v", err)
		}

	}
}

// The replacement is a separate host process opening the same SQLite store, not
// an in-process capability fabricated by the source host.
func TestProcessResumeProbe(t *testing.T) {
	path := os.Getenv("CERCANO_RESUME_PROBE_STORE")
	if path == "" {
		return
	}
	ctx, cancel := context.WithTimeout(t.Context(), 5*time.Second)
	defer cancel()
	root := t.TempDir()
	s, err := NewPreparedServer(ctx, PreparedServerOptions{
		Coexistence: CoexistenceOptions{StorePath: path, Host: "replacement", Build: "B", Contract: conversation.CurrentCoexistenceDeclaration(), Reload: func(context.Context, conversation.Store, *conversation.Ownership) error { return nil }, CloseParticipation: func(context.Context) error { return nil }},
		Config:      config.Config{OpenRuntime: "synthetic"}, ConfigPath: filepath.Join(root, "config"), RoutingPath: filepath.Join(root, "routing"), FailurePath: filepath.Join(root, "failures"),
		Agent: func(st conversation.Store) (*agent.Agent, error) {
			return agent.NewAgent(nil, nil, agent.WithPersistentStore(st)), nil
		},
	}, nil, nil, nil, nil)
	if err != nil {
		t.Fatal(err)
	}
	defer s.CloseCoexistenceStore()
	defer s.Shutdown()
	// Resume the durably released conversation through lifecycle policy, rather
	// than pre-acquiring ownership and thereby bypassing recovery selection.
	s.coexistence.options.ControlAuthorize = func(context.Context) error { return nil } // disposable helper only
	req := &pb.LifecycleControlRequest{Target: s.coexistence.controlIdentity(), Owner: &pb.LifecycleOwner{Conversation: "parent"}}
	if os.Getenv("CERCANO_RESUME_PROBE_CONFLICT") == "true" {
		// No cooperation or recovery adapter in this fixture. A still-owned row
		// cannot yield ordinary ready; reaching resolver selection proves conflict.
		req.DestinationEndpoint = "127.0.0.1:1"
		resumed, err := s.LifecycleResume(reproLoopbackContext(), req)
		if resumed != nil || status.Code(err) != codes.FailedPrecondition || status.Convert(err).Message() != "authenticated source resolver unavailable" {
			t.Fatalf("uncertain resume: %v %v", resumed, err)
		}
		return
	}
	resumed, err := s.LifecycleResume(reproLoopbackContext(), req)
	if err != nil || resumed.GetConfirmationRequired() || resumed.GetOwner() == nil {
		t.Fatalf("clean resume unexpectedly needs recovery: %v %v", resumed, err)
	}
	owner := controlOwner(&pb.LifecycleControlRequest{Owner: resumed.Owner})
	if owner.Host != "replacement" || owner.Epoch == "" || owner.Epoch == os.Getenv("CERCANO_RESUME_PROBE_OLD") {
		t.Fatalf("replacement owner: %+v", owner)
	}
	row, err := conversation.ReadOwnership(ctx, s.GenerationStore(), "parent")
	if err != nil || row.Epoch != owner.Epoch || row.Owner != owner.Host {
		t.Fatalf("durable replacement: %+v %v", row, err)
	}
	token := filepath.Join(root, "token")
	if err := devhostauth.Create(token); err != nil {
		t.Fatal(err)
	}
	auth, err := devhostauth.Load(owner.Host, token)
	if err != nil {
		t.Fatal(err)
	}
	s.coexistence.options.ControlAuthorize = auth.Authorize
	lis, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	g := grpc.NewServer(auth.ServerOptions()...)
	pb.RegisterAgentServer(g, s)
	served := make(chan struct{})
	go func() { defer close(served); _ = g.Serve(lis) }()
	defer func() { g.Stop(); <-served }()
	id := s.coexistence.controlIdentity()
	client, err := agentclient.DialAuthenticatedPinnedSession(ctx, agentclient.PinnedSessionIntent{Endpoint: lis.Addr().String(), HostInstance: owner.Host, Contract: id.GetContract(), SchemaVersion: int32(conversation.CurrentCoexistenceDeclaration().SchemaVersion), ConversationID: owner.Conversation, OwnershipEpoch: row.Epoch}, token)
	if err != nil {
		t.Fatal(err)
	}
	defer client.Close()
	turns, err := client.ResumeConversation(ctx, owner.Conversation)
	if err != nil {
		t.Fatal(err)
	}
	found := false
	for _, turn := range turns {
		if turn.Content == "process close evidence" {
			found = true
		}
	}
	if !found {
		t.Fatalf("explicit pinned resume lost transcript: %+v", turns)
	}
	db, err := sql.Open("sqlite", path)
	if err != nil {
		t.Fatal(err)
	}
	defer db.Close()
	var count int
	if err := db.QueryRowContext(ctx, `SELECT count(*) FROM delegated_tasks WHERE id='one' AND status='completed'`).Scan(&count); err != nil || count != 1 {
		t.Fatalf("task evidence: %d %v", count, err)
	}
	history, err := s.GenerationStore().ReadHistory(ctx, "parent", conversation.HistoryQuery{Query: "process close evidence", Limit: 10})
	if err != nil {
		t.Fatal(err)
	}
	if len(history) == 0 {
		t.Fatal("transcript lost")
	}
}

// This barrier delays the actual installed ledger callback at its store call.
// It does not install mutation scopes or report failures on production's behalf.
type closeProbePersistence struct {
	persistsvc.Service
	store conversation.Store
}

func (p closeProbePersistence) Store() conversation.Store { return p.store }

type closeProbeBlockedStore struct {
	conversation.Store
	entered chan struct{}
	unblock <-chan struct{}
}

func (s closeProbeBlockedStore) CreateAutonomyRun(ctx context.Context, run conversation.AutonomyRun) (conversation.AutonomyRun, error) {
	close(s.entered)
	<-s.unblock // simulate a store operation already in progress, ignoring cancellation
	return s.Store.CreateAutonomyRun(context.WithoutCancel(ctx), run)
}

// Simulate a legacy writer losing the acknowledgement after a real INSERT.
// Forward SQLite's authoritative update result; do not infer it from the error.
type closeProbeLedgerStore struct{ conversation.Store }

func (s closeProbeLedgerStore) CreateAutonomyRun(ctx context.Context, r conversation.AutonomyRun) (conversation.AutonomyRun, error) {
	r, err := s.Store.CreateAutonomyRun(ctx, r)
	if err == nil {
		err = errors.New("lost create acknowledgement")
	}
	return r, err
}
func (s closeProbeLedgerStore) UpdateAutonomyRunResult(ctx context.Context, r conversation.AutonomyRun) conversation.StorageResult {
	return s.Store.(interface {
		UpdateAutonomyRunResult(context.Context, conversation.AutonomyRun) conversation.StorageResult
	}).UpdateAutonomyRunResult(ctx, r)
}
func (s closeProbeLedgerStore) GetActiveAutonomyRun(context.Context, string) (conversation.AutonomyRun, error) {
	return conversation.AutonomyRun{}, errors.New("injected active ledger read failure")
}

// Observe the actual SQLite result on either path, without injecting a dispatch
// result or issuing a second append.
type closeProbeDispatchStore struct {
	closeProbeLedgerStore
	conversation.DispatchEventStore
	calls  int
	event  conversation.DispatchEvent
	result conversation.StorageResult
}

func (s *closeProbeDispatchStore) AppendDispatchEvent(ctx context.Context, ev conversation.DispatchEvent) error {
	return s.AppendDispatchEventResult(ctx, ev).Err
}

func (s *closeProbeDispatchStore) AppendDispatchEventResult(ctx context.Context, ev conversation.DispatchEvent) conversation.StorageResult {
	s.calls++
	s.event = ev
	s.result = s.DispatchEventStore.(interface {
		AppendDispatchEventResult(context.Context, conversation.DispatchEvent) conversation.StorageResult
	}).AppendDispatchEventResult(ctx, ev)
	return s.result
}
