package server

import (
	"context"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"testing"
	"time"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/runner"
	"cercano/source/server/internal/worker"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/status"
	"google.golang.org/protobuf/proto"
)

const descendantCleanupMode = "descendant-cleanup-failure"
const cleanupProbeChild = "cleanup-child"

func runCloseProbeDescendantPeer(stream pb.Worker_RunTurnServer) error {
	if err := stream.Send(&pb.WorkerToHost{Msg: &pb.WorkerToHost_EnsureSubagent{EnsureSubagent: &pb.EnsureSubagentConversation{Id: cleanupProbeChild, ParentId: "parent"}}}); err != nil {
		return err
	}
	if err := stream.Send(&pb.WorkerToHost{Msg: &pb.WorkerToHost_DispatchEvent{DispatchEvent: &pb.DispatchEventRequest{Id: 1, ConversationId: cleanupProbeChild, Seq: 1, Kind: "probe", PayloadJson: `{}`}}}); err != nil {
		return err
	}
	msg, err := stream.Recv()
	if err != nil {
		return err
	}
	if ack := msg.GetDispatchEventResponse(); ack == nil || ack.GetError() != "" {
		return fmt.Errorf("descendant append not acknowledged: %v", msg)
	}
	if err := os.WriteFile(filepath.Join(os.Getenv("CERCANO_CLOSE_PROBE_ROOT"), "callback-returned"), nil, 0600); err != nil {
		return err
	}
	// No Done: close must retire this actual process while the cleanup join waits.
	<-stream.Context().Done()
	return stream.Context().Err()
}

type cleanupProbeDispatchStore interface {
	conversation.DispatchEventStore
	AppendDispatchEventResult(context.Context, conversation.DispatchEvent) conversation.StorageResult
}

type cleanupProbeStore struct {
	conversation.Store
	cleanupProbeDispatchStore
	entered chan struct{}
	result  <-chan struct{}
	failure func() error
}

func (s cleanupProbeStore) EnsureSubagentConversation(ctx context.Context, id, parent, project, model string, tools []string) error {
	if err := s.Store.EnsureSubagentConversation(ctx, id, parent, project, model, tools); err != nil {
		return err
	}
	scope, ok := ctx.Value(preparedDispatchKey{}).(*preparedDispatchScope)
	if !ok || id != cleanupProbeChild || scope.owner.Conversation != id {
		return errors.New("fixture did not receive the admitted descendant scope")
	}
	// Install just the required cleanup producer. Do not change the mutation's
	// outcome, call ReportWriteFailure, or replace the installed turn authority.
	scope.mu.Lock()
	scope.waits = append(scope.waits, func() error {
		close(s.entered)
		<-s.result
		return s.failure()
	})
	scope.mu.Unlock()
	return nil
}

