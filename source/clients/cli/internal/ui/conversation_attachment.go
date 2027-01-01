package ui

import (
	"context"
	"fmt"

	"cercano/source/server/pkg/agentclient"
	tea "charm.land/bubbletea/v2"
)

type conversationAttachmentMsg struct {
	attached   bool
	controlled bool // the host verified this client's control of the chat
	parent     string
	generation uint64
	update     agentclient.ConversationUpdate
	next       tea.Cmd
}

// A lease can carry multiple responses. Keep its replay cursor even when a
// response finishes and its rendering state is discarded.
type observedMainTurn struct {
	sequence   uint64
	epoch      string
	generation uint64
	reply      *observedMainReply
}

type observedMainReply struct {
	view    chatView
	mirrors []*Entry
}

func attachMainConversationCmd(ctx context.Context, client *agentclient.Client, parent string, generation uint64) tea.Cmd {
	return attachMainConversationWithTakeoverCmd(ctx, client, parent, generation, "")
}
func attachMainConversationWithTakeoverCmd(ctx context.Context, client *agentclient.Client, parent string, generation uint64, expected string) tea.Cmd {
	return func() tea.Msg {
		if ctx.Err() != nil {
			return nil
		}
		var updates <-chan agentclient.ConversationUpdate
		var err error
		if expected == "" {
			updates, err = client.AttachConversation(ctx, parent)
		} else {
			updates, err = client.TakeoverConversation(ctx, parent, expected)
		}
		if err != nil {
			return conversationAttachmentMsg{parent: parent, generation: generation, update: agentclient.ConversationUpdate{Err: err}}
		}
		var wait tea.Cmd
		wait = func() tea.Msg {
			select {
			case update, ok := <-updates:
				if !ok {
					return nil
				}
				return conversationAttachmentMsg{parent: parent, generation: generation, update: update, next: wait}
			case <-ctx.Done():
				return nil
			}
		}
		return conversationAttachmentMsg{parent: parent, generation: generation, attached: true, controlled: client.Pinned(), next: wait}
	}
}

// Background turns own separate transcript state. Their mirrored entries are
// never marked as the foreground streaming target, so delayed deltas cannot
// append to a user's newer reply (or vice versa).
func (m *Model) mirrorObservedReply(reply *observedMainReply) {
	for index, entry := range reply.view.entries {
		copy := *entry
		copy.Streaming = false
		if index < len(reply.mirrors) {
			*reply.mirrors[index] = copy
		} else {
			reply.mirrors = append(reply.mirrors, &copy)
			m.mainChat().AppendEntry(&copy)
		}
	}
}

