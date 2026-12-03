package ui

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"net"
	"os"
	"os/exec"
	"path/filepath"
	"strconv"
	"strings"
	"testing"
	"time"

	"cercano/source/server/pkg/devhostauth"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/genproto/googleapis/rpc/errdetails"
	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
	"google.golang.org/protobuf/proto"
)

const closeJourneyDeniedPortsEnv = "CERCANO_TEST_DENIED_LOOPBACK_PORTS"

// Match the cutover fixture's bounded allocation: binding can succeed even
// when the qualification profile denies outbound connections to that port.
func listenPendingClosePeer() (net.Listener, error) {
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
			return nil, fmt.Errorf("bind pending-close peer: %w", err)
		}
		addr := lis.Addr().(*net.TCPAddr)
		if !denied[addr.Port] {
			return lis, nil
		}
		if err := lis.Close(); err != nil {
			return nil, fmt.Errorf("close denied pending-close peer listener on %s: %w", addr, err)
		}
	}
	return nil, fmt.Errorf("pending-close peer: all %d listener allocations matched %s", attempts, closeJourneyDeniedPortsEnv)
}

// The ordinary bridge supplies the real destination coordinator and durable source
// owner. Only the destination's authenticated read-only source observation is
// scripted, so we can hold PENDING for the entire production preflight budget.
// This does not test how the source produces PENDING (covered by server tests).
type reopenClosePeer struct {
	pb.UnimplementedAgentServer
	source           DevHostSelection
	observationError error
	observations     chan struct{}
}

func (p *reopenClosePeer) GetDevelopmentHostIdentity(context.Context, *pb.GetDevelopmentHostIdentityRequest) (*pb.GetDevelopmentHostIdentityResponse, error) {
	id := p.source.Identity
	return &pb.GetDevelopmentHostIdentityResponse{HostInstance: id.Host, Build: id.Build, Contract: id.Contract, SchemaVersion: id.Schema}, nil
}

func (p *reopenClosePeer) ObserveTerminalClose(_ context.Context, req *pb.ObserveTerminalCloseRequest) (*pb.ObserveTerminalCloseResponse, error) {
	want := &pb.LifecycleOwner{Host: p.source.Identity.Host, Conversation: p.source.Conversation, Epoch: p.source.Epoch}
	if !proto.Equal(req.GetTarget(), p.source.Identity) || !proto.Equal(req.GetOwner(), want) {
		return nil, status.Error(codes.InvalidArgument, "unexpected observation identity or owner")
	}
	select {
	case p.observations <- struct{}{}:
	default:
	}
	if p.observationError != nil {
		return nil, p.observationError
	}
	return &pb.ObserveTerminalCloseResponse{State: pb.TerminalCloseState_TERMINAL_CLOSE_STATE_PENDING}, nil
}

