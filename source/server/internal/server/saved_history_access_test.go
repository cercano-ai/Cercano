package server

import (
	"context"
	"errors"
	"fmt"
	"io"
	"strings"
	"testing"

	"cercano/source/server/internal/conversation"
	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/status"
	protobuf "google.golang.org/protobuf/proto"
)

// Every value a read-only reader must never receive contains this marker.
const historySecret = "SECRET"

// mixedHistory holds every shape a saved chat can contain.
func mixedHistory(id string) []conversation.Turn {
	turns := []conversation.Turn{
		{Role: "user", Content: "plain question"},
		{Role: "user", Content: "with picture", BlocksJSON: `[{"type":"text","text":"with picture "},{"type":"image","media_type":"image/png","image_data":"SECRET"}]`},
		// The flat column of an older writer echoes the call.
		{Role: "assistant", Content: "prose SECRET", BlocksJSON: `[{"type":"reasoning","reasoning_id":"SECRET","reasoning_data":"SECRET"},{"type":"text","text":"I will check."},{"type":"tool_use","id":"SECRET-id","name":"SECRET-tool","input":{"cmd":"SECRET"}}]`},
		{Role: "user", Content: "SECRET echo", BlocksJSON: `[{"type":"tool_result","tool_use_id":"SECRET-id","content":"SECRET","start_line":7},{"type":"image","media_type":"image/png","image_data":"SECRET"},{"type":"text","text":"SECRET echo"}]`},
		{Role: "assistant", BlocksJSON: `[{"type":"tool_use","id":"SECRET-id2","name":"SECRET-tool","input":{"cmd":"SECRET"}}]`},
		{Role: "assistant", Content: "SECRET", BlocksJSON: `[{"type":"future_kind","text":"SECRET"},{"type":"text","text":"SECRET","extra":1},{"type":"text","type":"tool_result","text":"SECRET"},{"type":"text","text":"known part"}]`},
		{Role: "user", Content: "SECRET", BlocksJSON: `[{"type":"server_tool_result","content":"SECRET"},{"type":"text","text":"SECRET"}]`},
		{Role: "assistant", Content: "SECRET", BlocksJSON: `{not json SECRET`},
		{Role: "tool", Content: "SECRET"},
		{Role: "system", Content: "SECRET host envelope"},
		{Role: "future_role", Content: "SECRET"},
		{Role: "assistant", Content: "final answer", TokensIn: 5, TokensOut: 6, LatencyMs: 7},
	}
	for i := range turns {
		turns[i].ConversationID = id
		turns[i].ID = fmt.Sprintf("%s-%02d", id, i)
	}
	return turns
}

var visibleMessages = []string{"plain question", "with picture [Image omitted]", "I will check.", "known part", "final answer"}

func newHistoryFixture(t *testing.T) *toolCallAccessFixture {
	t.Helper()
	f := newToolCallAccessFixture(t)
	for _, id := range []string{"parent", "saved"} {
		ctx := conversation.WithOwnership(t.Context(), f.s.coexistence.owners[id])
		for _, turn := range mixedHistory(id) {
			if err := f.s.persistSvc.Store().Append(ctx, turn); err != nil {
				t.Fatal(err)
			}
		}
	}
	return f
}

type historyRead struct {
	wire  string   // everything the server sent
	texts []string // non-empty message text in order
	turns int
}

