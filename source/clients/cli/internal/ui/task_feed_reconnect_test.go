package ui

import (
	"context"
	"net"
	"strings"
	"testing"
	"time"

	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/proto"

	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"

	tea "charm.land/bubbletea/v2"
)

func feedTestModel(t *testing.T) (Model, context.CancelFunc) {
	t.Helper()
	m := New(nil, false)
	m.convID = "owner"
	m.ensureTaskSubscription()
	ctx, cancel := context.WithCancel(t.Context())
	t.Cleanup(cancel)
	m.taskSubscriptionContext = ctx
	m.taskSubscriptionCancel = cancel
	// A subscription without an agent still has a client identity: the retry
	// scheduler fences on it, and every fenced retry path in this file returns
	// before dialing, so a zero-value client is enough to model a bound feed.
	m.taskSubscriptionClient = &agentclient.Client{}
	return m, cancel
}

func deliverFeedTask(m *Model, taskID, child, st string) {
	m.applyTaskSubscription(taskSubscriptionMsg{parent: m.convID, generation: m.taskSubscriptionGeneration, update: agentclient.TaskUpdate{Event: &proto.TaskSubscriptionEvent{Payload: &proto.TaskSubscriptionEvent_Task{Task: &proto.TaskLifecycleSnapshot{TaskId: taskID, ChildId: child, Status: st, Task: "work"}}}}})
}

func feedNoticeCount(m Model, substr string) int {
	n := 0
	for _, e := range m.mainChat().entries {
		if strings.Contains(e.Content, substr) {
			n++
		}
	}
	return n
}

