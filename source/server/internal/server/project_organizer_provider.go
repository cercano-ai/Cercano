package server

import (
	"context"
	"fmt"
	"strings"
	"unicode/utf8"

	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/managedrouting"
	"cercano/source/server/internal/projectorganizer"
	"cercano/source/server/pkg/config"
)

// Output bound for one organizer completion when the request names none.
const (
	organizerDefaultOutputBytes = 16 << 10
	organizerMaxOutputBytes     = 64 << 10
)

// organizerTextProvider returns a tool-free TextProvider bound to the saved
// Project organizer task route. The route is resolved on every call from the
// same immutable candidate graph as task dispatch, so saved assignments,
// global redirects and managed policy apply exactly as they do for other
// background tasks. Foreground chat selection never participates. Nothing
// here logs or records prompts, data, responses or transcripts, and every
// route failure is reported as projectorganizer.ErrRouteUnavailable without
// wrapping provider detail.
func (s *Server) organizerTextProvider(ctx context.Context) projectorganizer.TextProvider {
	_ = ctx // resolution is per call; the caller's ctx scopes each Complete.
	return projectorganizer.TextProviderFunc(func(ctx context.Context, req projectorganizer.Request) (string, error) {
		return s.completeOrganizer(ctx, req)
	})
}

func (s *Server) completeOrganizer(ctx context.Context, req projectorganizer.Request) (string, error) {
	if err := ctx.Err(); err != nil {
		return "", err
	}
	if s == nil || s.providerSvc == nil {
		return "", projectorganizer.ErrRouteUnavailable
	}
	provider, model, tier, err := s.selectOrganizerRoute(ctx)
	if err != nil || provider == nil {
		return "", projectorganizer.ErrRouteUnavailable
	}
	maxBytes := req.MaxOutputBytes
	if maxBytes <= 0 {
		maxBytes = organizerDefaultOutputBytes
	}
	if maxBytes > organizerMaxOutputBytes {
		maxBytes = organizerMaxOutputBytes
	}
	// Roughly one token per 3 bytes of JSON, with a small floor.
	maxTokens := maxBytes/3 + 64
	zero := 0.0
	resp, err := provider.Chat(ctx, llm.ChatRequest{
		Model:           model,
		Tier:            tier,
		System:          req.Instructions,
		Messages:        []llm.Message{{Role: llm.RoleUser, Blocks: []llm.Block{{Type: llm.BlockText, Text: req.Data}}}},
		Tools:           nil, // tool-free: no tools, no tool choice
		MaxTokens:       maxTokens,
		Temperature:     &zero,
		DisableThinking: true,
	})
	if err != nil {
		if cerr := ctx.Err(); cerr != nil {
			return "", cerr
		}
		// Fixed text: never wrap provider errors, which may echo request data.
		return "", fmt.Errorf("project organizer: completion failed")
	}
	var sb strings.Builder
	for _, b := range resp.Blocks {
		if b.Type != llm.BlockText {
			continue
		}
		sb.WriteString(b.Text)
		if sb.Len() > maxBytes {
			break
		}
	}
	out := sb.String()
	if len(out) > maxBytes {
		out = out[:maxBytes]
		for !utf8.ValidString(out) && len(out) > 0 {
			out = out[:len(out)-1]
		}
	}
	return out, nil
}

// selectOrganizerRoute mirrors the Compaction/recap selection for
// TaskProjectOrganizer: managed plan first (no personal fallback when
// managed), otherwise the graph's saved task assignment through
// SelectDestination, which follows global redirects.
func (s *Server) selectOrganizerRoute(ctx context.Context) (inference.Provider, string, string, error) {
	task := config.TaskProjectOrganizer
	tiers := s.DispatchCandidates()
	ctx = managedrouting.PinCandidates(ctx, tiers)
	selected, assignment, model, managed, err := managedrouting.Select(ctx, task, tiers, managedrouting.Request{})
	if managed {
		if err != nil {
			return nil, "", "", err
		}
		return selected.Provider, model, string(assignment.Quality.CapabilityTier()), nil
	}
	if tiers.TaskFor != nil {
		assignment = tiers.TaskFor(task)
	} else {
		assignment = s.cfgSvc.Get().TaskAssignment(task)
	}
	if assignment.Destination == "" {
		return nil, "", "", fmt.Errorf("project organizer: no route")
	}
	tier := assignment.Quality.CapabilityTier()
	selected, err = inference.SelectDestination(assignment.Destination, tiers)
	if err != nil {
		return nil, "", "", err
	}
	model = ""
	if tiers.ModelFor != nil {
		model = tiers.ModelFor(selected, tier)
	}
	if !selected.IsCloud && tiers.OpenReady != nil && !tiers.OpenReady(model) {
		return nil, "", "", fmt.Errorf("project organizer: local model not ready")
	}
	provider := inference.WithTaskRoute(selected.Provider, task, assignment, selected.PolicyDestination, model)
	return provider, model, string(tier), nil
}
