package ui

import (
	"os"
	"slices"
	"strings"
	"testing"
	"time"

	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/proto"
	tea "charm.land/bubbletea/v2"
	"github.com/charmbracelet/x/ansi"
)

func inputRequestTestModel(t *testing.T) Model {
	t.Helper()
	m := New(nil, false).SeedAssistantMarkdown("Ready.")
	m.convID = "main"
	return send(t, m, tea.WindowSizeMsg{Width: 80, Height: 24})
}

func inputRequestUpdate(m Model, state *proto.InputRequestState) conversationAttachmentMsg {
	return conversationAttachmentMsg{parent: m.convID, generation: m.taskSubscriptionGeneration, update: agentclient.ConversationUpdate{InputRequests: state}}
}

func TestInputRequestAttachmentLifecycle(t *testing.T) {
	m := inputRequestTestModel(t)
	m.ensureSubAgentTab("child", "", "tests", nil)
	m.switchChatTab("child")
	a := &proto.InputRequest{Id: "a", Source: "tests", Question: "Which release?"}
	b := &proto.InputRequest{Id: "b", Source: "review", Question: "Which release?"}
	deliver := func(snapshot bool, closed string, requests ...*proto.InputRequest) {
		m = send(t, m, inputRequestUpdate(m, &proto.InputRequestState{ConversationId: "main", Snapshot: snapshot, Opened: requests, ClosedId: closed}))
	}
	deliver(false, "", a)
	if len(m.openInputRequests) != 0 {
		t.Fatal("accepted delta before snapshot")
	}
	m.mainChat().AppendEntry(&Entry{Role: RoleAssistant, Content: "Input requested from tests: Which release?"})
	if len(m.openInputRequests) != 0 || m.pulseMainTab() {
		t.Fatal("ordinary transcript text created an input request")
	}
	m.mainChat().Apply(chatAssistantDeltaMsg{token: "Still running"})
	stream := m.mainChat().streamingTextEntry()
	deliver(true, "", a)
	deliver(false, "", a, b)
	m.mainChat().Apply(chatAssistantDeltaMsg{token: " tests"})
	if stream == nil || m.mainChat().streamingTextEntry() != stream || stream.Content != "Still running tests" {
		t.Fatal("input request split the live assistant message")
	}
	deliver(true, "", a, b)
	if m.chatTabs.active != "child" || len(m.openInputRequests) != 2 || m.pendingConfirm != nil {
		t.Fatal("requests changed focus, request count, or approval state")
	}
	notices := m.openInputRequestNotices()
	if len(notices) != 2 || notices[0].Content != "Input requested from tests: Which release?" || notices[1].Content != "Input requested from review: Which release?" {
		t.Fatalf("main notices missing source or duplicated: %+v", notices)
	}
	for _, e := range m.activeChat().Entries() {
		if e.inputRequestID != "" {
			t.Fatal("notice leaked to child transcript")
		}
	}
	m = send(t, m, inputRequestUpdate(m, &proto.InputRequestState{ConversationId: "foreign", Snapshot: true}))
	if len(m.openInputRequests) != 2 {
		t.Fatal("foreign snapshot changed state")
	}
	deliver(false, "a")
	if len(m.openInputRequests) != 1 || !m.openInputRequests["b"] {
		t.Fatal("close did not remove only its ID")
	}
	deliver(true, "", a)
	if len(m.openInputRequests) != 1 || !m.openInputRequests["a"] {
		t.Fatal("fresh snapshot did not replace open IDs")
	}
	m = send(t, m, resumeViewportStreamMsg{gen: m.resumeGen, event: agentclient.ResumeViewportEvent{Kind: agentclient.ResumeViewportEventTail}})
	if notices := m.openInputRequestNotices(); len(notices) != 1 || notices[0].inputRequestID != "a" {
		t.Fatal("hydration lost an open notice")
	}
	old := inputRequestUpdate(m, &proto.InputRequestState{ConversationId: "main", Snapshot: true, Opened: []*proto.InputRequest{a, b}})
	m.convID = "other"
	m.ensureTaskSubscription()
	for _, e := range m.mainChat().Entries() {
		if e.inputRequestID != "" {
			t.Fatal("notice carried across conversation switch")
		}
	}
	m.convID = "main"
	m.ensureTaskSubscription()
	m = send(t, m, old)
	if len(m.openInputRequests) != 0 || m.inputRequestSnapshot {
		t.Fatal("conversation switch retained state or accepted old generation")
	}
}

