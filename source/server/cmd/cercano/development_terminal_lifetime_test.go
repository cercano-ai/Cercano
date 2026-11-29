package main

import (
	"context"
	"net"
	"path/filepath"
	"testing"
	"time"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/server"
	"cercano/source/server/pkg/devhostauth"
	"google.golang.org/grpc"
	"google.golang.org/grpc/credentials/insecure"
	health "google.golang.org/grpc/health/grpc_health_v1"
	"google.golang.org/grpc/metadata"
)

// A bounded observer handler exercises actual authenticated transport context
// propagation without requiring inference or a live runtime.
type lifetimeObserver struct {
	health.UnimplementedHealthServer
	server *server.Server
	owner  broker.Owner
}

func (o *lifetimeObserver) Check(ctx context.Context, _ *health.HealthCheckRequest) (*health.HealthCheckResponse, error) {
	_, a, _, err := o.server.BeginTerminalStream(ctx, o.owner.Conversation, 0)
	if err != nil {
		return nil, err
	}
	a.Detach()
	return &health.HealthCheckResponse{Status: health.HealthCheckResponse_SERVING}, nil
}
func TestDevelopmentHostAuthenticatedTerminalLifetime(t *testing.T) {
	ctx := t.Context()
	dir := t.TempDir()
	path := filepath.Join(dir, "store.db")
	if err := conversation.PrepareCoexistence(ctx, path); err != nil {
		t.Fatal(err)
	}
	token := filepath.Join(dir, "token")
	if err := devhostauth.Create(token); err != nil {
		t.Fatal(err)
	}
	auth, err := devhostauth.Load("host", token)
	if err != nil {
		t.Fatal(err)
	}
	srv, err := server.NewCoexistenceServer(ctx, server.CoexistenceOptions{StorePath: path, Host: "host", Build: "build", Contract: conversation.CurrentCoexistenceDeclaration(), Reload: func(context.Context, conversation.Store, *conversation.Ownership) error { return nil }, CloseParticipation: func(context.Context) error { return nil }})
	if err != nil {
		t.Fatal(err)
	}
	defer srv.CloseCoexistenceStore()
	owner, err := srv.Retain(ctx, "chat")
	if err != nil {
		t.Fatal(err)
	}
	transport, _ := newDevelopmentHostTransport(srv, nil, auth)
	defer transport.Stop()
	health.RegisterHealthServer(transport, &lifetimeObserver{server: srv, owner: owner})
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	go transport.Serve(listener)
	conn, err := grpc.NewClient(listener.Addr().String(), append([]grpc.DialOption{grpc.WithTransportCredentials(insecure.NewCredentials())}, auth.DialOptions()...)...)
	if err != nil {
		t.Fatal(err)
	}
	defer conn.Close()
	bound := metadata.NewOutgoingContext(ctx, metadata.Pairs("cercano-host-instance", owner.Host, "cercano-conversation-id", owner.Conversation, "cercano-ownership-epoch", owner.Epoch, "cercano-terminal-attachment", "terminal"))
	if _, err := health.NewHealthClient(conn).Check(bound, &health.HealthCheckRequest{}); err != nil {
		t.Fatal(err)
	}
	if err := srv.RetireSupersededCoexistence(ctx); err == nil {
		t.Fatal("observer return counted as client exit")
	}
	work, err := srv.AdmitRetainedWork(owner, broker.ForegroundWork)
	if err != nil {
		t.Fatal(err)
	}
	_ = work.Complete()
	_ = conn.Close()
	deadline := time.Now().Add(3 * time.Second)
	for time.Now().Before(deadline) {
		_ = srv.RetireSupersededCoexistence(ctx)
		select {
		case <-srv.CoexistenceRetired():
			return
		default:
		}
		time.Sleep(time.Millisecond)
	}
	t.Fatal("actual terminal connection exit did not permit retirement")
}
