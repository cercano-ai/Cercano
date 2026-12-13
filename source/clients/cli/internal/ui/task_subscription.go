package ui

import (
	"context"
	"encoding/json"
	"regexp"
	"strings"
	"time"

	"cercano/source/server/pkg/agentclient"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
	tea "charm.land/bubbletea/v2"
)

type taskSubscriptionMsg struct {
	parent     string
	generation uint64
	update     agentclient.TaskUpdate
	next       tea.Cmd
}

func (m *Model) ensureTaskSubscription() tea.Cmd {
	if m.taskSubscriptionParent == m.convID && m.taskSubscriptionClient == m.agent {
		return nil
	}
	if m.taskSubscriptionCancel != nil {
		m.taskSubscriptionCancel()
		m.taskSubscriptionCancel = nil
	}
	m.taskAttachmentDeclined = false
	if m.taskSubscriptionParent != "" || m.taskSubscriptionClient != nil {
		m.resetInputAttachment()
	}
	if m.taskSubscriptionParent != m.convID {
		m.clearInputRequestNotices()
	}
	m.taskSubscriptionClient = m.agent
	m.taskSubscriptionParent = m.convID
	m.taskSubscriptionGeneration++
	m.taskProgressSequences = make(map[string]int64)
	m.backgroundTurns = nil
	m.backgroundPrompts = nil
	if m.agent == nil || m.convID == "" {
		return nil
	}
	ctx, cancel := context.WithCancel(context.Background())
	m.taskSubscriptionCancel = cancel
	m.taskSubscriptionContext = ctx
	parent, generation, client := m.convID, m.taskSubscriptionGeneration, m.agent
	return attachMainConversationCmd(ctx, client, parent, generation)
}