// When the task progress feed is lost, the UI must stop claiming verified
// activity (no working-agent spinners), surface a notice without deleting any
// history, and schedule exactly one bounded backoff reconnect — never a retry
// storm, and none at all for permanent errors such as oversize updates.
func TestTaskFeedLossStopsVerifiedActivityAndBoundsRetries(t *testing.T) {
	m, cancel := feedTestModel(t)
	deliverFeedTask(&m, "task-child", "child", "running")
	if !m.hasWorkingAgentTabs() {
		t.Fatal("precondition: live child must claim working-agent activity")
	}

	// Retryable transport loss: one scheduled reconnect, activity claims cleared.
	cmd := m.applyTaskSubscription(taskSubscriptionMsg{parent: m.convID, generation: m.taskSubscriptionGeneration, update: agentclient.TaskUpdate{Err: status.Error(codes.Unavailable, "transport is closing")}})
	if cmd == nil {
		t.Fatal("retryable feed loss must schedule a bounded reconnect")
	}
	if !m.taskFeedLost {
		t.Fatal("feed loss not recorded")
	}
	if m.hasWorkingAgentTabs() {
		t.Fatal("feed loss must stop claiming verified activity")
	}
	for _, item := range m.chatTabItems() {
		if strings.ContainsRune(item.Label, workingAgentFrames[m.workingAgentFrame]) {
			t.Fatalf("tab label %q still animates a working agent while the feed is lost", item.Label)
		}
	}
	if n := feedNoticeCount(m, "task progress feed lost"); n != 1 {
		t.Fatalf("feed-loss notice count = %d, want 1", n)
	}
	if tab := m.chatTabs.tabs["child"]; tab == nil || tab.done {
		t.Fatal("feed loss must not kill live child tabs (no history deletion)")
	}

	// Permanent oversize failure: no automatic retry.
	m2, cancel2 := feedTestModel(t)
	defer cancel2()
	deliverFeedTask(&m2, "task-child", "child", "running")
	oversize := status.Error(codes.ResourceExhausted, "grpc: received message larger than max (11534336 vs. 4194304)")
	if cmd := m2.applyTaskSubscription(taskSubscriptionMsg{parent: m2.convID, generation: m2.taskSubscriptionGeneration, update: agentclient.TaskUpdate{Err: oversize}}); cmd != nil {
		t.Fatal("permanent oversize error must not auto-retry (retry storm)")
	}
	if n := feedNoticeCount(m2, "task progress feed lost"); n != 1 {
		t.Fatalf("oversize notice count = %d, want 1", n)
	}

	// Backoff grows with attempts and is capped.
	prev := time.Duration(0)
	for attempt := 1; attempt <= taskFeedRetryLimit; attempt++ {
		d := taskFeedRetryDelay(attempt)
		if d <= prev {
			t.Fatalf("retry delay at attempt %d = %v, must exceed %v", attempt, d, prev)
		}
		if d > taskFeedRetryMaxDelay {
			t.Fatalf("retry delay %v exceeds cap %v", d, taskFeedRetryMaxDelay)
		}
		prev = d
	}
	if taskFeedRetryDelay(taskFeedRetryLimit+1) != taskFeedRetryDelay(taskFeedRetryLimit) {
		t.Fatal("retry delay must cap at the limit")
	}

	// Exhausted budget: no further reconnects after the bounded attempts.
	m3, cancel3 := feedTestModel(t)
	defer cancel3()
	deliverFeedTask(&m3, "task-child", "child", "running")
	m3.taskFeedRetries = taskFeedRetryLimit
	if cmd := m3.applyTaskSubscription(taskSubscriptionMsg{parent: m3.convID, generation: m3.taskSubscriptionGeneration, update: agentclient.TaskUpdate{Err: status.Error(codes.Unavailable, "transport is closing")}}); cmd != nil {
		t.Fatal("retry budget exhausted; no further reconnects may be scheduled")
	}

	// A successful delivery resets the feed and the retry budget.
	m4, cancel4 := feedTestModel(t)
	defer cancel4()
	m4.taskFeedLost = true
	m4.taskFeedRetries = taskFeedRetryLimit
	deliverFeedTask(&m4, "task-child", "child", "running")
	if m4.taskFeedLost || m4.taskFeedRetries != 0 {
		t.Fatalf("successful delivery must restore the feed: lost=%v retries=%d", m4.taskFeedLost, m4.taskFeedRetries)
	}

	// Fences: stale generations and a declined takeover must not resubscribe.
	cancel()
	if cmd := m.applyTaskFeedRetry(taskFeedRetryMsg{parent: m.convID, generation: m.taskSubscriptionGeneration, attempt: 1}); cmd != nil {
		t.Fatal("canceled context must not resubscribe")
	}
	m5, cancel5 := feedTestModel(t)
	defer cancel5()
	m5.taskFeedLost = true
	if cmd := m5.applyTaskFeedRetry(taskFeedRetryMsg{parent: m5.convID, generation: m5.taskSubscriptionGeneration + 99, attempt: 1}); cmd != nil {
		t.Fatal("stale generation must be fenced from resubscribing")
	}
	if cmd := m5.applyTaskFeedRetry(taskFeedRetryMsg{parent: "other", generation: m5.taskSubscriptionGeneration, attempt: 1}); cmd != nil {
		t.Fatal("foreign parent must be fenced from resubscribing")
	}
	m5.taskAttachmentDeclined = true
	if cmd := m5.scheduleTaskFeedRetry(); cmd != nil {
		t.Fatal("declined takeover must not schedule feed retries")
	}
	m5.taskAttachmentDeclined = false
	m5.taskFeedLost = false
	if cmd := m5.applyTaskFeedRetry(taskFeedRetryMsg{parent: m5.convID, generation: m5.taskSubscriptionGeneration, attempt: 1}); cmd != nil {
		t.Fatal("already-recovered feed must not resubscribe (no retry storm)")
	}
}