func (m *Model) finishObservedReply(turn *observedMainTurn) {
	reply := turn.reply
	reply.view.SetStreaming(false)
	reply.view.resolveStaleInProgressTools()
	m.mirrorObservedReply(reply)
	turn.reply = nil
}
func (m *Model) applyConversationAttachment(msg conversationAttachmentMsg) tea.Cmd {
	if msg.parent != m.convID || msg.generation != m.taskSubscriptionGeneration {
		return nil
	}
	if msg.attached {
		cmds := []tea.Cmd{msg.next, subscribeTasksCmd(m.taskSubscriptionContext, m.agent, msg.parent, msg.generation)}
		if msg.controlled {
			m.history.attached = msg.generation
		}
		m.history.lost = false
		if next, cmd, ok := m.reloadOwnedHistory(); ok {
			*m = next
			cmds = append(cmds, cmd)
		}
		return tea.Batch(cmds...)
	}
	if msg.update.Err != nil {
		m.resetInputAttachment()
		m.loseControl(msg.update.Err)
		if target := agentclient.TakeoverTarget(msg.update.Err); target != "" {
			client, parent, generation := m.agent, m.convID, m.taskSubscriptionGeneration
			decline := func(m Model) (Model, tea.Cmd) {
				m.pendingConfirm = nil
				if m.agent == client && m.convID == parent && m.taskSubscriptionGeneration == generation {
					m.taskAttachmentDeclined = true
				}
				return m, nil
			}
			m.enqueueConfirmation(&confirmRequest{
				title:   "This conversation is open in another client. Take over here?",
				details: []string{"The previous client will lose control. Running work will continue on its current host."},
				hints:   "y: take over · n/esc/enter: cancel",
				extras:  map[string]func(Model) (Model, tea.Cmd){"enter": decline},
				onYes: func(m Model) (Model, tea.Cmd) {
					m.pendingConfirm = nil
					if m.agent != client || m.convID != parent || m.taskSubscriptionGeneration != generation {
						return m, nil
					}
					ctx := m.taskSubscriptionContext
					if ctx == nil {
						return m, nil
					}
					return m, attachMainConversationWithTakeoverCmd(ctx, client, parent, generation, target)
				},
				onNo: decline,
			})
			return nil
		}
		m.mainChat().AppendEntry(&Entry{Role: RoleSystem, Content: "Main chat updates disconnected: " + msg.update.Err.Error()})
		return nil
	}
	if state := msg.update.InputRequests; state != nil {
		m.applyInputRequests(state)
		return msg.next
	}
	response := msg.update.Response
	if response == nil {
		return msg.next
	}
	if m.backgroundTurns == nil {
		m.backgroundTurns = make(map[string]*observedMainTurn)
		m.backgroundPrompts = make(map[string]bool)
	}
	for _, turn := range m.backgroundTurns {
		if turn.reply != nil && (turn.epoch != response.TurnEpoch || turn.generation < response.TurnGeneration) {
			m.finishObservedReply(turn)
		}
	}
	// Only locally initiated foreground messages already arrive through our
	// request stream. Inherited foreground output and approvals need this observer.
	if msg.update.Local || msg.update.Message == nil {
		return msg.next
	}

	event := streamMsgToEvent(*msg.update.Message)
	if permission, ok := event.(permissionRequiredMsg); ok {
		key := response.TurnEpoch + "/" + permission.id
		if m.backgroundPrompts[key] || (m.agent != nil && !m.agent.IsCurrentConversationEvent(m.convID, response)) {
			return msg.next
		}
		m.backgroundPrompts[key] = true
		m.enqueueInputConfirm(permission.inputID, toolConfirm(&pendingToolCall{Disclosure: permission.disclosure, Background: true, ToolUseID: permission.id, Name: permission.name, Args: permission.argsJSON, Permission: permission.tier, Destructive: permission.destructive}))
		return msg.next
	}
	if response.EventSequence == 0 {
		return msg.next
	}
	key := fmt.Sprintf("%s/%d", response.TurnEpoch, response.TurnGeneration)
	turn := m.backgroundTurns[key]
	if turn == nil {
		turn = &observedMainTurn{epoch: response.TurnEpoch, generation: response.TurnGeneration}
		m.backgroundTurns[key] = turn
	}
	if response.EventSequence <= turn.sequence {
		return msg.next
	}
	turn.sequence = response.EventSequence
	switch event.(type) {
	case subAgentEventMsg, taskChangeMsg, chatStatusMsg:
		// Child lifecycle has its own durable subscription. A background route must
		// not overwrite foreground model telemetry.
		return msg.next
	}
	// A restored final still advances the lease cursor. Check that cursor
	// first so a replay cannot discard the next reply's live mirrors.
	if response.PersistedTurnId != "" {
		for _, saved := range m.resumeTurns {
			if saved.ID == response.PersistedTurnId {
				if reply := turn.reply; reply != nil {
					remove := make(map[*Entry]bool)
					for _, entry := range reply.mirrors {
						remove[entry] = true
					}
					entries := m.mainChat().entries[:0]
					for _, entry := range m.mainChat().entries {
						if !remove[entry] {
							entries = append(entries, entry)
						}
					}
					m.mainChat().SetEntries(entries)
					turn.reply = nil
				}
				return msg.next
			}
		}
	}
	if turn.reply == nil {
		turn.reply = &observedMainReply{view: newChatView(m.styles, m.palette, m.root, m.home, m.mainChat().Width(), m.mainChat().Height())}
	}
	turn.reply.view.Apply(event)
	if _, done := event.(chatDoneMsg); done {
		m.finishObservedReply(turn)
	} else {
		m.mirrorObservedReply(turn.reply)
	}
	m.refreshViewport()
	return tea.Batch(msg.next, m.ensureAnimTick())
}
