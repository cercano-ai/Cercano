package persistence

import (
	"context"

	"cercano/source/server/internal/contextmeter"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/pkg/proto"
)

// The functions here serve saved history to readers who do not control the chat.
// They return message text only and never load the chat into the agent.

// messageRows keeps one row per turn, so page offsets match the owner's view.
// A turn with nothing to show becomes an empty row.
func messageRows(rows []conversation.Turn) []conversation.Turn {
	out := make([]conversation.Turn, len(rows))
	for i, t := range rows {
		out[i] = conversation.Turn{ID: t.ID, ConversationID: t.ConversationID, Role: t.Role,
			Content: conversation.MessageText(t), CreatedAt: t.CreatedAt}
	}
	return out
}

func messageHistory(ctx context.Context, store conversation.Store, id string) ([]conversation.Turn, error) {
	turns, err := store.GetTurns(ctx, id)
	if err != nil {
		return nil, err
	}
	return messageRows(reviewDisplayPage(turns, false)), nil
}

// ReadMessages is the message-only ResumeConversation.
func ReadMessages(ctx context.Context, store conversation.Store, id string) (*proto.ResumeConversationResponse, error) {
	turns, err := messageHistory(ctx, store, id)
	if err != nil {
		return nil, err
	}
	out := &proto.ResumeConversationResponse{}
	for _, t := range turns {
		out.Turns = append(out.Turns, persistedTurnProto(t))
	}
	return out, nil
}

// StreamMessages is the message-only StreamResumeConversation.
func StreamMessages(ctx context.Context, store conversation.Store, id string, send func(*proto.ResumeConversationChunk) error) error {
	turns, err := messageHistory(ctx, store, id)
	if err != nil {
		return err
	}
	return sendResumeTurnChunks(id, turns, resumeConversationChunkTargetBytes, send)
}

// StreamMessagesViewportFirst is the message-only paged read. It sends the same
// events as the owner's stream; hydration is complete at once because none happens.
func StreamMessagesViewportFirst(ctx context.Context, store conversation.Store, req *proto.ResumeConversationViewportFirstRequest, send func(*proto.ResumeConversationViewportFirstEvent) error) error {
	id := req.GetConversationId()
	tailTurns, olderTurns := int(req.GetTailTurns()), int(req.GetOlderChunkTurns())
	if tailTurns <= 0 {
		tailTurns = resumeViewportDefaultTailTurns
	}
	if olderTurns <= 0 {
		olderTurns = resumeViewportDefaultOlderChunk
	}
	tail, tailStart, total, err := store.GetTailTurns(ctx, id, tailTurns)
	if err != nil {
		return err
	}
	info, err := store.Get(ctx, id)
	if err != nil {
		return err
	}
	project := reviewPageProjector{store: store, id: id}
	sendPage := func(kind proto.ResumeConversationViewportFirstEvent_Kind, rows []conversation.Turn, start int, devWorkDir string) error {
		rows, err := project.page(ctx, rows, start)
		if err != nil {
			return err
		}
		event := resumeViewportEvent(kind, id, messageRows(rows), start, total)
		event.DevWorkDir = devWorkDir
		return send(event)
	}
	if err := sendPage(proto.ResumeConversationViewportFirstEvent_TAIL, tail, tailStart, info.DevWorkDir); err != nil {
		return err
	}
	if err := send(resumeViewportEvent(proto.ResumeConversationViewportFirstEvent_HYDRATION_COMPLETE, id, nil, tailStart, total)); err != nil {
		return err
	}
	for before := tailStart; before > 0; {
		start := max(0, before-olderTurns)
		page, err := store.GetTurnPage(ctx, id, start, before-start)
		if err != nil {
			return err
		}
		if err := sendPage(proto.ResumeConversationViewportFirstEvent_OLDER, page, start, ""); err != nil {
			return err
		}
		before = start
	}
	return send(resumeViewportEvent(proto.ResumeConversationViewportFirstEvent_BACKFILL_COMPLETE, id, nil, 0, total))
}

// ReadMessageTurns is the message-only GetConversationTurns. It has no paging, so
// turns with nothing to show are left out. Token estimates cover only shown text.
func ReadMessageTurns(ctx context.Context, store conversation.Store, id string) (*proto.GetConversationTurnsResponse, error) {
	turns, err := messageHistory(ctx, store, id)
	if err != nil {
		return nil, err
	}
	out := &proto.GetConversationTurnsResponse{}
	tok := contextmeter.Default()
	for _, t := range turns {
		if t.Content != "" {
			out.Turns = append(out.Turns, ContextTurnView(t, tok))
		}
	}
	return out, nil
}
