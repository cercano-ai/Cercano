package server

import (
	"context"
	"fmt"
	"path/filepath"
	"strings"
	"sync"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/compaction"
	"cercano/source/server/internal/compactiongen"
	"cercano/source/server/internal/compactor"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/recap"
	"cercano/source/server/internal/runner"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc/metadata"
)

type backgroundSaveSQLite interface {
	conversation.Store
	UpdateRecapResult(context.Context, string, string) conversation.StorageResult
	SetGeneratedTitleResult(context.Context, string, string) conversation.StorageResult
}

// backgroundSaveLog reports the exact evidence of each recap mutation.
type backgroundSaveLog struct {
	backgroundSaveSQLite
	mu  sync.Mutex
	log []string
}

func (s *backgroundSaveLog) record(name string, r conversation.StorageResult) conversation.StorageResult {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.log = append(s.log, fmt.Sprintf("%s: evidence=%d err=%v", name, r.Evidence(), r.Err))
	return r
}
func (s *backgroundSaveLog) UpdateRecapResult(ctx context.Context, id, text string) conversation.StorageResult {
	return s.record("recap", s.backgroundSaveSQLite.UpdateRecapResult(ctx, id, text))
}
func (s *backgroundSaveLog) SetGeneratedTitleResult(ctx context.Context, id, text string) conversation.StorageResult {
	return s.record("title", s.backgroundSaveSQLite.SetGeneratedTitleResult(ctx, id, text))
}

// One foreground turn schedules both zero-delay generators, then ends and
// cancels the context they were scheduled with. Nothing here forces the
// interleaving; see the deterministic tests in recap and compactiongen.
func TestZeroDelayBackgroundSavesReleaseTerminal(t *testing.T) {
	for _, key := range []string{"HOME", "XDG_CONFIG_HOME", "XDG_DATA_HOME"} {
		t.Setenv(key, t.TempDir())
	}
	h := newPhase1CloseHarness(t)
	st := h.a.coexistence.store
	for i := range 12 {
		if err := st.Append(h.stale, conversation.Turn{ID: fmt.Sprint("seed", i), ConversationID: h.old.Conversation, Role: "user", Content: strings.Repeat("context evidence ", 500)}); err != nil {
			t.Fatal(err)
		}
	}
	dir := t.TempDir()
	ag := agent.NewAgent(nil, nil, agent.WithPersistentStore(st))
	s := NewServerWithLogs(ag, nil, nil, nil, nil, filepath.Join(dir, "routing"), filepath.Join(dir, "failures"))
	s.coexistence = h.a.coexistence
	h.a = s
	t.Cleanup(func() { _ = s.Shutdown() })
	saves := &backgroundSaveLog{backgroundSaveSQLite: st.(backgroundSaveSQLite)}
	s.installPreparedScheduling(ag, func(st conversation.Store) (*recap.Generator, *compactiongen.Generator) {
		c := compactiongen.New(st, func(context.Context, []llm.Message) (compaction.StructuredSummary, error) {
			return compaction.StructuredSummary{Goal: "fixture"}, nil
		}, compactor.Config{ActivationFloorTokens: 100, SegmentTokens: 1000, VerbatimRecent: 2}, regenerationTestTokenizer{}, 0)
		c.SetEnabled(true)
		return recap.New(saves, func(context.Context, string) (string, error) { return "recap", nil }, 0, 10), c
	})
	cleanup := make(chan struct{})
	s.coexistence.options.Cleanup = func(context.Context, broker.Owner) error { close(cleanup); return nil }
	s.SetCloudLLMProvider(&scriptedProvider{})
	s.SetToolRegistry(agenttools.NewRegistry())
	s.inProcessRunner = foregroundInputRunner(func(ctx context.Context, req runner.Request, persist runner.PersistFunc) (runner.Result, error) {
		persist(llm.Message{Role: llm.RoleUser, Blocks: agent.UserMessage(req.Input, nil).Blocks})
		persist(llm.Message{Role: llm.RoleAssistant, Blocks: []llm.Block{{Type: llm.BlockText, Text: "reply"}}})
		return runner.Result{FinalText: "reply", Model: "synthetic"}, ctx.Err()
	})
	h.serve(t)
	conn, joinHandlers := deliveryLossConn(t, s)
	md, _ := metadata.FromIncomingContext(foregroundBinding(h.ctx, h.old))
	stream, err := pb.NewAgentClient(conn).StreamProcessRequest(metadata.NewOutgoingContext(h.ctx, md), &pb.ProcessRequestRequest{ConversationId: h.old.Conversation, Input: "question"})
	for err == nil {
		_, err = stream.Recv()
	}
	joinHandlers()
	h.closeTerminal(t)
	select {
	case <-cleanup:
	case <-time.After(3 * time.Second):
		saves.mu.Lock()
		defer saves.mu.Unlock()
		for _, ticket := range s.coexistence.admission.Snapshot(h.old).Tickets {
			t.Logf("blocked ticket: producer=%s scope=%+v first=%+v reason=%s source=%s", ticket.Producer, ticket.Scope, ticket.FirstFailure, ticket.FirstUnresolvedReason, ticket.FirstUnresolvedSource)
		}
		t.Fatalf("terminal release blocked; recap saves: %q", saves.log)
	}
}