// readHistory runs one history RPC and returns all it delivered.
func (f *toolCallAccessFixture) readHistory(rpc, id string, md metadata.MD) (out historyRead, err error) {
	ctx, cancel := context.WithCancel(metadata.NewOutgoingContext(f.ctx, md))
	defer cancel()
	add := func(m protobuf.Message, turns []*proto.PersistedTurn) {
		out.wire += fmt.Sprint(m)
		for _, turn := range turns {
			out.turns++
			if turn.Content != "" {
				out.texts = append(out.texts, turn.Content)
			}
		}
	}
	switch rpc {
	case "unary":
		r, e := f.client.ResumeConversation(ctx, &proto.ResumeConversationRequest{ConversationId: id})
		add(r, r.GetTurns())
		return out, e
	case "stream":
		stream, e := f.client.StreamResumeConversation(ctx, &proto.ResumeConversationRequest{ConversationId: id})
		for e == nil {
			var r *proto.ResumeConversationChunk
			if r, e = stream.Recv(); e == nil {
				add(r, r.Turns)
			}
		}
		if errors.Is(e, io.EOF) {
			e = nil
		}
		return out, e
	case "pages":
		stream, e := f.client.StreamResumeConversationViewportFirst(ctx, &proto.ResumeConversationViewportFirstRequest{ConversationId: id, TailTurns: 4, OlderChunkTurns: 3})
		var pages [][]string
		kinds := map[proto.ResumeConversationViewportFirstEvent_Kind]int{}
		before := int32(-1)
		for e == nil {
			var r *proto.ResumeConversationViewportFirstEvent
			if r, e = stream.Recv(); e == nil {
				kinds[r.Kind]++
				outer := out.texts
				out.texts = nil
				add(r, r.Turns)
				pages, out.texts = append(pages, out.texts), outer
				if len(r.Turns) != 0 {
					if before >= 0 && r.StartIndex+int32(len(r.Turns)) != before {
						return out, fmt.Errorf("page at %d is not contiguous with %d", r.StartIndex, before)
					}
					before = r.StartIndex
				}
			}
		}
		for i := len(pages) - 1; i >= 0; i-- {
			out.texts = append(out.texts, pages[i]...)
		}
		if errors.Is(e, io.EOF) {
			e = nil
			if kinds[proto.ResumeConversationViewportFirstEvent_HYDRATION_COMPLETE] != 1 || kinds[proto.ResumeConversationViewportFirstEvent_BACKFILL_COMPLETE] != 1 {
				e = fmt.Errorf("incomplete viewport stream: %v", kinds)
			}
		}
		return out, e
	case "turns":
		r, e := f.client.GetConversationTurns(ctx, &proto.GetConversationTurnsRequest{ConversationId: id})
		out.wire = fmt.Sprint(r)
		for _, turn := range r.GetTurns() {
			out.turns++
			out.texts = append(out.texts, turn.Body)
		}
		return out, e
	}
	return out, fmt.Errorf("unknown rpc %s", rpc)
}

var historyRPCs = []string{"unary", "stream", "pages", "turns"}

func (f *toolCallAccessFixture) wantMessagesOnly(t *testing.T, name, id string, md metadata.MD) {
	t.Helper()
	for _, rpc := range historyRPCs {
		got, err := f.readHistory(rpc, id, md)
		if err != nil {
			t.Errorf("%s %s: %v", name, rpc, err)
			continue
		}
		// The fixture's own call "u1" is tool data too.
		for _, private := range []string{historySecret, "tool_use", "tool_result", "u1", "Bash", "output of", "latency_ms", "tokens_in", "content_json", "image/png"} {
			if strings.Contains(got.wire, private) {
				t.Errorf("%s %s: response contains %q", name, rpc, private)
			}
		}
		if strings.Join(got.texts, "|") != strings.Join(visibleMessages, "|") {
			t.Errorf("%s %s: messages %q", name, rpc, got.texts)
		}
	}
}

func (f *toolCallAccessFixture) wantFull(t *testing.T, name, id string, md metadata.MD) {
	t.Helper()
	for _, rpc := range historyRPCs {
		got, err := f.readHistory(rpc, id, md)
		if err != nil || !strings.Contains(got.wire, "output of "+id) || !strings.Contains(got.wire, "Bash") {
			t.Errorf("%s %s: owner lost tool detail: %d turns, %v", name, rpc, got.turns, err)
		}
	}
}

func (f *toolCallAccessFixture) wantRefused(t *testing.T, name, id string, md metadata.MD, want codes.Code) {
	t.Helper()
	for _, rpc := range historyRPCs {
		got, err := f.readHistory(rpc, id, md)
		if status.Code(err) != want || got.turns != 0 {
			t.Errorf("%s %s: %d turns, %v, want %v", name, rpc, got.turns, err, want)
		}
	}
}

func TestSavedHistoryReaderGetsMessagesWithoutToolData(t *testing.T) {
	f := newHistoryFixture(t)
	f.attach(t, "pane")
	f.wantMessagesOnly(t, "attached to another chat", "saved", f.binding("pane"))
	f.wantMessagesOnly(t, "viewer beside the owner", "parent", f.binding("viewer"))
	if f.s.coexistence.admission.ValidateTerminal(f.owner, "viewer") == nil {
		t.Error("reading enrolled a terminal")
	}
	if err := f.s.coexistence.admission.ValidateTerminal(f.owner, "pane"); err != nil {
		t.Errorf("reading disturbed the owner: %v", err)
	}
}

func TestSavedHistoryOwnerKeepsToolData(t *testing.T) {
	f := newHistoryFixture(t)
	f.attach(t, "pane")
	for _, id := range []string{"parent", "sub", "nested"} {
		f.wantFull(t, "owner", id, f.binding("pane"))
	}
}

