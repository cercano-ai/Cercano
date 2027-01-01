package server

import (
	"context"
	"database/sql"
	"encoding/json"
	"errors"
	"fmt"

	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/llm"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/status"
)

// GetToolCall returns the full args and result body for one tool call in a
// conversation, looked up by tool_use_id. It reads content_json only (no side
// effects), and backs the CLI's lazy expand-on-click of a scrollback tool
// entry so large args/results are fetched on demand instead of streamed on
// every turn.
//
// found reports whether the tool_use block was located. Result may be empty
// even when found — the call can be in flight (tool_use persisted, tool_result
// not yet).
//
// A host without terminal ownership cannot verify control, so it refuses every caller.
// On a coexistence host only the attached terminal of the current owner may read,
// and only its own chat or that chat's sub-agents. Reply viewers are refused.
func (s *Server) GetToolCall(ctx context.Context, req *proto.GetToolCallRequest) (*proto.GetToolCallResponse, error) {
	store := s.toolSvc.GetToolCallStore()
	convID := req.GetConversationId()
	useID := req.GetToolUseId()
	if err := s.authorizeToolCallRead(ctx, store, convID); err != nil {
		return nil, err
	}
	if store == nil || convID == "" || useID == "" {
		return &proto.GetToolCallResponse{}, nil
	}
	out, err := findToolCall(ctx, store, convID, useID)
	if err != nil {
		return nil, err
	}
	// The caller may have lost the chat during the read.
	if err := s.authorizeSavedRead(ctx); err != nil {
		return nil, err
	}
	return out, nil
}

// findToolCall does no access check; GetToolCall authorizes the caller.
func findToolCall(ctx context.Context, store conversation.Store, convID, useID string) (*proto.GetToolCallResponse, error) {
	out := &proto.GetToolCallResponse{}
	turns, err := store.GetTurns(ctx, convID)
	if err != nil {
		return nil, fmt.Errorf("get turns: %w", err)
	}
	for _, t := range turns {
		if t.BlocksJSON == "" {
			continue
		}
		var blocks []llm.Block
		if json.Unmarshal([]byte(t.BlocksJSON), &blocks) != nil {
			continue
		}
		for _, b := range blocks {
			switch b.Type {
			case llm.BlockToolUse:
				if b.ToolUseID == useID {
					out.Found = true
					out.ToolName = b.ToolName
					out.ArgsJson = string(b.ToolInput)
				}
			case llm.BlockToolResult:
				if b.ToolUseRef == useID {
					out.Result = b.Content
					out.IsError = b.IsError
					out.StartLine = int32(b.StartLine)
				}
			}
		}
	}
	return out, nil
}

// authorizeToolCallRead never enrolls a terminal, observes a launch, or changes
// ownership. An unknown target is refused like an unrelated one.
func (s *Server) authorizeToolCallRead(ctx context.Context, store conversation.Store, target string) error {
	if s.coexistence == nil {
		return status.Error(codes.PermissionDenied, "this agent cannot verify control of the chat")
	}
	if len(metadata.ValueFromIncomingContext(ctx, "cercano-takeover-terminal")) != 0 {
		return status.Error(codes.InvalidArgument, "takeover not allowed")
	}
	if err := s.authorizeSavedRead(ctx); err != nil {
		return err
	}
	if store == nil || target == "" {
		return nil
	}
	// authorizeSavedRead accepted exactly one bound conversation.
	owner := metadata.ValueFromIncomingContext(ctx, "cercano-conversation-id")[0]
	denied := status.Error(codes.PermissionDenied, "tool call is not in the owned chat")
	seen := map[string]bool{}
	for id := target; id != owner; {
		if id == "" || seen[id] {
			return denied
		}
		seen[id] = true
		info, err := store.Get(ctx, id)
		if err != nil && !errors.Is(err, sql.ErrNoRows) {
			if ctx.Err() != nil {
				return status.FromContextError(ctx.Err()).Err()
			}
			return status.Error(codes.Internal, "tool call ownership unavailable")
		}
		if err != nil || info.Kind != "subagent" {
			return denied
		}
		id = info.ParentID
	}
	return nil
}