// Two children fail while the feed is down; on reconnect the authoritative
// snapshot replay must preserve the active failed tab for post-mortem, retire
// the background failure, open no tab for a child that failed unseen, and
// restore feed health without duplicating notices.
func TestTaskFeedReconnectRecoversAfterChildrenFailDuringDisconnect(t *testing.T) {
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	server := grpc.NewServer()
	fixture := &taskFeedReconnectServer{dismissed: make(chan string, 8), subscribes: make(chan int, 8)}
	proto.RegisterAgentServer(server, fixture)
	go server.Serve(listener)
	t.Cleanup(server.Stop)
	ctx, cancel := context.WithTimeout(t.Context(), 10*time.Second)
	defer cancel()
	client, err := agentclient.DialExisting(ctx, listener.Addr().String())
	if err != nil {
		t.Fatal(err)
	}
	defer client.Close()

	m := New(nil, false)
	m = send(t, m, tea.WindowSizeMsg{Width: 80, Height: 24})
	m.agent = client
	m.convID = "owner"
	m.ensureTaskSubscription()

	// Two live children with durable progress before the feed drops.
	for _, c := range []struct{ id, taskID string }{{"alpha", "task-alpha"}, {"beta", "task-beta"}} {
		m.applyTaskSubscription(taskSubscriptionMsg{parent: m.convID, generation: m.taskSubscriptionGeneration, update: agentclient.TaskUpdate{Event: &proto.TaskSubscriptionEvent{Payload: &proto.TaskSubscriptionEvent_Task{Task: &proto.TaskLifecycleSnapshot{TaskId: c.taskID, ChildId: c.id, Status: "running", Task: "work"}}}}})
	}
	m.applyTaskSubscription(taskSubscriptionMsg{parent: m.convID, generation: m.taskSubscriptionGeneration, update: agentclient.TaskUpdate{Event: &proto.TaskSubscriptionEvent{Payload: &proto.TaskSubscriptionEvent_Progress{Progress: &proto.TaskProgressRecord{TaskId: "task-alpha", ChildId: "alpha", Sequence: 1, Kind: "assistant", PayloadJson: `{"content":"alpha is mid-flight"}`}}}}})
	m.chatTabs.active = "alpha"
	baseline := len(m.chatTabs.tabs["alpha"].view.Entries())

	// Feed loss: notice, no working-agent claim, one bounded retry.
	retry := m.applyTaskSubscription(taskSubscriptionMsg{parent: m.convID, generation: m.taskSubscriptionGeneration, update: agentclient.TaskUpdate{Err: status.Error(codes.Unavailable, "connection reset by peer")}})
	if retry == nil {
		t.Fatal("feed loss must schedule a bounded reconnect")
	}
	if m.hasWorkingAgentTabs() {
		t.Fatal("feed loss must stop claiming verified activity")
	}

	// Retry fires while both children fail server-side: alpha (watched),
	// beta (background), and gamma (never seen by this client).
	origDelay := taskFeedRetryBaseDelay
	taskFeedRetryBaseDelay = time.Millisecond
	t.Cleanup(func() { taskFeedRetryBaseDelay = origDelay })
	resub := m.applyTaskFeedRetry(taskFeedRetryMsg{parent: m.convID, generation: m.taskSubscriptionGeneration, attempt: 1})
	if resub == nil {
		t.Fatal("retry tick must resubscribe the task feed")
	}

	pending := []tea.Cmd{resub}
	applied := 0
	for len(pending) > 0 && applied < 12 {
		c := pending[0]
		pending = pending[1:]
		msg := c()
		if msg == nil {
			continue
		}
		sub, ok := msg.(taskSubscriptionMsg)
		if !ok {
			continue
		}
		pending = append(pending, m.applyTaskSubscription(sub), sub.next)
		applied++
		if sub.update.Event != nil && sub.update.Event.GetSnapshotComplete() {
			break
		}
	}

	// Feed restored; retry budget reset; no second subscription storm.
	if m.taskFeedLost || m.taskFeedRetries != 0 {
		t.Fatalf("feed not restored after reconnect: lost=%v retries=%d", m.taskFeedLost, m.taskFeedRetries)
	}
	if cmd := m.applyTaskFeedRetry(taskFeedRetryMsg{parent: m.convID, generation: m.taskSubscriptionGeneration, attempt: 1}); cmd != nil {
		t.Fatal("recovered feed must not resubscribe again")
	}

	// Watched failure alpha: preserved for post-mortem with its transcript.
	alpha := m.chatTabs.tabs["alpha"]
	if alpha == nil || !alpha.postMortem || !alpha.done || !alpha.errored {
		t.Fatalf("active failed child not preserved for post-mortem: %+v", alpha)
	}
	if got := len(alpha.view.Entries()); got < baseline {
		t.Fatalf("post-mortem transcript shrank: %d < %d (history must not be deleted)", got, baseline)
	}
	if n := feedNoticeCount(m, "boom alpha"); n > 1 {
		t.Fatalf("alpha failure reported %d times after replay dedupe, want <= 1", n)
	}

	// Background failure beta: retired, not resurrected by replay.
	if tab := m.chatTabs.tabs["beta"]; tab != nil {
		t.Fatal("background failed child must be retired after reconnect")
	}
	select {
	case id := <-fixture.dismissed:
		if id != "beta" {
			t.Fatalf("dismissed %q, want beta", id)
		}
	case <-time.After(2 * time.Second):
		t.Fatal("background failed child was not durably dismissed")
	}
	select {
	case id := <-fixture.dismissed:
		t.Fatalf("unexpected extra dismissal %q", id)
	default:
	}

	// Gamma failed while never seen: no tab, no dismissal, no closed-set fence.
	if tab := m.chatTabs.tabs["gamma"]; tab != nil {
		t.Fatal("orphan terminal tab opened for child that failed during disconnect")
	}
	if _, closed := m.chatTabs.closed["gamma"]; closed {
		t.Fatal("unseen failure must not be fenced as an explicit dismissal")
	}

	// Delta is genuinely live: a fresh tab is legitimate.
	delta := m.chatTabs.tabs["delta"]
	if delta == nil || delta.done || delta.taskStatus != "running" {
		t.Fatalf("live child replayed after reconnect must open a real tab: %+v", delta)
	}
	if n := feedNoticeCount(m, "task progress feed lost"); n != 1 {
		t.Fatalf("feed-loss notice count = %d, want 1", n)
	}
}

