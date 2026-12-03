package ui

import (
	"image/color"
	"os"
	"slices"
	"strings"
	"testing"
	"time"

	"cercano/source/clients/cli/internal/theme"
	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/proto"
	tea "charm.land/bubbletea/v2"
	"charm.land/lipgloss/v2"
	uv "github.com/charmbracelet/ultraviolet"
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
	if len(m.openInputRequests) != 0 || m.pulseInputRequestTitle() {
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
	if len(notices) != 2 ||
		notices[0].inputRequestID != "a" || notices[0].Content != "Which release?" ||
		notices[1].inputRequestID != "b" || notices[1].Content != "Which release?" {
		t.Fatalf("main notices missing or duplicated: %+v", notices)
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
	m.switchChatTab("main")
	deliver(true, "", a)
	if out := ansi.Strip(m.mainChat().View()); strings.Count(out, "│ ? Input requested") != 1 || strings.Count(out, "│ Which release?") != 1 {
		t.Fatalf("expected exactly one rendered callout after resume and reconnect:\n%s", out)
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

func TestInputRequestCalloutRendering(t *testing.T) {
	m := inputRequestTestModel(t)
	chat := m.mainChat()
	chat.AppendNotice(&Entry{Role: RoleSystem, Content: "? Input requested"})
	m.applyInputRequests(&proto.InputRequestState{
		ConversationId: "main", Snapshot: true,
		Opened: []*proto.InputRequest{{
			Id: "a", Kind: "prose", Source: "review",
			Question: "\x1b[31mWhich release?\x1b[0m",
		}},
	})
	assertStyled := func(p theme.Palette) {
		t.Helper()
		out := chat.View()
		pad := strings.Repeat(" ", entryIndent)
		rule := pad + lipgloss.NewStyle().Foreground(p.Accent).Render("│")
		accent := lipgloss.NewStyle().Foreground(p.Accent).Bold(true)
		muted := lipgloss.NewStyle().Foreground(p.Muted)
		want := []string{
			rule + " " + accent.Render("? Input requested"),
			rule + " " + chat.renderAssistantMarkdown(&Entry{Content: "Which release?"}, chat.Width()-ansi.StringWidth(rule)-1),
			rule,
			rule + " " + muted.Render("Reply in chat"),
		}
		var got []string
		for _, line := range strings.Split(out, "\n") {
			if strings.HasPrefix(ansi.Strip(line), pad+"│") {
				got = append(got, strings.TrimRight(line, " "))
			}
		}
		// The View adds padding and a scrollbar; the transcript rows themselves
		// are also exposed to selection/copy without that chrome.
		var plain []string
		for _, line := range chat.PlainLines() {
			if strings.HasPrefix(line, pad+"│") {
				plain = append(plain, line)
			}
		}
		if !slices.Equal(plain, strings.Split(ansi.Strip(strings.Join(want, "\n")), "\n")) {
			t.Fatalf("callout rows = %q", plain)
		}
		if len(got) != len(want) {
			t.Fatalf("visible callout has %d rows; want %d", len(got), len(want))
		}
		for i, row := range want {
			if !strings.HasPrefix(got[i], row+" ") && got[i] != row {
				t.Errorf("row %d = %q; want prefix %q", i, got[i], row)
			}
		}
		if !strings.Contains(out, pad+muted.Render("? Input requested")) || strings.Contains(out, "\x1b[31m") {
			t.Fatalf("ordinary notice was restyled or question ANSI leaked: %q", out)
		}
	}
	assertStyled(m.palette)
	p := m.palette
	p.Accent = color.RGBA{R: 21, G: 72, B: 133, A: 255}
	p.Primary = color.RGBA{R: 172, G: 83, B: 124, A: 255}
	p.Muted = color.RGBA{R: 87, G: 65, B: 43, A: 255}
	chat.SetStyles(theme.NewStyles(p), p)
	assertStyled(p)
}

func TestInputRequestCalloutNarrow(t *testing.T) {
	m := inputRequestTestModel(t)
	m.applyInputRequests(&proto.InputRequestState{
		ConversationId: "main", Snapshot: true,
		Opened: []*proto.InputRequest{{Id: "a", Question: "東京大阪京都札幌\nNow?"}},
	})
	chat := m.mainChat()
	chat.SetSize(10, 24) // six content cells after the gutter and rail
	chat.rebuild()
	var rows []string
	for _, line := range chat.PlainLines() {
		if strings.HasPrefix(line, "  │") {
			rows = append(rows, strings.TrimRight(line, " "))
			if ansi.StringWidth(line) > chat.Width() {
				t.Errorf("overwide callout row: %q", line)
			}
		}
	}
	want := []string{"  │ ?", "  │ Input", "  │ reques", "  │ ted", "  │ 東京大", "  │ 阪京都", "  │ 札幌", "  │ Now?", "  │", "  │ Reply", "  │ in", "  │ chat"}
	if !slices.Equal(rows, want) {
		t.Fatalf("narrow callout = %q; want %q", rows, want)
	}
}

func TestInputRequestTitlePulseSingleTab(t *testing.T) {
	m := inputRequestTestModel(t)
	baseline := m.renderHeader()
	m = send(t, m, inputRequestUpdate(m, &proto.InputRequestState{
		ConversationId: "main", Snapshot: true, Opened: []*proto.InputRequest{{Id: "a", Question: "Ship?"}},
	}))
	if !m.openInputRequests["a"] || m.chatTabs.active != mainChatTabID || m.hasSubAgentTabs() {
		t.Fatal("expected an open request in the only chat, with no tab strip")
	}
	started := m.animTickActive
	m = send(t, m, progressAnimTickMsg(time.Unix(0, 0)))
	low := m.renderHeader()
	m = send(t, m, progressAnimTickMsg(time.Unix(0, int64(1200*time.Millisecond))))
	high := m.renderHeader()
	if !started || !m.animTickActive || low == baseline || low == high {
		t.Fatalf("single-tab title did not pulse: tick started=%t, tick active=%t, changed from idle=%t, changed across frames=%t", started, m.animTickActive, low != baseline, low != high)
	}
	if ansi.Strip(low) != ansi.Strip(baseline) || ansi.Strip(high) != ansi.Strip(baseline) {
		t.Fatal("pulse changed title bar content or layout")
	}
}

func TestInputRequestTitlePulseColors(t *testing.T) {
	for _, layout := range []struct {
		name, title string
		width       int
	}{
		{"with title", "Release notes", 80},
		{"no title with truncated slots", "", 40},
	} {
		t.Run(layout.name, func(t *testing.T) {
			m := inputRequestTestModel(t)
			m.width = layout.width
			m.sessionTitle = layout.title
			m.splash.Meta.Version = "1.2.3"
			m.primarySlotModel = "primary-model"
			m.secondarySlotModel = "secondary-model"
			m.openModel = "local-model"
			// Exercise non-color attributes and an explicit segment background too.
			m.styles.Primary = m.styles.Primary.Bold(true)
			m.styles.Info = m.styles.Info.Italic(true)
			m.styles.Accent = m.styles.Accent.Background(m.palette.BgDeep)

			draw := func(line string) uv.ScreenBuffer {
				scr := uv.NewScreenBuffer(m.width, 1)
				uv.NewStyledString(line).Draw(scr, scr.Bounds())
				return scr
			}
			idleLine := m.renderHeader()
			idle := draw(idleLine)
			m.openInputRequests = map[string]bool{"a": true}
			for _, phase := range []struct {
				ms       int64
				strength float64
			}{{0, .12}, {600, .24}, {1200, .36}, {1800, .24}, {2400, .12}} {
				m.inputRequestPulseTime = time.UnixMilli(phase.ms)
				line := m.renderHeader()
				if ansi.Strip(line) != ansi.Strip(idleLine) {
					t.Fatalf("phase %dms changed title bar labels or layout: %q", phase.ms, ansi.Strip(line))
				}
				pulse := draw(line)
				wantBg := theme.Lerp(m.palette.BgDeep, m.palette.Accent, phase.strength)
				for x := 0; x < m.width; x++ {
					got, want := pulse.CellAt(x, 0).Style, idle.CellAt(x, 0).Style
					if got.Bg == nil || theme.RGB(got.Bg) != theme.RGB(wantBg) {
						t.Errorf("phase %dms col %d: background %s, want Accent blend %s", phase.ms, x, theme.Hex(got.Bg), theme.Hex(wantBg))
					}
					got.Bg, want.Bg = nil, nil
					if !got.Equal(&want) {
						t.Errorf("phase %dms col %d: non-background style %q, want %q", phase.ms, x, got.String(), want.String())
					}
				}
			}
		})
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
	idleStrip := m.renderChatTabStrip()
	a := &proto.InputRequest{Id: "a", Source: "waiting", Question: "Ship?"}
	b := &proto.InputRequest{Id: "b", Question: "When?"}
	m = send(t, m, inputRequestUpdate(m, &proto.InputRequestState{ConversationId: "main", Snapshot: true, Opened: []*proto.InputRequest{a, b}}))
	if !m.animTickActive || m.chatTabs.active != "waiting" {
		t.Fatal("pulse did not start in background without stealing focus")
	}
	m = send(t, m, progressAnimTickMsg(time.Unix(0, 0)))
	low := m.chatTabItems()
	lowTitle, lowStrip := m.renderHeader(), m.renderChatTabStrip()
	m = send(t, m, progressAnimTickMsg(time.Unix(0, int64(1200*time.Millisecond))))
	high := m.chatTabItems()
	highTitle, highStrip := m.renderHeader(), m.renderChatTabStrip()
	if lowTitle == highTitle {
		t.Fatal("the title bar did not animate while a child tab was selected")
	}
	if !strings.Contains(ansi.Strip(highStrip), " main ! ") {
		t.Fatal("the main tab lost its error marker")
	}
	if low[2].Label == high[2].Label || low[1].Label != high[1].Label {
		t.Fatal("pulse changed the waiting label or didn't preserve the independent spinner")
	}
	if strings.Replace(lowStrip, low[2].Label, baseline[2].Label, 1) != idleStrip ||
		strings.Replace(highStrip, high[2].Label, baseline[2].Label, 1) != idleStrip {
		t.Fatal("input request changed the painted tab strip apart from the independent spinner")
	}
	if !slices.Equal(tabStripSegments(baseline), tabStripSegments(low)) || !slices.Equal(tabStripSegments(low), tabStripSegments(high)) {
		t.Fatal("pulse shifted tab geometry or close targets")
	}
	m.retireFinishedSubAgentTab("waiting")
	m.chatTabs.tabs["worker"].done = true
	m = send(t, m, progressAnimTickMsg(time.Unix(2, 0)))
	if m.chatTabs.active != mainChatTabID || len(m.openInputRequests) != 2 || !m.animTickActive || m.renderHeader() == highTitle {
		t.Fatal("retirement lost requests or focusing main stopped the title pulse")
	}
	mainTitle := m.renderHeader()
	// Click the remaining child using the actual tab-strip hit path.
	m.refreshViewport()
	child := tabStripSegments(m.chatTabItems())[1]
	m = send(t, m, tea.MouseClickMsg(tea.Mouse{X: child.start, Y: m.scrollbarTop - 2, Button: tea.MouseLeft}))
	if m.chatTabs.active != "worker" || !m.animTickActive || m.renderHeader() != mainTitle {
		t.Fatal("switching tabs interrupted the title pulse")
	}
	for _, id := range []string{"a", "b"} {
		m = send(t, m, inputRequestUpdate(m, &proto.InputRequestState{ConversationId: "main", ClosedId: id}))
		m = send(t, m, progressAnimTickMsg(time.Unix(3, 0)))
		if m.pulseInputRequestTitle() != (id == "a") || m.animTickActive != (id == "a") {
			t.Fatalf("wrong animation state after closing %q", id)
		}
	}
}

func TestInputRequestTitlePulseOnContentPage(t *testing.T) {
	m := inputRequestTestModel(t)
	m.sessionTitle = "Release notes"
	m.content = &queuedPageStub{body: "page"}
	parts, _ := m.composeFrame()
	idleTitle := parts[0]
	m = send(t, m, inputRequestUpdate(m, &proto.InputRequestState{
		ConversationId: "main", Snapshot: true, Opened: []*proto.InputRequest{{Id: "a", Question: "Ship?"}},
	}))
	m = send(t, m, progressAnimTickMsg(time.UnixMilli(1200)))
	parts, _ = m.composeFrame()
	if !m.animTickActive || parts[0] == idleTitle || ansi.Strip(parts[0]) != ansi.Strip(idleTitle) {
		t.Fatal("the content-page title bar did not pulse without altering its text")
	}
	m = send(t, m, inputRequestUpdate(m, &proto.InputRequestState{ConversationId: "main", ClosedId: "a"}))
	m = send(t, m, progressAnimTickMsg(time.UnixMilli(1800)))
	parts, _ = m.composeFrame()
	if m.animTickActive || parts[0] != idleTitle {
		t.Fatal("the content-page title bar did not restore its idle style after the last request closed")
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
	if !m.openInputRequests["a"] || !m.pulseInputRequestTitle() {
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
	if m.pulseInputRequestTitle() {
		return m.ensureAnimTick()
	}
	return nil
}

func TestStructuredSnapshotMainChat(t *testing.T) {
	m := inputRequestTestModel(t)
	m.ensureSubAgentTab("child", "", "tests", nil)
	m.switchChatTab("child")
	p := &proto.InputRequest{Id: "p", Kind: "permission", Question: "Allow write?", DecisionConversationId: "child", Permission: &proto.PermissionRequired{InputRequestId: "p", ToolUseId: "use", ToolName: "write", Disclosure: "exact invocation"}}
	a := &proto.InputRequest{Id: "authentication-id", Kind: "authentication", Question: "Login required", Authentication: &proto.AuthenticationRequired{ConversationId: "child", RequestId: "id", Provider: "anthropic", ProfileName: "work"}}
	state := &proto.InputRequestState{ConversationId: "main", Snapshot: true, Opened: []*proto.InputRequest{p, a}}
	m.applyInputRequests(state)
	m.applyInputRequests(state)
	if m.pendingConfirm == nil || m.pendingConfirm.tool == nil || m.pendingConfirm.tool.Disclosure != "exact invocation" || len(m.confirmQueue) != 1 {
		t.Fatal("missing or duplicated permission/login controls")
	}
	m.mainChat().rebuild()
	if out := strings.Join(m.mainChat().PlainLines(), "\n"); strings.Contains(out, "Reply in chat") || !strings.Contains(out, "Allow write?") || !strings.Contains(out, "Login required") {
		t.Fatalf("structured decisions should keep their own prompts: %s", out)
	}
	m = send(t, m, tea.KeyPressMsg{Code: 'y', Text: "y"})
	if m.pendingConfirm.tool == nil {
		t.Fatal("task tab answered main decision")
	}
	m.applyInputRequests(&proto.InputRequestState{ConversationId: "main", ClosedId: "p"})
	if m.pendingConfirm == nil || m.pendingConfirm.auth.ConversationID != "child" {
		t.Fatal("lost origin or queued login")
	}
	m.applyInputRequests(&proto.InputRequestState{ConversationId: "main", Snapshot: true})
	if m.pendingConfirm != nil {
		t.Fatal("dead gate survived snapshot")
	}
}

func TestInputDecisionCloseBeatsDelayedStream(t *testing.T) {
	m := inputRequestTestModel(t)
	a := agentclient.AuthenticationRequired{RequestID: "id", Profile: "work", ConversationID: "main"}
	m.applyInputRequests(&proto.InputRequestState{ConversationId: "main", Snapshot: true})
	m, _ = m.receiveAuthentication(a)
	m.applyInputRequests(&proto.InputRequestState{ConversationId: "main", ClosedId: "unrelated"})
	if m.pendingConfirm == nil {
		t.Fatal("unrelated change removed stream decision before its open arrived")
	}
	m.applyInputRequests(&proto.InputRequestState{ConversationId: "main", ClosedId: "authentication-id"})
	m, _ = m.receiveAuthentication(a)
	if m.pendingConfirm != nil {
		t.Fatal("late stream reopened closed decision")
	}
}

func TestReconnectRestoresUnacknowledgedDecision(t *testing.T) {
	m := inputRequestTestModel(t)
	s := &proto.InputRequestState{ConversationId: "main", Snapshot: true, Opened: []*proto.InputRequest{{Id: "authentication-id", Kind: "authentication", Authentication: &proto.AuthenticationRequired{RequestId: "id", ConversationId: "main", ProfileName: "work"}}}}
	m.applyInputRequests(s)
	if m.pendingConfirm == nil {
		t.Fatal("missing gate")
	}
	m.pendingConfirm = nil // user answered locally but the RPC never reached its authority
	m.applyInputRequests(s)
	if m.pendingConfirm == nil || m.pendingConfirm.inputID != "authentication-id" {
		t.Fatal("reconnect hid a still-live gate")
	}
}

const inputRequestTable = "| | Current | Proposed |\n| --- | --- | --- |\n| Build | Wait for the very long build to finish | Run the tests while compilation finishes |"

func TestInputRequestMarkdownTable(t *testing.T) {
	m := inputRequestTestModel(t)
	m.applyInputRequests(&proto.InputRequestState{ConversationId: "main", Snapshot: true, Opened: []*proto.InputRequest{{Id: "table", Question: inputRequestTable}}})
	out := ansi.Strip(m.mainChat().View())
	if strings.Contains(out, "| ---") || !strings.Contains(out, "Build") || !strings.Contains(out, "─") {
		t.Fatalf("expected rendered table, got:\n%s", out)
	}
}

func TestInputRequestMixedMarkdownParity(t *testing.T) {
	const question = "## Choose\n\n> Consider **bold** and *italic*.\n\n- Try `go test`\n- See [docs](https://example.org)\n\n```go\nreturn nil\n```\n\n" + inputRequestTable
	m := inputRequestTestModel(t)
	m = send(t, m, inputRequestUpdate(m, &proto.InputRequestState{ConversationId: "main", Snapshot: true, Opened: []*proto.InputRequest{{Id: "mixed", Question: question}}}))
	for _, phase := range []string{"live", "resume"} {
		if phase == "resume" {
			m = send(t, m, resumeViewportStreamMsg{gen: m.resumeGen, event: agentclient.ResumeViewportEvent{Kind: agentclient.ResumeViewportEventTail}})
		}
		chat := m.mainChat()
		for _, width := range []int{80, 30} {
			chat.SetSize(width, 100)
			chat.rebuild()
			rule := strings.Repeat(" ", entryIndent) + chat.styles.Accent.Render("│")
			var got []string
			for _, line := range strings.Split(chat.View(), "\n") {
				if strings.HasPrefix(line, rule) {
					got = append(got, strings.TrimRight(strings.TrimPrefix(strings.TrimPrefix(line, rule), " "), " "))
				}
			}
			body := chat.renderAssistantMarkdown(&Entry{Role: RoleAssistant, Content: question}, chat.Width()-ansi.StringWidth(rule)-1)
			want := strings.Split(body, "\n")
			for i, line := range want {
				if strings.TrimSpace(ansi.Strip(line)) == "" {
					want[i] = ""
				} else {
					want[i] = strings.TrimRight(line, " ")
				}
			}
			if len(got) < 3 || !slices.Equal(got[1:len(got)-2], want) {
				t.Fatalf("%s width %d: callout differs from chat\ngot %q\nwant %q", phase, width, got, want)
			}
		}
	}
}
