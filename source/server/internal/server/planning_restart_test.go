package server

import (
	"context"
	"encoding/json"
	"errors"
	"net"
	"os"
	"os/exec"
	"path/filepath"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/llm"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc/peer"
)

// A saved chat left in planning mode is still fenced after the agent restarts.
func TestPlanningModeSurvivesRestart(t *testing.T) {
	path := filepath.Join(t.TempDir(), "conversations.db")
	ctx := t.Context()
	before, store := newServerWithStore(t, path)
	if err := store.EnsureConversation(ctx, "chat", "", "test-model"); err != nil {
		t.Fatal(err)
	}
	if err := store.Append(ctx, conversation.Turn{ConversationID: "chat", Role: "user", Content: "go"}); err != nil {
		t.Fatal(err)
	}
	if res, err := before.SetSessionProfile(ctx, &proto.SetSessionProfileRequest{ConversationId: "chat", Name: "plan"}); err != nil || !res.GetOk() {
		t.Fatalf("enter planning: %v %v", res, err)
	}
	if err := store.Close(); err != nil {
		t.Fatal(err)
	}

	after, _ := newServerWithStore(t, path)
	listed, err := after.ListConversations(ctx, &proto.ListConversationsRequest{})
	if err != nil || len(listed.GetConversations()) != 1 {
		t.Fatalf("list: %v %v", listed, err)
	}
	if got := listed.GetConversations()[0].GetSessionProfile(); got != "plan" {
		t.Errorf("listed profile = %q, want plan", got)
	}
	got, err := after.GetSessionProfile(ctx, &proto.GetSessionProfileRequest{ConversationId: "chat"})
	if err != nil || got.GetActive() != "plan" {
		t.Errorf("active profile = %q %v, want plan", got.GetActive(), err)
	}
	if p := after.runnerDeps().Profiles("chat"); p.Name != "plan" || !p.Restricts() {
		t.Errorf("runner profile = %+v, want the planning fence", p)
	}
}

// Every way out of planning is saved, and a restart then falls back to whatever
// run state the ledger holds.
func TestLeavingPlanningSurvivesRestart(t *testing.T) {
	for _, tc := range []struct{ name, run, leave, want string }{
		{"exit", "", "default", "default"},
		{"exit with finished run", "completed", "default", "default"},
		{"exit with unfinished run", "running", "default", "autonomous"},
		{"replaced by autonomous", "running", "autonomous", "autonomous"},
		{"still planning over unfinished run", "running", "", "plan"},
	} {
		t.Run(tc.name, func(t *testing.T) {
			path := filepath.Join(t.TempDir(), "conversations.db")
			ctx := t.Context()
			before, store := newServerWithStore(t, path)
			if tc.run != "" {
				createAutonomyRun(t, store, "chat", tc.run)
			}
			for _, name := range []string{"plan", tc.leave} {
				if name == "" {
					continue
				}
				if err := before.setSessionProfile("chat", name); err != nil {
					t.Fatal(err)
				}
			}
			if err := store.Close(); err != nil {
				t.Fatal(err)
			}
			after, st := newServerWithStore(t, path)
			got, err := after.GetSessionProfile(ctx, &proto.GetSessionProfileRequest{ConversationId: "chat"})
			if err != nil || got.GetActive() != tc.want {
				t.Fatalf("active = %q %v, want %q", got.GetActive(), err, tc.want)
			}
			if tc.run != "" {
				if run, err := st.GetLatestAutonomyRun(ctx, "chat"); err != nil || run.State != tc.run {
					t.Fatalf("restore changed the run: %+v %v", run, err)
				}
			}
		})
	}
}

// If the mode cannot be saved or read, nothing pretends otherwise: a change is
// refused with the live mode kept, and a turn does not start without its fence.
func TestPlanningStoreFailureFailsClosed(t *testing.T) {
	srv, store := newServerWithStore(t)
	if err := srv.setSessionProfile("chat", "plan"); err != nil {
		t.Fatal(err)
	}
	if err := store.Close(); err != nil {
		t.Fatal(err)
	}
	if res, err := srv.SetSessionProfile(t.Context(), &proto.SetSessionProfileRequest{ConversationId: "chat", Name: "default"}); err != nil || res.GetOk() {
		t.Fatalf("unsaved exit accepted: %v %v", res, err)
	}
	if got := srv.profileBroker.ActiveName("chat"); got != "plan" {
		t.Fatalf("failed exit left %q live", got)
	}
	provider := &scriptedProvider{scripts: [][]llm.Block{say("unfenced")}}
	srv.SetCloudLLMProvider(provider)
	err := srv.streamProcessRequestWithToolLoop(&proto.ProcessRequestRequest{ConversationId: "other", Input: "go"}, &fakeStream{ctx: t.Context()})
	if err == nil || provider.calls != 0 {
		t.Fatalf("turn ran with an unknown mode: %v, calls %d", err, provider.calls)
	}
}