// Attachment returns only after the pinned terminal enrollment acknowledgement.
func subscribeTasksCmd(ctx context.Context, client *agentclient.Client, parent string, generation uint64) tea.Cmd {
	return func() tea.Msg {
		if ctx == nil || ctx.Err() != nil {
			return nil
		}
		updates, err := client.SubscribeTasks(ctx, parent)
		if err != nil {
			return taskSubscriptionMsg{parent: parent, generation: generation, update: agentclient.TaskUpdate{Err: err}}
		}
		var wait tea.Cmd
		wait = func() tea.Msg {
			select {
			case update, ok := <-updates:
				if !ok {
					return nil
				}
				return taskSubscriptionMsg{parent: parent, generation: generation, update: update, next: wait}
			case <-ctx.Done():
				return nil
			}
		}
		return wait()
	}
}
func (m *Model) applyTaskSubscription(msg taskSubscriptionMsg) tea.Cmd {
	if msg.parent != m.convID || msg.generation != m.taskSubscriptionGeneration {
		return nil
	}
	if msg.update.Err != nil {
		return m.handleTaskFeedLoss(msg, msg.update.Err)
	}
	m.taskFeedLost = false
	m.taskFeedRetries = 0
	event := msg.update.Event
	if event == nil {
		return msg.next
	}
	m.ensureChatTabs()
	if task := event.GetTask(); task != nil && terminalSuite(task.TaskId, task.Status) {
		if task.Status == "failed" && task.Error != "" {
			// The root-scoped subscription mirrors the durable turn (ID = task ID).
			// The landing/suite report renders through the shared red callout
			// frame, not as plain assistant prose.
			e := &Entry{Role: RoleAssistant, Content: task.Error, turnID: task.TaskId, suiteReport: true}
			if m.resumeBackfilling {
				m.pendingSuiteReports = append(m.pendingSuiteReports, e)
			} else {
				m.showSuiteReport(e)
			}
		}
		m.removeSubAgentTab(task.ChildId, mainChatTabID)
		return msg.next
	}
	if task := event.GetTask(); task != nil && !m.chatTabs.closed[task.ChildId] {
		if task.TaskId != "" && terminalTaskStatus(task.Status) && m.chatTabs.tabs[task.ChildId] == nil {
			// An automatic replay (resume, reconnect, or a fresh subscription) must
			// not open terminal task tabs for children this client has never seen
			// — not even failed ones: the history stays server-side and the user
			// can resume it explicitly. Creating and then tearing down such a tab
			// is exactly the orphan-tab bug (it bumps child ordinals and flashes
			// in the strip). If the user is already watching the child, its live
			// failed tab is preserved for post-mortem by the logic below.
			return msg.next
		}
		title := ""
		if strings.HasPrefix(task.TaskId, "suite_") {
			title = "Full Test Suite"
		}
		m.ensureSubAgentTab(task.ChildId, task.ParentId, title, nil)
		tab := m.chatTabs.tabs[task.ChildId]
		fresh := false
		if _, seen := m.taskProgressSequences[task.TaskId]; !seen {
			fresh = true
			// A fresh subscription replays durable progress from zero. Replace any
			// transcript restored through the legacy path instead of appending it twice.
			// The durable replay re-applies the kickoff card from the dispatch_start
			// record below, so keep the card instead of dropping it to a raw prompt:
			// without it the tab loses its formatted front matter (route/model/tier/
			// tools) every time a subscription is (re)established.
			tab.view = newChatView(m.styles, m.palette, m.root, m.home, tab.view.Width(), tab.view.Height())
			kind, title := "Sub-agent", tab.title
			if tab.startup != nil {
				kind, title = tab.startup.Kind, tab.startup.Title
			}
			startup := &subAgentStartEntry{Kind: kind, Title: title, Task: strings.TrimSpace(task.Task)}
			tab.startup = startup
			tab.view.AppendEntry(&Entry{SubAgentStart: startup})
			m.taskProgressSequences[task.TaskId] = 0
		}
		previous := tab.taskStatus
		changed := tab.applyTaskLifecycle(task.TaskId, task.Status)
		if (fresh || changed) && task.Error != "" {
			tab.view.AppendEntry(&Entry{Role: RoleSystem, Content: "Task " + task.Status + ": " + task.Error})
		}
		tab.view.SetStreaming(!tab.done && tab.taskStatus != "safe_paused")
		tab.view.rebuild()
		// A failed child closes immediately when the user was never reading
		// its tab — the failure is already reported in the main chat. A
		// failure the user was watching (active tab) lingers for post-mortem
		// and closes only explicitly. An explicitly denied live child always
		// closes through the normal acknowledged dismissal path, fencing
		// in-flight events without deleting task or transcript history.
		if task.Status == "failed" && task.BudgetDenied && !tab.restored {
			m.closeSubAgentTab(task.ChildId)
		} else if task.Status == "completed" && previous != "completed" {
			m.retireFinishedSubAgentTab(task.ChildId)
		} else if task.Status == "failed" && !tab.restored {
			if m.chatTabs.active == task.ChildId {
				tab.postMortem = true
			} else {
				m.retireFinishedSubAgentTab(task.ChildId)
			}
		}
	}
	if progress := event.GetProgress(); progress != nil && !m.chatTabs.closed[progress.ChildId] {
		tab := m.chatTabs.tabs[progress.ChildId]
		if tab == nil || tab.taskID != progress.TaskId || progress.Sequence <= m.taskProgressSequences[progress.TaskId] {
			return msg.next
		}
		m.taskProgressSequences[progress.TaskId] = progress.Sequence
		switch progress.Kind {
		case "model_response":
			var response struct{ Blocks []struct{ Type, Text string } }
			if json.Unmarshal([]byte(progress.PayloadJson), &response) == nil {
				for _, block := range response.Blocks {
					if block.Type == "text" && block.Text != "" {
						tab.view.Apply(chatAssistantMsg{text: block.Text})
					}
				}
			}
		case "tool_call":
			var call struct {
				ID   string `json:"tool_use_id"`
				Name string `json:"tool_name"`
				Args string `json:"args"`
			}
			if json.Unmarshal([]byte(progress.PayloadJson), &call) == nil {
				tab.view.Apply(toolEntryStartMsg{id: call.ID, name: call.Name})
				tab.view.Apply(toolEntryStopMsg{id: call.ID, argsSummary: call.Args})
				tab.view.Apply(toolEntryExecStartMsg{id: call.ID})
			}
		case "tool_result":
			var result struct {
				ID      string `json:"tool_use_id"`
				Content string `json:"content"`
				IsError bool   `json:"is_error"`
			}
			if json.Unmarshal([]byte(progress.PayloadJson), &result) == nil {
				tab.view.Apply(toolEntryExecCompleteMsg{id: result.ID, summary: result.Content, isError: result.IsError})
			}
		case "note":
			var note struct {
				Text string `json:"text"`
			}
			if json.Unmarshal([]byte(progress.PayloadJson), &note) == nil && note.Text != "" {
				tab.view.AppendEntry(&Entry{Role: RoleSystem, Content: note.Text})
			}
		case "dispatch_start":
			applyTaskDispatchStartCard(tab, progress.ChildId, progress.PayloadJson)
		}
		tab.applyTaskLifecycle(tab.taskID, tab.taskStatus)
		tab.view.rebuild()
	}
	return msg.next
}

