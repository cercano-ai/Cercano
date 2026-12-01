package server

import (
	"context"
	"errors"
	"io"
	"path/filepath"
	"testing"

	"google.golang.org/grpc/metadata"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
	pb "cercano/source/server/pkg/proto"
)

type contextUsageSQLite interface {
	conversation.Store
	EnsureConversationResult(context.Context, string, string, string) conversation.StorageResult
	AppendResult(context.Context, conversation.Turn) conversation.StorageResult
	SaveContextUsageResult(context.Context, conversation.ContextUsage) conversation.StorageResult
}

// Both entry points delegate to SQLite first, so the same probe exercises the
// legacy caller before conversion and the evidence path after conversion.
type contextUsageAckStore struct {
	contextUsageSQLite
	afterCommit func(context.Context) error
}

func (s contextUsageAckStore) SaveContextUsage(ctx context.Context, u conversation.ContextUsage) error {
	return s.SaveContextUsageResult(ctx, u).Err
}

func (s contextUsageAckStore) SaveContextUsageResult(ctx context.Context, u conversation.ContextUsage) conversation.StorageResult {
	r := s.contextUsageSQLite.SaveContextUsageResult(ctx, u)
	if r.Evidence() == conversation.OutcomeCommitted && u.Source == "turn" {
		if err := s.afterCommit(ctx); err != nil {
			return conversation.NewStorageResult(conversation.OutcomeUnknown, err)
		}
	}
	return r
}

func TestForegroundContextUsageTerminalDrain(t *testing.T) {
	for _, mode := range []string{"committed", "lost-ack", "earlier-uncertainty"} {
		t.Run(mode, func(t *testing.T) {
			h := newPhase1CloseHarness(t)
			entered := make(chan *foregroundWork, 1)
			finish, allowAck := phase1Barrier()
			defer allowAck()
			st := contextUsageAckStore{contextUsageSQLite: h.a.coexistence.store.(contextUsageSQLite), afterCommit: func(ctx context.Context) error {
				w, _ := ctx.Value(foregroundKey{}).(*foregroundWork)
				if mode == "earlier-uncertainty" && w != nil && w.scope != nil {
					// Seed a separate unknown obligation before usage reports success,
					// without introducing an unrelated turn-response failure.
					other, err := w.scope.RegisterWrite(conversation.RequireWrite)
					if err != nil {
						t.Error(err)
					} else if err := other.Record(conversation.StorageResult{}); err != nil {
						t.Error(err)
					}
				}
				entered <- w
				<-finish
				if mode == "lost-ack" {
					return errors.New("injected loss of context usage commit acknowledgement")
				}
				return nil
			}}
			dir := t.TempDir()
			s := NewServerWithLogs(agent.NewAgent(nil, nil, agent.WithPersistentStore(st)), nil, nil, nil, nil, filepath.Join(dir, "routing"), filepath.Join(dir, "failures"))
			s.coexistence = h.a.coexistence
			h.a = s
			t.Cleanup(func() { _ = s.Shutdown() })
			cleanupEntered := make(chan struct{})
			s.coexistence.options.Cleanup = func(context.Context, broker.Owner) error {
				close(cleanupEntered)
				return nil
			}
			s.SetToolRegistry(agenttools.NewRegistry())
			s.SetCloudLLMProvider(&scriptedProvider{
				caps:    inference.Capabilities{SupportsTools: true},
				scripts: [][]llm.Block{{{Type: llm.BlockText, Text: "output"}}},
			})
			h.serve(t)
			md, _ := metadata.FromIncomingContext(foregroundBinding(h.ctx, h.old))
			stream, err := h.source.StreamProcessRequest(metadata.NewOutgoingContext(h.ctx, md), &pb.ProcessRequestRequest{ConversationId: h.old.Conversation, Input: "hello"})
			if err != nil {
				t.Fatal(err)
			}
			var w *foregroundWork
			select {
			case w = <-entered:
				if w == nil || w.scope == nil {
					t.Fatal("runner accounting callback lost its foreground scope")
				}
			case <-h.ctx.Done():
				t.Fatal("usage write did not commit:", h.ctx.Err())
			}
			var earlierUnknown int
			if mode == "earlier-uncertainty" {
				earlierUnknown = 1
			}
			if d := w.ticket.Diagnostic(); d.Scope.UnreportedWrites != 1 || d.Scope.UnknownWrites != earlierUnknown {
				t.Fatalf("usage write not independently registered before storage returned: %+v", d)
			}
			h.closeTerminal(t)
			h.durable(t, "owned", h.old.Host, h.old.Epoch)
			// Only the test observes this row; production must not reconcile
			// unknown acknowledgements from a read of the cache.
			if snap, ok, err := h.b.coexistence.store.GetContextUsage(h.ctx, h.old.Conversation); err != nil || !ok || snap.Source != "turn" || snap.EstimatedRequest <= 0 {
				t.Fatalf("usage was not durably committed: %+v %t %v", snap, ok, err)
			}
			allowAck()
			var final bool
			for {
				resp, err := stream.Recv()
				if err != nil {
					if err != io.EOF || !final {
						t.Fatalf("best-effort cache interfered with the turn: final=%t err=%v", final, err)
					}
					break
				}
				final = final || resp.GetFinalResponse() != nil
			}
			if turns, err := st.GetTurns(h.ctx, h.old.Conversation); err != nil || len(turns) != 2 || turns[1].Role != "assistant" {
				t.Fatalf("expected independent committed user and assistant writes: %+v %v", turns, err)
			}
			blocked := mode != "committed"
			wantUnknown := earlierUnknown
			if mode == "lost-ack" {
				wantUnknown++
			}
			d := w.ticket.Diagnostic()
			if d.OriginalOwner != h.old || !d.Scope.Sealed || d.Unresolved != blocked || d.Scope.UnknownWrites != wantUnknown || d.Scope.UnreportedWrites != 0 || d.Scope.RequiredWritesPending != 0 {
				t.Fatalf("wrong sealed scope: %+v", d)
			}
			if mode == "lost-ack" && d.FirstFailure.Category != broker.CauseUsageWrite {
				t.Fatalf("missing usage-write provenance: %+v", d)
			}
			if !blocked {
				phase1Wait(t, h.ctx, cleanupEntered, "source teardown")
				s.coexistence.mu.Lock()
				s.coexistence.mu.Unlock()
				h.durable(t, "released", h.old.Host, h.old.Epoch)
			}
			h.resume(t, blocked)
		})
	}
}