func TestInputRequestPulseControlledTicks(t *testing.T) {
	m := inputRequestTestModel(t)
	m.ensureSubAgentTab("waiting", "", "waiting", nil)
	m.ensureSubAgentTab("worker", "", "worker", nil)
	m.chatTabs.tabs[mainChatTabID].errored = true
	m.chatTabs.tabs["waiting"].done = true
	m.switchChatTab("waiting")
	baseline := m.chatTabItems()
	a := &proto.InputRequest{Id: "a", Source: "waiting", Question: "Ship?"}
	b := &proto.InputRequest{Id: "b", Question: "When?"}
	m = send(t, m, inputRequestUpdate(m, &proto.InputRequestState{ConversationId: "main", Snapshot: true, Opened: []*proto.InputRequest{a, b}}))
	if !m.animTickActive || m.chatTabs.active != "waiting" {
		t.Fatal("pulse did not start in background without stealing focus")
	}
	m = send(t, m, progressAnimTickMsg(time.Unix(0, 0)))
	low := m.chatTabItems()
	m = send(t, m, progressAnimTickMsg(time.Unix(0, int64(1200*time.Millisecond))))
	high := m.chatTabItems()
	if low[0].InactiveStyle == nil || high[0].InactiveStyle == nil || low[0].InactiveStyle.GetBackground() == high[0].InactiveStyle.GetBackground() {
		t.Fatal("the main tab background did not animate")
	}
	if got := high[0].InactiveStyle.Render(" " + high[0].Label + " "); !strings.Contains(m.renderChatTabStrip(), got) || ansi.Strip(got) != " main ! " {
		t.Fatalf("pulse did not paint the entire padded error-marked cell: %q", got)
	}
	if low[2].Label == high[2].Label || low[1].Label != high[1].Label || high[1].InactiveStyle != nil || high[2].InactiveStyle != nil {
		t.Fatal("pulse changed child styling or didn't preserve independent spinner")
	}
	if !slices.Equal(tabStripSegments(baseline), tabStripSegments(low)) || !slices.Equal(tabStripSegments(low), tabStripSegments(high)) {
		t.Fatal("pulse shifted tab geometry or close targets")
	}
	m.retireFinishedSubAgentTab("waiting")
	m.chatTabs.tabs["worker"].done = true
	m = send(t, m, progressAnimTickMsg(time.Unix(2, 0)))
	if m.chatTabs.active != mainChatTabID || len(m.openInputRequests) != 2 || m.pulseMainTab() || m.animTickActive || m.chatTabItems()[0].InactiveStyle != nil {
		t.Fatal("retirement lost requests or focusing main kept the pulse ticking")
	}
	// Click the remaining child using the actual tab-strip hit path.
	m.refreshViewport()
	child := tabStripSegments(m.chatTabItems())[1]
	m = send(t, m, tea.MouseClickMsg(tea.Mouse{X: child.start, Y: m.scrollbarTop - 2, Button: tea.MouseLeft}))
	if m.chatTabs.active != "worker" || !m.pulseMainTab() || !m.animTickActive {
		t.Fatal("leaving main did not resume the pulse")
	}
	for _, id := range []string{"a", "b"} {
		m = send(t, m, inputRequestUpdate(m, &proto.InputRequestState{ConversationId: "main", ClosedId: id}))
		m = send(t, m, progressAnimTickMsg(time.Unix(3, 0)))
		if m.pulseMainTab() != (id == "a") || m.animTickActive != (id == "a") {
			t.Fatalf("wrong animation state after closing %q", id)
		}
	}
}

func TestInputRequestReplyTargetsMainWhileViewingChild(t *testing.T) {
	m := inputRequestTestModel(t)
	m.ensureSubAgentTab("child", "", "tests", nil)
	m.switchChatTab("child")
	m = send(t, m, inputRequestUpdate(m, &proto.InputRequestState{ConversationId: "main", Snapshot: true, Opened: []*proto.InputRequest{{Id: "a", Question: "Which release?"}}}))
	m.input.SetValue("Use release 2.1")
	m = send(t, m, tea.KeyPressMsg{Code: tea.KeyEnter})
	countReply := func(entries []*Entry) int {
		n := 0
		for _, entry := range entries {
			if entry.Role == RoleUser && entry.Content == "Use release 2.1" {
				n++
			}
		}
		return n
	}
	if m.chatTabs.active != "child" || countReply(m.activeChat().Entries()) != 0 || countReply(m.mainChat().Entries()) != 1 {
		t.Fatal("reply must target main chat without interacting with the selected child")
	}
	if !m.openInputRequests["a"] || !m.pulseMainTab() {
		t.Fatal("sending a reply must not acknowledge a request locally")
	}
}

// This harness uses the real Bubble Tea renderer and UI reducer, but no agent
// and no startup commands. Run its test binary in a terminal with the opt-in
// environment variable; 1 and 2 select main and child, q exits.
func TestInputRequestTerminalHarness(t *testing.T) {
	if os.Getenv("CERCANO_INPUT_REQUEST_TERMINAL_CHECK") != "1" {
		t.Skip("manual PTY harness; set CERCANO_INPUT_REQUEST_TERMINAL_CHECK=1")
	}
	m := New(nil, false).SeedAssistantMarkdown("The tests are still running.")
	m.convID = "main"
	m.ensureTaskSubscription()
	m.ensureSubAgentTab("child", "", "release tests", nil)
	m.chatTabs.tabs["child"].done = true
	m.switchChatTab("child")
	m.applyConversationAttachment(inputRequestUpdate(m, &proto.InputRequestState{ConversationId: "main", Snapshot: true, Opened: []*proto.InputRequest{{Id: "a", Source: "release tests", Question: "Which release should we target?"}}}))
	if _, err := tea.NewProgram(inputRequestTerminalModel{m}).Run(); err != nil {
		t.Fatal(err)
	}
}

type inputRequestTerminalModel struct{ Model }

func (m inputRequestTerminalModel) Init() tea.Cmd { return m.ensureAnimTickIfPulsing() }

func (m inputRequestTerminalModel) Update(msg tea.Msg) (tea.Model, tea.Cmd) {
	if key, ok := msg.(tea.KeyPressMsg); ok {
		switch key.String() {
		case "1":
			m.switchChatTab(mainChatTabID)
			m.refreshViewport()
		case "2":
			m.switchChatTab("child")
			m.refreshViewport()
		case "q", "ctrl+c":
			return m, tea.Quit
		}
		return m, m.ensureAnimTickIfPulsing()
	}
	next, cmd := m.Model.Update(msg)
	return inputRequestTerminalModel{next.(Model)}, cmd
}

func (m *inputRequestTerminalModel) ensureAnimTickIfPulsing() tea.Cmd {
	if m.pulseMainTab() {
		return m.ensureAnimTick()
	}
	return nil
}