type taskFeedReconnectServer struct {
	proto.UnimplementedAgentServer
	dismissed  chan string
	subscribes chan int
}

func (*taskFeedReconnectServer) GetCredentialPolicy(context.Context, *proto.GetCredentialPolicyRequest) (*proto.GetCredentialPolicyResponse, error) {
	return &proto.GetCredentialPolicyResponse{CredentialsDisabled: true}, nil
}

func (s *taskFeedReconnectServer) ListSubAgents(context.Context, *proto.ListSubAgentsRequest) (*proto.ListSubAgentsResponse, error) {
	return &proto.ListSubAgentsResponse{}, nil
}

func (s *taskFeedReconnectServer) ResumeConversation(context.Context, *proto.ResumeConversationRequest) (*proto.ResumeConversationResponse, error) {
	return &proto.ResumeConversationResponse{}, nil
}

func (s *taskFeedReconnectServer) DismissSubAgent(ctx context.Context, req *proto.DismissSubAgentRequest) (*proto.DismissSubAgentResponse, error) {
	select {
	case s.dismissed <- req.GetConversationId():
	case <-ctx.Done():
	}
	return &proto.DismissSubAgentResponse{}, nil
}

func (s *taskFeedReconnectServer) SubscribeTasks(req *proto.SubscribeTasksRequest, stream proto.Agent_SubscribeTasksServer) error {
	select {
	case s.subscribes <- len(req.GetCursors()):
	default:
	}
	replay := []*proto.TaskSubscriptionEvent{
		{Payload: &proto.TaskSubscriptionEvent_Task{Task: &proto.TaskLifecycleSnapshot{TaskId: "task-alpha", ChildId: "alpha", ParentId: "owner", Status: "failed", Task: "work", Error: "boom alpha"}}},
		{Payload: &proto.TaskSubscriptionEvent_Task{Task: &proto.TaskLifecycleSnapshot{TaskId: "task-beta", ChildId: "beta", ParentId: "owner", Status: "failed", Task: "work", Error: "boom beta"}}},
		{Payload: &proto.TaskSubscriptionEvent_Task{Task: &proto.TaskLifecycleSnapshot{TaskId: "task-gamma", ChildId: "gamma", ParentId: "owner", Status: "failed", Task: "work", Error: "boom gamma"}}},
		{Payload: &proto.TaskSubscriptionEvent_Task{Task: &proto.TaskLifecycleSnapshot{TaskId: "task-delta", ChildId: "delta", ParentId: "owner", Status: "running", Task: "work"}}},
		{Payload: &proto.TaskSubscriptionEvent_SnapshotComplete{SnapshotComplete: true}},
	}
	for _, ev := range replay {
		if err := stream.Send(ev); err != nil {
			return err
		}
	}
	<-stream.Context().Done()
	return nil
}
