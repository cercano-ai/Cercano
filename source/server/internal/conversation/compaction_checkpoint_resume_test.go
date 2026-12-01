package conversation_test

import (
	"context"
	"errors"
	"fmt"
	"net"
	"path/filepath"
	"reflect"
	"strings"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/compaction"
	"cercano/source/server/internal/compactiongen"
	"cercano/source/server/internal/compactor"
	"cercano/source/server/internal/contextmeter"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/hostsvc/persistence"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/recap"
	"cercano/source/server/internal/server"
	"cercano/source/server/pkg/config"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/peer"
)

// Lives in the external conversation tests so the commit seam stays test-only:
// installPreparedScheduling receives the actual SQLite store, not an adapter.
func TestVerifiedCheckpointTerminalResume(t *testing.T) {
	for _, independent := range []string{"none", "before", "after"} {
		t.Run(independent, func(t *testing.T) {
			ctx, cancel := context.WithTimeout(t.Context(), 10*time.Second)
			defer cancel()
			must := func(err error) {
				t.Helper()
				if err != nil {
					t.Fatal(err)
				}
			}
			path := filepath.Join(t.TempDir(), "chat.db")
			must(conversation.PrepareCoexistence(ctx, path))
			declaration := conversation.CurrentCoexistenceDeclaration()
			var generator *compactiongen.Generator
			open := func(host string) (*server.Server, *agent.Agent, *pb.LifecycleIdentity) {
				dir := t.TempDir()
				var a *agent.Agent
				var cap *conversation.Ownership
				opts := server.PreparedServerOptions{
					Config:     config.Config{OpenRuntime: "synthetic"},
					ConfigPath: filepath.Join(dir, "config"), RoutingPath: filepath.Join(dir, "routes"), FailurePath: filepath.Join(dir, "failures"),
					Coexistence: server.CoexistenceOptions{
						StorePath: path, Host: host, Build: host, Contract: declaration,
						ControlAuthorize:   func(context.Context) error { return nil },
						CloseParticipation: func(context.Context) error { return nil },
						Reload:             func(_ context.Context, _ conversation.Store, o *conversation.Ownership) error { cap = o; return nil },
					},
					Agent: func(st conversation.Store) (*agent.Agent, error) {
						a = agent.NewAgent(nil, nil, agent.WithPersistentStore(st))
						return a, nil
					},
				}
				if host == "A" {
					opts.Scheduling = func(st conversation.Store) (*recap.Generator, *compactiongen.Generator) {
						generator = compactiongen.New(st, func(context.Context, []llm.Message) (compaction.StructuredSummary, error) {
							return compaction.StructuredSummary{Goal: "saved goal"}, nil
						}, compactor.Config{ActivationFloorTokens: 100, SegmentTokens: 1000, VerbatimRecent: 2}, contextmeter.Default(), 0)
						generator.SetEnabled(true)
						return nil, generator
					}
				}
				s, err := server.NewPreparedServer(ctx, opts, nil, nil, nil, nil)
				must(err)
				t.Cleanup(func() {
					if err := s.Shutdown(); err != nil {
						t.Error(err)
					}
					if cap != nil {
						_ = cap.Close()
					}
					_ = s.CloseCoexistenceStore()
				})
				return s, a, &pb.LifecycleIdentity{Host: host, Build: host, Store: path, Schema: int32(declaration.SchemaVersion), Contract: declaration.Contract}
			}
			src, a, aid := open("A")
			dst, b, bid := open("B")
			old, err := src.Retain(ctx, "chat")
			must(err)
			control := peer.NewContext(ctx, &peer.Peer{Addr: &net.TCPAddr{IP: net.IPv4(127, 0, 0, 1), Port: 1}})
			bound := metadata.NewIncomingContext(control, metadata.Pairs("cercano-host-instance", "A", "cercano-conversation-id", "chat", "cercano-ownership-epoch", old.Epoch, "cercano-terminal-attachment", "terminal"))
			owned, attachment, ticket, err := src.BeginTerminalStream(bound, "chat", broker.ForegroundWork)
			must(err)
			defer attachment.Detach()
			st := a.PersistentStore()
			must(st.EnsureConversation(owned, "chat", "", ""))
			for i := 0; i < 12; i++ {
				must(st.Append(owned, conversation.Turn{ID: fmt.Sprint(i), ConversationID: "chat", Role: "user", Content: strings.Repeat("context evidence ", 500), CreatedAt: time.Unix(int64(100+i), 0)}))
			}
			loseChat := func() {
				lost := errors.New("independent chat ack lost")
				injected := conversation.WithLostCheckpointAckForTest(owned, func() {}, lost)
				p := persistence.New(a, nil, nil, nil, nil, nil, nil, nil)
				p.PersistTurn(injected, "chat", llm.Message{Role: llm.RoleUser, Blocks: []llm.Block{{Type: llm.BlockText, Text: "independent"}}})
				if err := persistence.WriteFailure(owned); !errors.Is(err, lost) {
					t.Fatalf("append failure: %v", err)
				}
			}
			if independent == "before" {
				loseChat()
			}
			transcript, err := st.GetTurns(ctx, "chat")
			must(err)
			committed, allowAck := make(chan struct{}), make(chan struct{})
			scheduled := conversation.WithLostCheckpointAckForTest(owned, func() {
				close(committed)
				select {
				case <-allowAck:
				case <-ctx.Done():
				}
			}, errors.New("checkpoint commit ack lost"))
			must(a.ScheduleCompactionContext(scheduled, "chat"))
			select {
			case <-committed:
			case <-ctx.Done():
				t.Fatal(ctx.Err())
			}
			req := &pb.LifecycleControlRequest{Target: aid, Source: aid, Owner: &pb.LifecycleOwner{Host: "A", Conversation: "chat", Epoch: old.Epoch}}
			_, err = src.LifecycleRelease(bound, req)
			must(err)
			close(allowAck)
			must(generator.Close(ctx)) // join verification before the late independent mutation
			if independent == "after" {
				loseChat()
			}
			err = ticket.Complete()
			if (independent == "none" && err != nil) || (independent != "none" && !errors.Is(err, broker.ErrAdmissionBusy)) {
				t.Fatalf("foreground completion: %v", err)
			}
			if independent == "none" {
				for {
					listed, err := src.LifecycleList(control, req)
					must(err)
					if len(listed.Retained) == 0 {
						break
					}
					select {
					case <-ctx.Done():
						t.Fatal("source teardown", ctx.Err())
					case <-time.After(time.Millisecond):
					}
				}
			}
			read := b.PersistentStore()
			row, err := conversation.ReadOwnership(ctx, read, "chat")
			must(err)
			if row.Epoch != old.Epoch || row.Owner != "A" || (independent == "none" && row.State != "released") || (independent != "none" && row.State != "owned") {
				t.Fatalf("source durable owner: %+v", row)
			}
			saved, err := read.GetCompaction(ctx, "chat")
			must(err)
			if saved.FrozenThrough == 0 || !strings.Contains(saved.ConsolidatedJSON, "saved goal") || !strings.Contains(saved.ConsolidatedJSON, "_cercano_checkpoint_v1") {
				t.Fatalf("missing checkpoint: %+v", saved)
			}
			resumed, err := dst.LifecycleResume(control, &pb.LifecycleControlRequest{Target: bid, Owner: &pb.LifecycleOwner{Conversation: "chat"}})
			if independent != "none" {
				turns, readErr := read.GetTurns(ctx, "chat")
				must(readErr)
				if len(turns) != 13 || turns[12].Content != "independent" {
					t.Fatal("missing independent durable append")
				}
				if err == nil {
					t.Fatalf("transferred despite independent %s write", independent)
				}
				return
			}
			must(err)
			if !resumed.Ready || resumed.Owner.Host != "B" || resumed.Owner.Epoch == "" || resumed.Owner.Epoch == old.Epoch {
				t.Fatalf("resume: %v", resumed)
			}
			row, err = conversation.ReadOwnership(ctx, read, "chat")
			must(err)
			if row.State != "owned" || row.Owner != "B" || row.Epoch != resumed.Owner.Epoch {
				t.Fatalf("destination durable owner: %+v", row)
			}
			if err := st.Append(owned, conversation.Turn{ID: "stale", ConversationID: "chat", Role: "user", Content: "stale"}); err == nil {
				t.Fatal("stale append succeeded")
			}
			got, err := read.GetTurns(ctx, "chat")
			must(err)
			if len(got) != 12 || !reflect.DeepEqual(got, transcript) {
				t.Fatal("resumed transcript changed")
			}
		})
	}
}