func TestSavedHistoryRefusesUnverifiedCallers(t *testing.T) {
	f := newHistoryFixture(t)
	f.attach(t, "pane")
	f.wantRefused(t, "unbound", "parent", nil, codes.InvalidArgument)
	f.wantRefused(t, "another chat's sub-agent", "foreign", f.binding("pane"), codes.PermissionDenied)
	f.wantRefused(t, "unknown chat", "missing", f.binding("pane"), codes.NotFound)
	f.wantRefused(t, "viewer reading another chat", "saved", f.binding("viewer"), codes.PermissionDenied)
	for key, value := range map[string]string{
		agentclient.PinnedEpochMetadata: "stale-epoch", agentclient.PinnedHostMetadata: "other-host", agentclient.PinnedConversationMetadata: "saved",
	} {
		wrong := f.binding("pane")
		wrong.Set(key, value)
		f.wantRefused(t, key, "parent", wrong, codes.PermissionDenied)
	}
	duplicate := f.binding("pane")
	duplicate.Append(agentclient.PinnedConversationMetadata, "saved")
	f.wantRefused(t, "duplicate binding", "parent", duplicate, codes.InvalidArgument)
	takeover := f.binding("viewer")
	takeover.Set("cercano-takeover-terminal", "pane")
	f.wantRefused(t, "takeover on a read", "parent", takeover, codes.InvalidArgument)

	f.attach(t, "next", "cercano-takeover-terminal", "pane")
	f.wantRefused(t, "replaced terminal", "parent", f.binding("pane"), codes.PermissionDenied)
	f.wantFull(t, "new owner", "parent", f.binding("next"))
}

func TestSavedHistoryStopsWhenAccessEndsDuringTheRead(t *testing.T) {
	for _, rpc := range historyRPCs {
		t.Run(rpc, func(t *testing.T) {
			f := newHistoryFixture(t)
			f.attach(t, "pane")
			reads := 0
			store := toolCallHookStore{f.s.persistSvc.Store(), func() {
				if reads++; reads == 1 {
					if _, err := f.s.coexistence.admission.TakeoverTerminal(f.owner, "next", "pane"); err != nil {
						t.Errorf("takeover: %v", err)
					}
				}
			}}
			f.s.persistSvc = toolCallReadHook{f.s.persistSvc, historyHookStore{store}}
			got, err := f.readHistory(rpc, "saved", f.binding("pane"))
			if status.Code(err) != codes.PermissionDenied || got.turns != 0 || reads == 0 {
				t.Errorf("%d turns after losing access (%d reads): %v", got.turns, reads, err)
			}
		})
	}
}

type historyHookStore struct{ toolCallHookStore }

func (h historyHookStore) GetTailTurns(ctx context.Context, id string, n int) ([]conversation.Turn, int, int, error) {
	turns, start, total, err := h.Store.GetTailTurns(ctx, id, n)
	h.after()
	return turns, start, total, err
}

func TestSavedHistoryDerivedDataIsForTheOwner(t *testing.T) {
	f := newHistoryFixture(t)
	f.attach(t, "pane")
	st := f.s.persistSvc.Store()
	summary := `{"goal":"SECRET"}`
	for _, id := range []string{"parent", "saved"} {
		ctx := conversation.WithOwnership(t.Context(), f.s.coexistence.owners[id])
		if err := st.SaveCompaction(ctx, conversation.Compaction{ConversationID: id, ConsolidatedJSON: summary, FrozenThrough: 1}); err != nil {
			t.Fatal(err)
		}
	}
	for _, c := range []struct {
		terminal, id string
		owner        bool
	}{{"pane", "parent", true}, {"pane", "saved", false}, {"viewer", "parent", false}} {
		ctx := metadata.NewOutgoingContext(f.ctx, f.binding(c.terminal))
		state, err := f.client.GetCompactionState(ctx, &proto.GetCompactionStateRequest{ConversationId: c.id})
		if err != nil || strings.Contains(state.GetConsolidatedSummary(), historySecret) != c.owner || state.GetFrozenThrough() != 1 {
			t.Errorf("%+v compaction: %v, %v", c, state, err)
		}
		want := codes.OK
		if !c.owner {
			want = codes.PermissionDenied
		}
		if out, err := f.client.ExportContext(ctx, &proto.ExportContextRequest{ConversationId: c.id}); status.Code(err) != want || strings.Contains(out.GetJson(), historySecret) != c.owner {
			t.Errorf("%+v export: %v", c, err)
		}
		if c.owner {
			continue
		}
		if _, err := f.client.ProposeContextEdit(ctx, &proto.ProposeContextEditRequest{ConversationId: c.id, Instruction: "x"}); status.Code(err) != want {
			t.Errorf("%+v propose: %v", c, err)
		}
		stream, err := f.client.ExportTrajectory(ctx, &proto.ExportTrajectoryRequest{ConversationId: c.id, OutPath: t.TempDir() + "/out"})
		if err == nil {
			_, err = stream.Recv()
		}
		if status.Code(err) != want {
			t.Errorf("%+v trajectory: %v", c, err)
		}
	}
}