func probeCloseDescendantCleanup(t *testing.T, ctx context.Context, s *Server, owned context.Context, root broker.Owner, policy worker.SpawnPolicy) {
	t.Helper()
	must := func(err error) {
		t.Helper()
		if err != nil {
			t.Fatal(err)
		}
	}
	l := s.coexistence
	o := l.options
	o.Host = "replacement"
	dest, err := NewCoexistenceServer(ctx, o)
	must(err)
	t.Cleanup(func() {
		if err := dest.Shutdown(); err != nil {
			t.Error(err)
		}
		for _, cap := range dest.coexistence.owners {
			if err := cap.Close(); err != nil {
				t.Error(err)
			}
		}
		if err := dest.CloseCoexistenceStore(); err != nil {
			t.Error(err)
		}
	})

	cleanupEntered := make(chan struct{})
	cleanupGate, openCleanup := phase1Barrier()
	// Error-path teardown opens the gate too, but must not claim a proven reap.
	cleanupErr := errors.New("fixture aborted before confirming descendant cleanup prerequisites")
	base := s.persistSvc.Store()
	s.persistSvc = closeProbePersistence{Service: s.persistSvc, store: cleanupProbeStore{
		Store: base, cleanupProbeDispatchStore: base.(cleanupProbeDispatchStore), entered: cleanupEntered,
		result: cleanupGate, failure: func() error { return cleanupErr },
	}}
	must(s.ConfigurePreparedWorker(policy))
	pool := s.workerRunner.(interface {
		ObserveWorkerExit(string) (int, func(context.Context) (*os.ProcessState, error), error)
		CleanupOwnedWorkers()
	})
	turnCtx, cancelTurn := context.WithCancel(owned)
	turnDone := make(chan struct{})
	var turnErr error
	var waitExit func(context.Context) (*os.ProcessState, error)
	// The subprocess watchdog bounds these joins even on Fatal. Join the turn
	// and its owned Wait before returning to the worker resource-dir cleanup.
	defer func() {
		if waitExit == nil {
			_, waitExit, _ = pool.ObserveWorkerExit(root.Conversation)
		}
		cancelTurn()
		openCleanup()
		<-turnDone
		if waitExit == nil {
			_, waitExit, _ = pool.ObserveWorkerExit(root.Conversation)
		}
		pool.CleanupOwnedWorkers()
		if waitExit != nil {
			if state, err := waitExit(context.Background()); state == nil {
				t.Errorf("join owned Wait: %v", err)
			}
		}
		tick := time.NewTicker(time.Millisecond)
		defer tick.Stop()
		for l.terminalCloses.observe(root) == terminalPending {
			<-tick.C
		}
		l.mu.Lock()
		defer l.mu.Unlock()
		if cap := l.owners[cleanupProbeChild]; cap != nil {
			if err := cap.Close(); err != nil {
				t.Errorf("close retained descendant capability: %v", err)
			}
		}
	}()
	go func() {
		defer close(turnDone)
		_, turnErr = s.workerRunner.RunTurn(turnCtx, runner.Request{ConversationID: root.Conversation, Input: "probe"}, nil, nil, nil)
	}()
	marker := filepath.Join(os.Getenv("CERCANO_CLOSE_PROBE_ROOT"), "callback-returned")
	tick := time.NewTicker(time.Millisecond)
	defer tick.Stop()
	var pid int
	for {
		if waitExit == nil {
			pid, waitExit, _ = pool.ObserveWorkerExit(root.Conversation)
		}
		if _, err := os.Stat(marker); err == nil && waitExit != nil {
			break
		}
		select {
		case <-turnDone:
			t.Fatalf("turn ended before acknowledged descendant admission: %v", turnErr)
		case <-ctx.Done():
			t.Fatalf("waiting for descendant acknowledgement and pooled PID: %v", ctx.Err())
		case <-tick.C:
		}
	}
	read := func(id string) conversation.OwnershipState {
		t.Helper()
		row, err := conversation.ReadOwnership(ctx, dest.GenerationStore(), id)
		must(err)
		return row
	}
	admitted := read(cleanupProbeChild)
	if admitted.State != "owned" || admitted.Owner != root.Host || admitted.Epoch == "" {
		t.Fatalf("descendant was not durably admitted: %+v", admitted)
	}
	checkEvidence := func() {
		t.Helper()
		events, err := dest.GenerationStore().(conversation.DispatchEventStore).ListDispatchEvents(ctx, cleanupProbeChild)
		must(err)
		if len(events) != 1 || events[0].Seq != 1 || events[0].Kind != "probe" {
			t.Fatalf("durable descendant dispatch evidence: %+v", events)
		}
	}
	checkEvidence()
	assertOwners := func() {
		t.Helper()
		if row := read(root.Conversation); row.State != "owned" || row.Owner != root.Host || row.Epoch != root.Epoch {
			t.Errorf("root ownership changed after close: %+v; want exact %+v", row, root)
		}
		if row := read(cleanupProbeChild); row != admitted {
			t.Errorf("descendant ownership changed during pre-release cleanup: %+v; want %+v", row, admitted)
		}
	}

	sourceID := l.controlIdentity()
	pending, signalPending := phase1Barrier()
	source, sourceEndpoint, dialSource := servePhase7InputHost(t, s, grpc.ChainUnaryInterceptor(func(ctx context.Context, req any, info *grpc.UnaryServerInfo, next grpc.UnaryHandler) (any, error) {
		if info.FullMethod != pb.Agent_ObserveTerminalClose_FullMethodName {
			return next(ctx, req)
		}
		observe := req.(*pb.ObserveTerminalCloseRequest)
		if !proto.Equal(observe.Target, sourceID) || !proto.Equal(observe.Owner, wireOwner(root)) {
			t.Errorf("replacement observed wrong source epoch: %v", observe)
			return nil, status.Error(codes.InvalidArgument, "wrong source epoch")
		}
		out, err := next(ctx, req)
		if r, ok := out.(*pb.ObserveTerminalCloseResponse); ok && err == nil && r.GetState() == terminalPending {
			signalPending()
		}
		return out, err
	}))
	client, endpoint, _ := servePhase7InputHost(t, dest)
	setResumeSource(dest, s, sourceEndpoint)
	dest.coexistence.options.ControlDial = func(_ context.Context, address string, identity *pb.LifecycleIdentity) (*grpc.ClientConn, error) {
		if address != sourceEndpoint || !proto.Equal(identity, sourceID) {
			return nil, status.Error(codes.PermissionDenied, "not the fixture source")
		}
		return dialSource()
	}
	attachment, err := l.admission.AttachTerminal(root, "terminal")
	must(err)
	defer attachment.Detach()
	md, _ := metadata.FromIncomingContext(foregroundBinding(ctx, root))
	_, err = source.LifecycleRelease(metadata.NewOutgoingContext(ctx, md), &pb.LifecycleControlRequest{Target: sourceID, Source: sourceID, Owner: wireOwner(root)})
	must(err)
	assertOwners()

	resumeCtx, cancelResume := context.WithCancel(ctx)
	resumeDone := make(chan struct{})
	var resumed *pb.LifecycleControlResponse
	var resumeErr error
	defer func() { cancelResume(); <-resumeDone }()
	go func() {
		defer close(resumeDone)
		req := resumeRequest(dest, endpoint)
		req.Owner.Conversation = root.Conversation
		resumed, resumeErr = client.LifecycleResume(resumeCtx, req)
	}()
	select {
	case <-pending:
	case <-resumeDone:
		t.Fatalf("resume returned before a pending observation: %v %v", resumed, resumeErr)
	case <-ctx.Done():
		t.Fatalf("waiting for pending observation: %v", ctx.Err())
	}
	cancelTurn()
	state, reapErr := waitExit(ctx)
	if state == nil || state.Pid() != pid || state.Success() {
		t.Fatalf("owned Wait for pid %d: %v %v", pid, state, reapErr)
	}
	phase1Wait(t, ctx, cleanupEntered, "descendant cleanup join")
	t.Logf("owned Wait for worker pid %d: %v", pid, state)
	assertOwners()
	select {
	case <-turnDone:
		t.Fatalf("turn escaped required cleanup: %v", turnErr)
	default:
	}
	cleanupErr = errors.New("required descendant cleanup failed after owned Wait")
	openCleanup()
	phase1Wait(t, ctx, turnDone, "installed turn and descendant cleanup join")
	phase1Wait(t, ctx, resumeDone, "replacement refusal")
	if resumed != nil || status.Code(resumeErr) != codes.FailedPrecondition || status.Convert(resumeErr).Message() != "pending terminal close is now blocked" {
		t.Errorf("replacement must refuse ready after cleanup failure: %v %v", resumed, resumeErr)
	}
	if got := l.terminalCloses.observe(root); got != terminalBlocked {
		t.Errorf("root close: %v, want blocked", got)
	}
	if _, err := os.Stat(resumeJournal(dest.coexistence, root.Conversation)); !os.IsNotExist(err) {
		t.Errorf("refused resume unexpectedly left a journal (stat error: %v)", err)
	}
	assertOwners()
	checkEvidence()
	snap := l.admission.Snapshot(root)
	cleanupFailure, failedJoin := false, false
	for _, ticket := range snap.Tickets {
		if ticket.OriginalOwner != root || ticket.Scope.UnknownWrites != 0 || ticket.Scope.UnreportedWrites != 0 || ticket.Scope.RequiredWritesPending != 0 {
			t.Errorf("cleanup is not an unsettled write or a different epoch: %+v", ticket)
		}
		cleanupFailure = cleanupFailure || ticket.Unresolved && ticket.FirstUnresolvedReason == broker.CauseCleanup
		failedJoin = failedJoin || ticket.Scope.Sealed && ticket.Scope.JoinFailures != 0
	}
	if !cleanupFailure || !failedJoin {
		t.Errorf("missing descendant cleanup blocker or root failed join: %+v", snap.Tickets)
	}
}