func TestReopenTerminalCloseDeadline(t *testing.T) {
	binary := os.Getenv("CERCANO_RESUME_PROBE_BINARY")
	if binary == "" {
		t.Skip("requires explicit disposable server test binary")
	}
	isolateOrdinaryUI(t)
	t.Setenv("CERCANO_DISABLE_CREDENTIALS", "1")
	root := t.TempDir()
	manifest := filepath.Join(root, "source.json")
	check := func(err error) {
		t.Helper()
		if err != nil {
			t.Fatal(err)
		}
	}
	ctx, cancel := context.WithTimeout(t.Context(), 30*time.Second)
	defer cancel()
	bridge := exec.CommandContext(ctx, binary, "-test.run=^TestOrdinaryCloseJourneyBridge$", "-test.timeout=25s")
	bridge.Env = []string{"HOME=" + root, "XDG_CONFIG_HOME=" + root, "TMPDIR=" + root, "PATH=/usr/bin:/bin", "CERCANO_DISABLE_CREDENTIALS=1", "CERCANO_ORDINARY_CLOSE_MANIFEST=" + manifest}
	if base := os.Getenv("CERCANO_CLOSE_PROBE_WORKER_BASE"); base != "" {
		bridge.Env = append(bridge.Env, "CERCANO_CLOSE_PROBE_WORKER_BASE="+base)
	}
	if denied := os.Getenv(closeJourneyDeniedPortsEnv); denied != "" {
		bridge.Env = append(bridge.Env, closeJourneyDeniedPortsEnv+"="+denied)
	}
	var log bytes.Buffer
	bridge.Stdout, bridge.Stderr = &log, &log
	in, err := bridge.StdinPipe()
	check(err)
	check(bridge.Start())
	defer func() {
		in.Close()
		if err := bridge.Wait(); err != nil || t.Failed() {
			t.Logf("disposable bridge: %v\n%s", err, log.String())
			if err != nil {
				t.Fail()
			}
		}
	}()
	for {
		if _, err := os.Stat(manifest); err == nil {
			break
		} else if !os.IsNotExist(err) {
			t.Fatal(err)
		}
		check(ctx.Err())
		time.Sleep(10 * time.Millisecond)
	}
	source, err := ReadDevHostSelection(manifest)
	check(err)
	old, err := source.Dial(ctx)
	check(err)
	defer old.Close()
	dest, err := latestResumeSelection(source)
	check(err)
	if dest.Identity.Host == source.Identity.Host {
		t.Fatal("expected distinct reopen destination")
	}
	auth, err := devhostauth.Load(source.Identity.Host, source.TokenFile)
	check(err)
	dir := filepath.Join(filepath.Dir(source.Identity.Store), "hosts")
	check(os.MkdirAll(dir, 0700))
	record := filepath.Join(dir, "cli-close-peer.json")

	deadline := status.FromContextError(context.DeadlineExceeded)
	withInfo := func(st *status.Status, domain, reason string) *status.Status {
		detailed, err := st.WithDetails(&errdetails.ErrorInfo{Domain: domain, Reason: reason})
		check(err)
		return detailed
	}
	const domain, reason = "ownership.cercano.ai", "TERMINAL_CLOSE_PENDING"
	for _, tc := range []struct {
		name       string
		pending    bool
		wantStatus *status.Status
	}{
		{"pending", true, withInfo(deadline, domain, reason)},
		{"generic-observation-deadline", false, deadline},
		{"wrong-domain", false, withInfo(deadline, "other.cercano.ai", reason)},
		{"wrong-reason", false, withInfo(deadline, domain, "OTHER_REASON")},
		{"wrong-code", false, withInfo(status.New(codes.FailedPrecondition, "fixture refusal"), domain, reason)},
	} {
		t.Run(tc.name, func(t *testing.T) {
			check := func(err error) {
				t.Helper()
				if err != nil {
					t.Fatal(err)
				}
			}
			lis, err := listenPendingClosePeer()
			check(err)
			peer := &reopenClosePeer{source: source, observationError: tc.wantStatus.Err()}
			minObservations := 1
			if tc.pending {
				peer.observationError = nil
				minObservations = 2
			}
			peer.observations = make(chan struct{}, minObservations)
			g := grpc.NewServer(auth.ServerOptions()...)
			pb.RegisterAgentServer(g, peer)
			served := make(chan struct{})
			go func() { defer close(served); _ = g.Serve(lis) }()
			t.Cleanup(func() { g.Stop(); <-served })
			advertised := source
			advertised.Endpoint = lis.Addr().String()
			data, err := json.Marshal(advertised)
			check(err)
			check(os.WriteFile(record, data, 0600))
			t.Cleanup(func() {
				if err := os.Remove(record); err != nil {
					t.Error(err)
				}
			})

			m := New(old, false).WithDevHost(source, "fixture")
			// A different default generation forces the normal /resume dispatch to
			// reopen even though the requested conversation is the current one.
			m.devHost.defaultSelection = dest
			chat := m.mainChat()
			entry := &Entry{Role: RoleAssistant, Content: "existing chat"}
			chat.AppendEntry(entry)
			n := len(chat.Entries())
			opening, command := m.runSlash("/resume " + source.Conversation)
			if command == nil {
				t.Fatal("no reopen command")
			}
			msg := command()
			r, ok := msg.(devHostResult)
			if !ok {
				t.Fatalf("unexpected command result %T", msg)
			}
			if r.client != nil {
				defer r.client.Close()
			}
			if r.action != "reopen" || r.client != nil || r.selection != nil || !proto.Equal(status.Convert(r.err).Proto(), tc.wantStatus.Proto()) {
				t.Fatalf("expected %v without replacement selection, got %v", tc.wantStatus.Proto(), status.Convert(r.err).Proto())
			}
			if len(peer.observations) != minObservations {
				t.Fatal("did not reach exact authenticated source observation")
			}
			next, follow := opening.(Model).Update(msg)
			after := next.(Model)
			if after.devHost.selection != source || after.devHost.defaultSelection != dest || after.agent != old || after.convID != source.Conversation || after.convRef.id != source.Conversation || after.mainChat() != chat {
				t.Fatal("failed reopen replaced source binding or chat")
			}
			if follow != nil || after.devHost.busy || after.pendingConfirm != nil || len(after.confirmQueue) != 0 {
				t.Fatal("failed reopen scheduled work, stayed busy, or offered confirmation")
			}
			entries := after.mainChat().Entries()
			if len(entries) != n+1 || entries[n-1] != entry || entry.Content != "existing chat" {
				t.Fatal("expected old chat followed by exactly one notice")
			}
			wantNotice := "Could not reopen conversation: " + fmt.Sprint(tc.wantStatus.Err())
			if tc.pending {
				wantNotice = "Could not reopen conversation: the previous host was still closing at the last check. Wait for it to finish, then retry reopening."
			}
			if got := entries[n].Content; got != wantNotice {
				t.Errorf("notice = %q, want %q", got, wantNotice)
			}
		})
	}
}