const planningHostEnv = "CERCANO_PLANNING_RESTART_HOST"

// TestPlanningRestartHostProcess is the first host of the test below, which kills it.
func TestPlanningRestartHostProcess(t *testing.T) {
	dir := os.Getenv(planningHostEnv)
	if dir == "" {
		t.Skip("child process of TestPlanningSurvivesHostProcessKill")
	}
	restartFixtureEnv(t, dir)
	provider := &countingProvider{twoChatProvider: &twoChatProvider{parent: [][]llm.Block{toolCall("approve", "request_plan_approval", planArgs)}}}
	s := startRestartHost(t, dir, "host-A", nil, provider, filepath.Join(dir, "tool-ran"))
	owner, err := s.Retain(t.Context(), "parent")
	if err != nil {
		t.Fatal(err)
	}
	bound := foregroundBinding(t.Context(), owner)
	if res, err := s.SetSessionProfile(bound, &proto.SetSessionProfileRequest{ConversationId: "parent", Name: "plan"}); err != nil || !res.GetOk() {
		t.Fatalf("enter planning: %v %v", res, err)
	}
	f := &ownedNewChatFixture{newChatFixture: &newChatFixture{t: t, srv: s, store: s.GenerationStore(), dir: dir, done: make(chan error, 1)}, ctx: bound, owner: owner}
	f.sendOwned("plan it")
	f.until("approval gate", func() bool { return len(s.pendingPrompts.snapshot("parent")) == 1 })
	b, _ := json.Marshal(owner)
	if err := os.WriteFile(filepath.Join(dir, "state.tmp"), b, 0o600); err != nil {
		t.Fatal(err)
	}
	if err := os.Rename(filepath.Join(dir, "state.tmp"), filepath.Join(dir, "state.json")); err != nil {
		t.Fatal(err)
	}
	select {} // killed by the parent test
}

