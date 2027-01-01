package ui

import (
	"bufio"
	"context"
	"encoding/json"
	"io"
	"os"
	"os/exec"
	"strings"
	"testing"
	"time"

	"cercano/source/server/pkg/agentclient"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

func TestOwnerReloadsHistoryReadBeforeAttachment(t *testing.T) {
	tail := func(m Model) resumeViewportStreamMsg {
		return resumeViewportStreamMsg{gen: m.resumeGen, event: agentclient.ResumeViewportEvent{Kind: agentclient.ResumeViewportEventTail, MessagesOnly: true,
			Turns: []agentclient.PersistedTurn{{Role: "user", Content: "hello"}}}}
	}
	for _, attachedFirst := range []bool{true, false} {
		m := New(&agentclient.Client{}, false)
		m, _ = m.beginAttachedResume("chat")
		m.ensureTaskSubscription()
		defer m.taskSubscriptionCancel()
		attached := conversationAttachmentMsg{parent: "chat", generation: m.taskSubscriptionGeneration, attached: true, controlled: true}
		first := m.resumeGen
		if attachedFirst {
			m.applyConversationAttachment(attached)
			if m.resumeGen != first {
				t.Fatal("reloaded before any history was limited")
			}
			m, _ = m.applyProgressiveResumeEvent(tail(m))
		} else {
			m, _ = m.applyProgressiveResumeEvent(tail(m))
			if m.resumeGen != first || len(m.resumeTurns) != 1 {
				t.Fatal("a reader must see the messages and not reload")
			}
			m.applyConversationAttachment(attached)
		}
		if m.resumeGen != first+1 {
			t.Fatalf("attachedFirst=%v: owner did not reload once: %d", attachedFirst, m.resumeGen-first)
		}
		// A host that still answers without tool data must not cause a loop.
		m, _ = m.applyProgressiveResumeEvent(tail(m))
		if m.resumeGen != first+1 || len(m.resumeTurns) != 1 {
			t.Fatalf("attachedFirst=%v: reloaded again", attachedFirst)
		}
	}
}

// An agent without ownership never sends more, so attaching must not read twice.
func TestUnverifiedAttachmentDoesNotReload(t *testing.T) {
	m := New(&agentclient.Client{}, false)
	m, _ = m.beginAttachedResume("chat")
	m.ensureTaskSubscription()
	defer m.taskSubscriptionCancel()
	m.history.messagesOnly = true
	gen := m.resumeGen
	m.applyConversationAttachment(conversationAttachmentMsg{parent: "chat", generation: m.taskSubscriptionGeneration, attached: true})
	if m.resumeGen != gen {
		t.Fatal("reloaded without verified control")
	}
}

func TestLosingControlDropsRecapAndSuggestion(t *testing.T) {
	m := New(&agentclient.Client{}, false)
	m, _ = m.beginAttachedResume("chat")
	m.ensureTaskSubscription()
	defer m.taskSubscriptionCancel()
	fill := func() {
		m = send(t, m, recapLoadedMsg{convID: "chat", recap: "private recap"})
		m = send(t, m, nextPromptSuggestionMsg{convID: "chat", suggestion: "private suggestion"})
	}
	shown := func() bool { return m.recap != "" || m.nextPromptSuggestion != "" || m.input.Suggestion != "" }
	end := func(code codes.Code) {
		m.applyConversationAttachment(conversationAttachmentMsg{parent: "chat", generation: m.taskSubscriptionGeneration,
			update: agentclient.ConversationUpdate{Err: status.Error(code, "fixture")}})
	}
	fill()
	end(codes.Unavailable)
	if m.recap == "" || m.input.Suggestion == "" {
		t.Fatal("a transport failure is not a loss of control")
	}
	end(codes.PermissionDenied)
	if shown() {
		t.Fatal("kept private text after losing control")
	}
	fill() // replies that were already on their way
	if shown() {
		t.Fatal("accepted a late reply after losing control")
	}
	m.applyConversationAttachment(conversationAttachmentMsg{parent: "chat", generation: m.taskSubscriptionGeneration, attached: true})
	fill()
	if m.recap == "" || m.input.Suggestion == "" {
		t.Fatal("the owner lost its recap or suggestion")
	}
	m, _ = m.beginAttachedResume("next")
	m = send(t, m, nextPromptSuggestionMsg{convID: "chat", suggestion: "private suggestion"})
	if shown() {
		t.Fatal("another chat shows the old recap or suggestion")
	}
}

// The real client and model against a real host. CERCANO_RESUME_PROBE_BINARY is the
// compiled test binary of source/server/cmd/cercano.
func TestSavedHistoryJourney(t *testing.T) {
	binary := os.Getenv("CERCANO_RESUME_PROBE_BINARY")
	if binary == "" {
		t.Skip("requires explicit disposable server test binary")
	}
	isolateOrdinaryUI(t)
	root := t.TempDir()
	check := func(err error) {
		t.Helper()
		if err != nil {
			t.Fatal(err)
		}
	}
	cmd := exec.Command(binary, "-test.run=^TestSavedHistoryFixture$", "-test.timeout=55s")
	cmd.Env = []string{"HOME=" + root, "XDG_CONFIG_HOME=" + root, "TMPDIR=/tmp", "PATH=/usr/bin:/bin", "CERCANO_DISABLE_CREDENTIALS=1", "CERCANO_SAVED_HISTORY_FIXTURE=1"}
	stdin, err := cmd.StdinPipe()
	check(err)
	stdout, err := cmd.StdoutPipe()
	check(err)
	check(cmd.Start())
	lines := bufio.NewReader(stdout)
	defer func() {
		stdin.Close()
		rest, _ := io.ReadAll(lines)
		if err := cmd.Wait(); err != nil {
			t.Errorf("host: %v %s", err, rest)
		}
	}()
	var ready struct{ Selection string }
	for ready.Selection == "" {
		line, err := lines.ReadString('\n')
		check(err)
		if data, ok := strings.CutPrefix(line, "READY "); ok {
			check(json.Unmarshal([]byte(data), &ready))
		}
	}
	selection, err := ReadDevHostSelection(ready.Selection)
	check(err)
	ctx, cancel := context.WithTimeout(t.Context(), 25*time.Second)
	defer cancel()
	owner, err := selection.Dial(ctx)
	check(err)
	defer owner.Close()

	load := func(m Model, client *agentclient.Client) Model {
		t.Helper()
		msg := startProgressiveResumeCmd(client, m.convID, m.resumeGen)()
		for {
			event := msg.(resumeViewportStreamMsg)
			if event.done {
				return m
			}
			check(event.err)
			gen := m.resumeGen
			m, _ = m.applyProgressiveResumeEvent(event)
			if m.resumeGen != gen {
				t.Fatal("unexpected reload")
			}
			msg = waitProgressiveResumeCmd(event.ch)()
		}
	}
	raw := func(turns []agentclient.PersistedTurn) string {
		data, _ := json.Marshal(turns)
		return string(data)
	}

	recaps := func() map[string]string {
		t.Helper()
		rows, err := loadHistoryRows(owner)
		check(err)
		out := map[string]string{}
		for _, row := range rows {
			out[row.id] = row.recap
		}
		return out
	}
	if got := recaps(); len(got) != 2 || got["mine"] != "" || got["other"] != "" {
		t.Fatalf("recaps before attachment: %v", got)
	}

	// The first read wins the race with attachment, so it has messages only.
	m := New(owner, false)
	m, _ = m.beginAttachedResume("mine")
	m = load(m, owner)
	if got := raw(m.resumeTurns); strings.Contains(got, "SECRET") || !strings.Contains(got, "answer in mine") || !m.history.messagesOnly {
		t.Fatalf("read before attachment: %s", got)
	}
	m.ensureTaskSubscription()
	defer func() { m.taskSubscriptionCancel() }()
	attached := attachMainConversationCmd(m.taskSubscriptionContext, owner, "mine", m.taskSubscriptionGeneration)().(conversationAttachmentMsg)
	check(attached.update.Err)
	before := m.resumeGen
	m.applyConversationAttachment(attached)
	if m.resumeGen == before {
		t.Fatal("attached owner did not reload")
	}
	m = load(m, owner)
	if got := raw(m.resumeTurns); !strings.Contains(got, "SECRET") || m.history.messagesOnly {
		t.Fatalf("owner history: %s", got)
	}

	if got := recaps(); got["mine"] != "recap SECRET mine" || got["other"] != "" {
		t.Fatalf("recaps after attachment: %v", got)
	}
	if got := fetchRecap(owner, "mine")().(recapLoadedMsg).recap; got != "recap SECRET mine" {
		t.Fatalf("owner recap: %q", got)
	}

	children, err := owner.ResumeConversation(ctx, "child")
	check(err)
	snapshot := loadContextSnapshot(owner, "mine")
	check(snapshot.TurnsErr)
	context, _ := json.Marshal(snapshot.Turns)
	if !strings.Contains(raw(children), "SECRET") || !strings.Contains(string(context), "SECRET") {
		t.Fatal("owner lost sub-agent or context detail")
	}

	// History picker: another chat's preview and transcript hold messages only.
	other, err := owner.ResumeConversation(ctx, "other")
	check(err)
	preview, err := owner.GetConversationTurns(ctx, "other")
	check(err)
	previewed, _ := json.Marshal(preview)
	for _, got := range []string{raw(other), string(previewed)} {
		if strings.Contains(got, "SECRET") || strings.Contains(got, "Bash") || !strings.Contains(got, "answer in other") {
			t.Fatalf("other chat: %s", got)
		}
	}
	if _, err := owner.ExportContext(ctx, "other"); status.Code(err) != codes.PermissionDenied {
		t.Fatalf("export of another chat: %v", err)
	}
}
