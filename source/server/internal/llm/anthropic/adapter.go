package anthropic

import (
	"encoding/json"
	"fmt"

	sdk "github.com/anthropics/anthropic-sdk-go"

	"cercano/source/server/internal/llm"
)

// blockToSDK translates one internal block to the SDK union. ok=false means
// the block has no Anthropic representation — e.g. reasoning blocks recorded
// while the conversation ran on another provider — and must be skipped: the
// zero-value union marshals to a JSON null, which the Messages API rejects.
func blockToSDK(b llm.Block) (sdk.ContentBlockParamUnion, bool) {
	switch b.Type {
	case llm.BlockText:
		return sdk.NewTextBlock(b.Text), true
	case llm.BlockToolUse:
		return sdk.NewToolUseBlock(b.ToolUseID, b.ToolInput, b.ToolName), true
	case llm.BlockToolResult:
		return sdk.NewToolResultBlock(b.ToolUseRef, b.Content, b.IsError), true
	case llm.BlockImage:
		if b.ImageURL != "" {
			return sdk.NewImageBlock(sdk.URLImageSourceParam{URL: b.ImageURL}), true
		}
		return sdk.NewImageBlockBase64(b.MediaType, b.ImageData), true
	}
	return sdk.ContentBlockParamUnion{}, false
}

func blockFromSDK(in sdk.ContentBlockUnion) llm.Block {
	switch in.Type {
	case "text":
		return llm.Block{Type: llm.BlockText, Text: in.Text}
	case "tool_use":
		return llm.Block{
			Type:      llm.BlockToolUse,
			ToolUseID: in.ID,
			ToolName:  in.Name,
			ToolInput: in.Input,
		}
	}
	return llm.Block{}
}

// userBlocksToSDK converts a user message's blocks, normalizing them to the
// Messages API's tool_result rules: every tool_result must come FIRST in the
// content array, and an image belonging to a tool result goes NESTED inside
// that tool_result's content, never beside it as a sibling block. The tool
// loop emits image-bearing results as siblings ([result A, image A, result B,
// image B]); with two parallel image tools the second result then sits behind
// the first image, and the API rejects the whole request with "`tool_use` ids
// were found without `tool_result` blocks immediately after". Normalizing at
// the adapter heals replayed histories that were persisted in sibling order.
// A message with no tool_result keeps its block order untouched.
// https://platform.claude.com/docs/en/agents-and-tools/tool-use/handle-tool-calls
func userBlocksToSDK(in []llm.Block) []sdk.ContentBlockParamUnion {
	hasResult := false
	for _, b := range in {
		if b.Type == llm.BlockToolResult {
			hasResult = true
			break
		}
	}
	if !hasResult {
		blocks := make([]sdk.ContentBlockParamUnion, 0, len(in))
		for _, b := range in {
			if sb, ok := blockToSDK(b); ok {
				blocks = append(blocks, sb)
			}
		}
		return blocks
	}
	var results, rest []sdk.ContentBlockParamUnion
	// current is the tool_result that a following image block belongs to; any
	// other block type ends the run, so an unrelated image never nests.
	var current *sdk.ToolResultBlockParam
	for _, b := range in {
		switch b.Type {
		case llm.BlockToolResult:
			tb := &sdk.ToolResultBlockParam{
				ToolUseID: b.ToolUseRef,
				IsError:   sdk.Bool(b.IsError),
				Content:   []sdk.ToolResultBlockParamContentUnion{{OfText: &sdk.TextBlockParam{Text: b.Content}}},
			}
			results = append(results, sdk.ContentBlockParamUnion{OfToolResult: tb})
			current = tb
		case llm.BlockImage:
			if current != nil {
				current.Content = append(current.Content, toolResultImage(b))
				continue
			}
			if sb, ok := blockToSDK(b); ok {
				rest = append(rest, sb)
			}
		default:
			current = nil
			if sb, ok := blockToSDK(b); ok {
				rest = append(rest, sb)
			}
		}
	}
	return append(results, rest...)
}

// toolResultImage renders an image block as nested tool_result content.
func toolResultImage(b llm.Block) sdk.ToolResultBlockParamContentUnion {
	if b.ImageURL != "" {
		return sdk.ToolResultBlockParamContentUnion{OfImage: &sdk.ImageBlockParam{
			Source: sdk.ImageBlockParamSourceUnion{OfURL: &sdk.URLImageSourceParam{URL: b.ImageURL}},
		}}
	}
	return sdk.ToolResultBlockParamContentUnion{OfImage: &sdk.ImageBlockParam{
		Source: sdk.ImageBlockParamSourceUnion{OfBase64: &sdk.Base64ImageSourceParam{
			Data:      b.ImageData,
			MediaType: sdk.Base64ImageSourceMediaType(b.MediaType),
		}},
	}}
}

func messagesToSDK(msgs []llm.Message) []sdk.MessageParam {
	out := make([]sdk.MessageParam, 0, len(msgs))
	for _, m := range msgs {
		var blocks []sdk.ContentBlockParamUnion
		if m.Role == llm.RoleUser {
			blocks = userBlocksToSDK(m.Blocks)
		} else {
			blocks = make([]sdk.ContentBlockParamUnion, 0, len(m.Blocks))
			for _, b := range m.Blocks {
				if sb, ok := blockToSDK(b); ok {
					blocks = append(blocks, sb)
				}
			}
		}
		// A message whose blocks were all skipped must be dropped whole:
		// the Messages API rejects empty content arrays.
		if len(blocks) == 0 {
			continue
		}
		switch m.Role {
		case llm.RoleUser:
			out = append(out, sdk.NewUserMessage(blocks...))
		case llm.RoleAssistant:
			out = append(out, sdk.NewAssistantMessage(blocks...))
		}
	}
	return out
}

func toolsToSDK(tools []llm.Tool) []sdk.ToolUnionParam {
	out := make([]sdk.ToolUnionParam, 0, len(tools))
	for _, t := range tools {
		var schema map[string]any
		if err := json.Unmarshal(t.Schema, &schema); err != nil {
			panic(fmt.Sprintf("anthropic: tool %q has invalid JSON schema: %v", t.Name, err))
		}
		schemaParam := sdk.ToolInputSchemaParam{
			Properties: schema["properties"],
		}
		if req, ok := schema["required"].([]any); ok {
			for _, r := range req {
				if s, ok := r.(string); ok {
					schemaParam.Required = append(schemaParam.Required, s)
				}
			}
		}
		out = append(out, sdk.ToolUnionParam{
			OfTool: &sdk.ToolParam{
				Name:        t.Name,
				Description: sdk.String(t.Description),
				InputSchema: schemaParam,
			},
		})
	}
	return out
}