// applyTaskDispatchStartCard restores the task child tab's formatted kickoff
// card from the durable dispatch_start record replayed by SubscribeTasks. The
// live dispatch path populates the card from its ephemeral "started" stream
// event; that event is not part of the durable replay, so the same metadata
// (route/provider/model/tier/granted tools, plus the task prompt) is rebuilt
// from the Recorder's DispatchStartEvent JSON.
//
// The update is idempotent: non-empty durable values only fill empty card
// fields, so a redelivered record updates the existing card in place instead
// of duplicating the header, and a task with no dispatch_start record at all
// (accepted but not yet started) keeps an unpopulated card — no metadata is
// fabricated.
func applyTaskDispatchStartCard(tab *chatTab, childID, payload string) {
	if tab == nil {
		return
	}
	var start struct {
		Task         string   `json:"task"`
		Provider     string   `json:"provider"`
		Model        string   `json:"model"`
		Tier         string   `json:"tier"`
		IsCloud      bool     `json:"is_cloud"`
		GrantedTools []string `json:"granted_tools"`
	}
	if json.Unmarshal([]byte(payload), &start) != nil {
		return
	}
	if tab.startup == nil {
		if strings.HasPrefix(tab.id, "activity:") {
			// Activity tabs render a plain system header line, not a card.
			return
		}
		// Progress replayed before any card existed: prepend one so the
		// kickoff stays at the top of the transcript.
		tab.startup = &subAgentStartEntry{Kind: "Sub-agent", Title: tab.title, Task: strings.TrimSpace(start.Task)}
		view := tab.view
		view.SetEntriesSlice(append([]*Entry{{SubAgentStart: tab.startup}}, view.Entries()...))
	} else if tab.startup.Task == "" {
		tab.startup.Task = strings.TrimSpace(start.Task)
	}
	card := tab.startup
	if v := strings.TrimSpace(start.Provider); v != "" {
		card.Provider = v
	}
	if v := strings.TrimSpace(start.Model); v != "" {
		card.Model = v
	}
	if v := strings.TrimSpace(start.Tier); v != "" {
		card.Tier = v
	}
	// is_cloud is authoritative in the persisted record; false means the
	// dispatch ran on the local route.
	card.Route = "open"
	if start.IsCloud {
		card.Route = "cloud"
	}
	if len(card.Tools) == 0 && len(start.GrantedTools) > 0 {
		card.Tools = append([]string(nil), start.GrantedTools...)
	}
	if card.ConvID == "" {
		card.ConvID = childID
	}
}

func terminalSuite(id, status string) bool {
	if !strings.HasPrefix(id, "suite_") {
		return false
	}
	switch status {
	case "completed", "failed", "interrupted", "stopped":
		return true
	}
	return false
}

// terminalTaskStatus reports whether a host task status ends the task for
// good. Terminal children never deserve a live tab.
func terminalTaskStatus(status string) bool {
	switch status {
	case "completed", "failed", "interrupted", "stopped":
		return true
	}
	return false
}

// taskFeedRetryMsg retries a lost task subscription. It carries the parent and
// generation that scheduled it so a stale retry can never resurrect a
// subscription that belongs to a different chat or a newer attempt.
type taskFeedRetryMsg struct {
	parent     string
	generation uint64
	attempt    int
}

var (
	// taskFeedRetryBaseDelay is the first reconnect backoff; each subsequent
	// failure doubles the delay up to taskFeedRetryMaxDelay. A variable (not a
	// constant) so tests can compress the backoff.
	taskFeedRetryBaseDelay = 500 * time.Millisecond
	// taskFeedRetryMaxDelay caps the exponential backoff.
	taskFeedRetryMaxDelay = 30 * time.Second
	// taskFeedRetryLimit bounds total reconnect attempts per feed loss. A feed
	// is not a backoff-fodder loop: after this many failures the client stays
	// down (history is durable; resume or the next chat activity reattaches)
	// instead of retrying forever.
	taskFeedRetryLimit = 6
)

var (
	// taskFeedPermanentErrRE memoizes permanent-error detection so wrapped
	// errors are analyzed once per (task id, text).
	taskFeedPermanentErrRE = regexp.MustCompile(`(?i)invalid argument|permission denied|unimplemented|message size|exceeds the maximum`)
)