// A chat-bound host is killed while planning, with a plan approval waiting. The
// next process restores the fence, but neither the prompt nor any approval.
func TestPlanningSurvivesHostProcessKill(t *testing.T) {
	dir, err := filepath.EvalSymlinks(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	if err := os.Chmod(dir, 0o700); err != nil {
		t.Fatal(err)
	}
	restartFixtureEnv(t, dir)
	if err := conversation.PrepareCoexistence(t.Context(), filepath.Join(dir, "conversations.db")); err != nil {
		t.Fatal(err)
	}
	cmd := exec.Command(os.Args[0], "-test.run=^TestPlanningRestartHostProcess$", "-test.timeout=60s")
	cmd.Env = append(os.Environ(), planningHostEnv+"="+dir)
	logPath := filepath.Join(dir, "host-A.log")
	log, err := os.Create(logPath)
	if err != nil {
		t.Fatal(err)
	}
	defer log.Close()
	cmd.Stdout, cmd.Stderr = log, log
	if err := cmd.Start(); err != nil {
		t.Fatal(err)
	}
	dead := false
	kill := func() {
		if !dead {
			dead = true
			_ = cmd.Process.Kill()
			_ = cmd.Wait()
		}
	}
	defer kill()
	var old broker.Owner
	for deadline := time.Now().Add(45 * time.Second); ; time.Sleep(20 * time.Millisecond) {
		if b, err := os.ReadFile(filepath.Join(dir, "state.json")); err == nil {
			if err := json.Unmarshal(b, &old); err != nil {
				t.Fatal(err)
			}
			break
		}
		if time.Now().After(deadline) {
			kill()
			out, _ := os.ReadFile(logPath)
			t.Fatalf("first host never reached the gate\n%s", out)
		}
	}
	kill()

	guard := func(_ context.Context, host string) (func(), error) {
		if host != old.Host || !dead {
			return nil, errors.New("source host not proven absent")
		}
		return func() {}, nil
	}
	marker := filepath.Join(dir, "tool-ran")
	provider := &countingProvider{twoChatProvider: &twoChatProvider{parent: [][]llm.Block{
		toolCall("fenced", "folder_work", `{}`), say("still planning"),
		toolCall("gated", "folder_work", `{}`), say("done"),
	}}}
	s := startRestartHost(t, dir, "host-B", guard, provider, marker)
	ctx := t.Context()
	listed := func(want string) {
		t.Helper()
		l, err := s.ListConversations(ctx, &proto.ListConversationsRequest{})
		if err != nil || len(l.GetConversations()) != 1 || l.GetConversations()[0].GetSessionProfile() != want {
			t.Fatalf("list = %v %v, want profile %q", l, err, want)
		}
	}
	listed("plan") // before anyone reopens the chat

	loop := peer.NewContext(ctx, &peer.Peer{Addr: &net.TCPAddr{IP: net.IPv4(127, 0, 0, 1), Port: 1}})
	target := s.coexistence.controlIdentity()
	insp, err := s.LifecycleRecover(loop, &proto.LifecycleRecoverRequest{Target: target, Conversation: "parent"})
	if err != nil {
		t.Fatal(err)
	}
	got, err := s.LifecycleRecover(loop, &proto.LifecycleRecoverRequest{Target: target, Conversation: "parent", ExpectedOwner: insp.Owner, Confirm: true})
	if err != nil || !got.GetReady() {
		t.Fatalf("recover: %v %v", got, err)
	}
	owner := broker.Owner{Conversation: "parent", Host: got.Owner.Host, Epoch: got.Owner.Epoch}
	bound := foregroundBinding(ctx, owner)
	if n := len(s.pendingPrompts.snapshot("parent")); n != 0 || provider.parentCalls.Load() != 0 {
		t.Fatalf("restart replayed %d prompts, %d model calls", n, provider.parentCalls.Load())
	}

	// No GetSessionProfile first: the turn itself must restore the fence.
	f := &ownedNewChatFixture{newChatFixture: &newChatFixture{t: t, srv: s, store: s.GenerationStore(), dir: dir, done: make(chan error, 1)}, ctx: bound, owner: owner}
	f.sendOwned("continue")
	f.finishParent()
	if _, err := os.Stat(marker); !os.IsNotExist(err) {
		t.Fatalf("fenced tool ran: %v", err)
	}
	for _, m := range f.stream.snapshot() {
		if m.GetPermissionRequired() != nil {
			t.Fatal("fenced tool reached the permission gate")
		}
	}
	if got := s.profileBroker.ActiveName("parent"); got != "plan" {
		t.Fatalf("active = %q after the turn, want plan", got)
	}

	// A host that does not own the chat cannot change its saved mode.
	if res, err := s.SetSessionProfile(foregroundBinding(ctx, old), &proto.SetSessionProfileRequest{ConversationId: "parent", Name: "default"}); err == nil && res.GetOk() {
		t.Fatal("stale owner left planning")
	}
	if err := s.setSessionProfile("elsewhere", "plan"); !errors.Is(err, broker.ErrAdmissionStale) {
		t.Fatalf("unowned chat changed: %v", err)
	}

	// Leaving planning lifts only the fence. The tool still needs approval.
	if res, err := s.SetSessionProfile(bound, &proto.SetSessionProfileRequest{ConversationId: "parent", Name: agent.DefaultProfileName}); err != nil || !res.GetOk() {
		t.Fatalf("leave planning: %v %v", res, err)
	}
	listed("")
	if saved, err := s.planningStore().Planning(ctx, "parent"); err != nil || saved {
		t.Fatalf("exit not saved: %v %v", saved, err)
	}
	f.sendOwned("now do it")
	f.until("permission gate", func() bool { return len(s.pendingPrompts.snapshot("parent")) == 1 })
	if _, err := os.Stat(marker); !os.IsNotExist(err) {
		t.Fatalf("tool ran without approval: %v", err)
	}
	if err := f.decide(bound, "parent", "gated"); err != nil {
		t.Fatal(err)
	}
	f.finishParent()
	if _, err := os.Stat(marker); err != nil {
		t.Fatalf("approved tool did not run: %v", err)
	}
}
