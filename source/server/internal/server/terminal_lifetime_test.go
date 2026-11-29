package server

import (
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"context"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/stats"
	"path/filepath"
	"testing"
	"time"
)

func TestSupersededTerminalLifetime(t *testing.T) {
	for _, unresolved := range []bool{false, true} {
		t.Run(map[bool]string{false: "completion", true: "unresolved"}[unresolved], func(t *testing.T) {
			ctx := context.Background()
			path := filepath.Join(t.TempDir(), "store.db")
			if err := conversation.PrepareCoexistence(ctx, path); err != nil {
				t.Fatal(err)
			}
			s, err := NewCoexistenceServer(ctx, CoexistenceOptions{StorePath: path, Host: "host", Build: "build", Contract: conversation.CurrentCoexistenceDeclaration(), Reload: func(context.Context, conversation.Store, *conversation.Ownership) error { return nil }, CloseParticipation: func(context.Context) error { return nil }})
			if err != nil {
				t.Fatal(err)
			}
			defer s.CloseCoexistenceStore()
			owner, err := s.Retain(ctx, "chat")
			if err != nil {
				t.Fatal(err)
			}
			defer func() {
				s.coexistence.mu.Lock()
				defer s.coexistence.mu.Unlock()
				for _, o := range s.coexistence.owners {
					_ = o.Close()
				}
			}()
			h := s.TerminalLifetimeStats()
			connect := func() context.Context {
				conn := h.TagConn(ctx, &stats.ConnTagInfo{})
				bound := metadata.NewIncomingContext(conn, metadata.Pairs("cercano-host-instance", owner.Host, "cercano-conversation-id", owner.Conversation, "cercano-ownership-epoch", owner.Epoch, "cercano-terminal-attachment", "terminal"))
				_, a, _, err := s.BeginTerminalStream(bound, owner.Conversation, 0)
				if err != nil {
					t.Fatal(err)
				}
				a.Detach() // observer ends, client remains
				return conn
			}
			first, second := connect(), connect()
			work, err := s.AdmitRetainedWork(owner, broker.PersistenceWork)
			if err != nil {
				t.Fatal(err)
			}
			if err := s.RetireSupersededCoexistence(ctx); err == nil {
				t.Fatal("retired with clients")
			}
			h.HandleConn(first, &stats.ConnEnd{})
			_ = s.RetireSupersededCoexistence(ctx)
			probe, err := s.AdmitRetainedWork(owner, broker.ForegroundWork)
			if err != nil {
				t.Fatalf("remaining client lost admission: %v", err)
			}
			_ = probe.Complete()
			h.HandleConn(second, &stats.ConnEnd{})
			// Generic/current-host retirement must not initiate draining.
			_ = s.RetireCoexistence(ctx)
			probe, err = s.AdmitRetainedWork(owner, broker.ForegroundWork)
			if err != nil {
				t.Fatalf("current retention changed: %v", err)
			}
			_ = probe.Complete()
			_ = s.RetireSupersededCoexistence(ctx)
			if extra, e := s.AdmitRetainedWork(owner, broker.ForegroundWork); e == nil {
				_ = extra.Complete()
				t.Fatal("final disconnect did not fence admission")
			}
			if _, e := s.AttachRetained(owner); e == nil {
				t.Fatal("reconnect reopened draining owner")
			}
			select {
			case <-s.CoexistenceRetired():
				t.Fatal("retired pending work")
			default:
			}
			if unresolved {
				if err := work.PersistenceFailed(broker.CauseRelinquish); err != nil {
					t.Fatal(err)
				}
				for i := 0; i < 3; i++ {
					if err := s.RetireSupersededCoexistence(ctx); err == nil {
						t.Fatal("unresolved persistence retired")
					}
				}
				retained, err := s.ListRetained()
				if err != nil || len(retained) != 1 {
					t.Fatalf("lost unresolved owner: %v %v", retained, err)
				}
				return
			}
			if err := work.Complete(); err != nil {
				t.Fatal(err)
			}
			deadline := time.Now().Add(3 * time.Second)
			for time.Now().Before(deadline) {
				_ = s.RetireSupersededCoexistence(ctx)
				select {
				case <-s.CoexistenceRetired():
					return
				default:
				}
				time.Sleep(time.Millisecond)
			}
			t.Fatal("completed disconnected owner did not retire")
		})
	}
}