// taskFeedRetryDelay returns the bounded backoff for the given (0-based)
// attempt: 0.5s, 1s, 2s, 4s, 8s, capped at taskFeedRetryMaxDelay.
func taskFeedRetryDelay(attempt int) time.Duration {
	if attempt < 0 {
		attempt = 0
	}
	d := taskFeedRetryBaseDelay
	for i := 0; i < attempt && d < taskFeedRetryMaxDelay; i++ {
		d *= 2
	}
	if d > taskFeedRetryMaxDelay {
		d = taskFeedRetryMaxDelay
	}
	return d
}

// isPermanentTaskFeedError reports whether retrying the subscription cannot
// help — the server rejected the request itself (bad parent id, unsupported
// RPC, or an oversized message that will not shrink). Permanent errors stop
// the retry loop instead of bouncing forever.
func isPermanentTaskFeedError(err error) bool {
	if err == nil {
		return false
	}
	if taskFeedPermanentErrRE.MatchString(err.Error()) {
		return true
	}
	if s, ok := status.FromError(err); ok {
		switch s.Code() {
		case codes.InvalidArgument, codes.PermissionDenied, codes.Unauthenticated, codes.FailedPrecondition, codes.Unimplemented:
			return true
		case codes.ResourceExhausted:
			// An oversized live update cannot shrink by retrying: the message
			// limit is fixed, so resubscribing would immediately hit it again.
			// Retrying is a storm, not a recovery. Other ResourceExhausted
			// causes (server pressure) stay retryable.
			return grpcOversizeRe.MatchString(s.Message())
		}
	}
	return false
}

// scheduleTaskFeedRetry issues one bounded-backoff reconnect command for the
// current subscription. Callers hand the returned command to the runtime;
// nil means no retry is appropriate (unknown subscription, declined
// attachment, exhausted budget, or a permanent server rejection).
func (m *Model) scheduleTaskFeedRetry() tea.Cmd {
	if m.taskSubscriptionClient == nil || m.taskSubscriptionParent == "" {
		return nil
	}
	if m.taskAttachmentDeclined {
		// The user explicitly declined attachment for this chat; only an
		// explicit resume reattaches, never an automatic retry.
		return nil
	}
	attempt := m.taskFeedRetries
	if isPermanentTaskFeedError(m.taskFeedLastError) || attempt >= taskFeedRetryLimit {
		return nil
	}
	m.taskFeedRetries++
	return tea.Tick(taskFeedRetryDelay(attempt), func(time.Time) tea.Msg {
		return taskFeedRetryMsg{parent: m.taskSubscriptionParent, generation: m.taskSubscriptionGeneration, attempt: attempt}
	})
}

// applyTaskFeedRetry performs one bounded reconnect attempt. It must be
// fenced: a retry scheduled for another conversation, an older generation, or
// a feed that already recovered does nothing.
func (m *Model) applyTaskFeedRetry(msg taskFeedRetryMsg) tea.Cmd {
	if msg.parent != m.convID || msg.generation != m.taskSubscriptionGeneration {
		return nil
	}
	if !m.taskFeedLost {
		// The feed recovered (a retry won the race, or an event arrived before
		// the tick fired). Do not resubscribe.
		return nil
	}
	ctx := m.taskSubscriptionContext
	if ctx == nil {
		return nil
	}
	if ctx.Err() != nil {
		return nil
	}
	if m.taskAttachmentDeclined {
		// The user explicitly declined attachment for this chat. Retried only
		// by an explicit resume, not automatically.
		return nil
	}
	return subscribeTasksCmd(ctx, m.taskSubscriptionClient, msg.parent, msg.generation)
}

// handleTaskFeedLoss records the loss, shows one durable notice per loss
// episode, and schedules exactly one bounded-backoff reconnect. Failed retry
// attempts within the same episode must not stack notices (that is retry-storm
// spam); history is not deleted — the transcript and task records stay
// server-side.
func (m *Model) handleTaskFeedLoss(msg taskSubscriptionMsg, err error) tea.Cmd {
	if !m.taskFeedLost {
		m.mainChat().AppendEntry(newErrorEntry(describeTaskDisconnect(err)))
	}
	m.taskFeedLost = true
	m.taskFeedLastError = err
	if !m.taskAttachmentDeclined {
		if cmd := m.scheduleTaskFeedRetry(); cmd != nil {
			return tea.Batch(msg.next, cmd)
		}
	}
	return msg.next
}


func (m *Model) showSuiteReport(report *Entry) {
	chat := m.mainChat()
	for _, e := range chat.entries {
		if e.turnID == report.turnID {
			return
		}
	}
	chat.AppendEntry(report)
}
