package ui

import (
	"context"
	"net"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
)

type googleUIRPC struct {
	proto.UnimplementedAgentServer
	calls     atomic.Int32
	started   chan struct{}
	cancelled chan struct{}
	block     bool
}

func (*googleUIRPC) GetGoogleStatus(context.Context, *proto.GoogleAccountRequest) (*proto.GoogleAccountStatus, error) {
	return &proto.GoogleAccountStatus{State: "setup-required", Action: "Approved registration required", UpstreamState: "disabled", Done: true}, nil
}
func (*googleUIRPC) DisconnectGoogle(context.Context, *proto.GoogleAccountRequest) (*proto.GoogleAccountStatus, error) {
	return &proto.GoogleAccountStatus{State: "disconnected", LocalRemoved: true, RevocationUnconfirmed: true, Action: "Remote revocation unconfirmed", UpstreamState: "disabled", Done: true}, nil
}
func (s *googleUIRPC) ConnectGoogle(_ *proto.GoogleAccountRequest, stream proto.Agent_ConnectGoogleServer) error {
	s.calls.Add(1)
	if e := stream.Send(&proto.GoogleAccountStatus{State: "authorizing", UpstreamState: "disabled"}); e != nil {
		return e
	}
	if s.block {
		close(s.started)
		<-stream.Context().Done()
		close(s.cancelled)
		return stream.Context().Err()
	}
	return stream.Send(&proto.GoogleAccountStatus{State: "connected", Email: "fake@example.test", CredentialConnected: true, UpstreamState: "disabled", Done: true})
}
func googleUIClient(t *testing.T, s *googleUIRPC, remote bool) *agentclient.Client {
	t.Helper()
	l, e := net.Listen("tcp", "127.0.0.1:0")
	if e != nil {
		t.Fatal(e)
	}
	gs := grpc.NewServer()
	proto.RegisterAgentServer(gs, s)
	go gs.Serve(l)
	t.Cleanup(gs.Stop)
	var c *agentclient.Client
	if remote {
		c, e = agentclient.DialExisting(context.Background(), l.Addr().String())
	} else {
		c, e = agentclient.Dial(context.Background(), l.Addr().String())
	}
	if e != nil {
		t.Fatal(e)
	}
	t.Cleanup(func() { c.Close() })
	return c
}
func TestGoogleAccountUIRPC(t *testing.T) {
	stub := &googleUIRPC{}
	m := Model{agent: googleUIClient(t, stub, false)}
	next, cmd := m.startGoogleAccount("status")
	m = next.(Model)
	next, _ = m.googleAccountResult(cmd().(googleAccountResultMsg))
	m = next.(Model)
	if m.googleAccountModal.busy || !strings.Contains(m.googleAccountModal.view(), "setup-required") {
		t.Fatal(m.googleAccountModal)
	}
	for _, key := range []string{"c", "r"} {
		next, cmd = m.googleAccountKey(key)
		m = next.(Model)
		next, cmd = m.googleAccountResult(cmd().(googleAccountResultMsg))
		m = next.(Model)
		if cmd == nil || !m.googleAccountModal.busy {
			t.Fatal("missing stream continuation")
		}
		next, _ = m.googleAccountResult(cmd().(googleAccountResultMsg))
		m = next.(Model)
		v := m.googleAccountModal.view()
		if m.googleAccountModal.busy || !strings.Contains(v, "fake@example.test") || !strings.Contains(v, "DISABLED") || !strings.Contains(v, "separate") {
			t.Fatal(v)
		}
	}
	next, cmd = m.googleAccountKey("d")
	m = next.(Model)
	next, _ = m.googleAccountResult(cmd().(googleAccountResultMsg))
	m = next.(Model)
	if !m.googleAccountModal.status.RevocationUnconfirmed || !strings.Contains(m.googleAccountModal.text, "unconfirmed") {
		t.Fatal(m.googleAccountModal)
	}
	if stub.calls.Load() != 2 {
		t.Fatal("connect/reconnect not sent")
	}
}
func TestGoogleAccountUIExplicitRemoteRefusesConnect(t *testing.T) {
	stub := &googleUIRPC{}
	m := Model{agent: googleUIClient(t, stub, true)}
	next, cmd := m.startGoogleAccount("connect")
	m = next.(Model)
	next, _ = m.googleAccountResult(cmd().(googleAccountResultMsg))
	m = next.(Model)
	if stub.calls.Load() != 0 || !strings.Contains(m.googleAccountModal.text, "explicit remote") {
		t.Fatal(m.googleAccountModal)
	}
	for _, action := range []string{"status", "disconnect"} {
		next, cmd = m.startGoogleAccount(action)
		m = next.(Model)
		r := cmd().(googleAccountResultMsg)
		if r.err != nil || r.status == nil {
			t.Fatal(r)
		}
	}
}
func TestGoogleAccountUICloseCancelsAndIgnoresStale(t *testing.T) {
	stub := &googleUIRPC{block: true, started: make(chan struct{}), cancelled: make(chan struct{})}
	m := Model{agent: googleUIClient(t, stub, false)}
	next, cmd := m.startGoogleAccount("connect")
	m = next.(Model)
	r := cmd().(googleAccountResultMsg)
	next, _ = m.googleAccountResult(r)
	m = next.(Model)
	select {
	case <-stub.started:
	case <-time.After(3 * time.Second):
		t.Fatal("stream not started")
	}
	next, _ = m.googleAccountKey("esc")
	m = next.(Model)
	select {
	case <-stub.cancelled:
	case <-time.After(3 * time.Second):
		t.Fatal("modal close did not cancel RPC")
	}
	next, cmd = m.googleAccountResult(r)
	m = next.(Model)
	if m.googleAccountModal != nil || cmd != nil {
		t.Fatal("stale result reopened modal")
	}
	next, cmd = m.startGoogleAccount("status")
	m = next.(Model)
	old := r.attempt
	next, _ = m.googleAccountResult(googleAccountResultMsg{attempt: old, status: &proto.GoogleAccountStatus{State: "connected", Done: true}})
	m = next.(Model)
	if !m.googleAccountModal.busy {
		t.Fatal("stale attempt overwrote new request")
	}
	m.googleAccountModal.cancel()
}
