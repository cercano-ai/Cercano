package server

import (
	"context"
	"encoding/json"
	"fmt"
	"strings"

	"cercano/source/server/internal/chatroute"
	"cercano/source/server/internal/cloudcatalog"
	"cercano/source/server/internal/conversation"
	persistsvc "cercano/source/server/internal/hostsvc/persistence"
	"cercano/source/server/pkg/config"
	"cercano/source/server/pkg/proto"
)

func (s *Server) sessionModel(ctx context.Context, convID string, req chatroute.Request) (chatroute.Status, error) {
	return s.sessionModelWithWriter(ctx, convID, req, writeSessionChatRoute)
}

type routeWriter func(context.Context, chatroute.Store, string, *chatroute.Route) error

func (s *Server) sessionModelWithWriter(ctx context.Context, convID string, req chatroute.Request, write routeWriter) (chatroute.Status, error) {
	store, ok := s.persistSvc.Store().(chatroute.Store)
	if !ok {
		return chatroute.Status{}, fmt.Errorf("session model persistence unavailable")
	}
	if convID == "" {
		return chatroute.Status{}, fmt.Errorf("conversation id required")
	}
	if req.Action == "" {
		req.Action = "status"
	}
	// Tier choices are resolved on the server, never guessed by the client.
	if req.Action == "tier" {
		quality := config.CostTier(req.Model)
		if quality != config.CostPremium && quality != config.CostStandard && quality != config.CostEconomy {
			return chatroute.Status{}, fmt.Errorf("unknown chat quality %q", req.Model)
		}
		current, err := store.ChatRoute(ctx, convID)
		if err != nil {
			return chatroute.Status{}, err
		}
		if current != nil && current.Tier != "" {
			// An unresolvable followed tier must not block choosing another one.
			current, _ = s.resolveFollowedTier(current)
		}
		route := sessionTierRoute(s.cfgSvc.Get(), s.openModels.Model, current)
		if req.Profile != "" {
			route.Profile = req.Profile
		}
		profile, ok := s.cfgSvc.Get().Profile(route.Profile)
		if !ok {
			return chatroute.Status{}, fmt.Errorf("no saved cloud profile for session tier")
		}
		model := s.cfgSvc.Get().ModelProfiles.ResolveCloudModelForTier(profile, quality.CapabilityTier())
		if model == "" {
			return chatroute.Status{}, fmt.Errorf("%s tier has no configured model for %s", quality, profile.Name)
		}
		req = chatroute.Request{Action: "set", Profile: profile.Name, Model: model}
	}
	switch req.Action {
	case "models":
		if strings.TrimSpace(req.Profile) == "" || req.Model != "" {
			return chatroute.Status{}, fmt.Errorf("models requires a saved profile name and no model")
		}
		catalog, err := s.ListCloudProfileModels(ctx, &proto.ListCloudProfileModelsRequest{ProfileName: req.Profile})
		if err != nil {
			return chatroute.Status{}, err
		}
		if catalog.GetError() != "" {
			return chatroute.Status{}, fmt.Errorf("model catalog: %s", catalog.GetError())
		}
		result, err := s.sessionModel(ctx, convID, chatroute.Request{Action: "status"})
		if err != nil {
			return chatroute.Status{}, err
		}
		result.Note = "Available model IDs for " + req.Profile + ". No routing changes made."
		for _, m := range catalog.Models {
			result.Models = append(result.Models, chatroute.Model{ID: m.GetId(), Name: m.GetDisplayName()})
		}
		return result, nil
	case "set":
		route := chatroute.Route{Profile: strings.TrimSpace(req.Profile), Model: strings.TrimSpace(req.Model)}
		resolver, ok := s.providerSvc.(chatroute.Resolver)
		if !ok {
			return chatroute.Status{}, fmt.Errorf("session model routing unavailable")
		}
		if err := s.validateMistralSelection(ctx, route.Profile, route.Model); err != nil {
			return chatroute.Status{}, err
		}
		if _, err := resolver.ResolveChatRoute(ctx, route); err != nil {
			return chatroute.Status{}, err
		}
		if err := write(ctx, store, convID, &route); err != nil {
			return chatroute.Status{}, err
		}
	case "follow":
		if req.Profile != "" {
			return chatroute.Status{}, fmt.Errorf("follow takes a tier and no profile")
		}
		followed := &chatroute.Route{Tier: req.Model}
		route, err := s.resolveFollowedTier(followed)
		if err != nil {
			return chatroute.Status{}, err
		}
		resolver, ok := s.providerSvc.(chatroute.Resolver)
		if !ok {
			return chatroute.Status{}, fmt.Errorf("session model routing unavailable")
		}
		if err := s.validateMistralSelection(ctx, route.Profile, route.Model); err != nil {
			return chatroute.Status{}, err
		}
		if _, err := resolver.ResolveChatRoute(ctx, *route); err != nil {
			return chatroute.Status{}, err
		}
		if err := write(ctx, store, convID, followed); err != nil {
			return chatroute.Status{}, err
		}
	case "clear", "status":
		if req.Profile != "" || req.Model != "" {
			return chatroute.Status{}, fmt.Errorf("profile/model are only valid for set")
		}
		if req.Action == "clear" {
			if err := write(ctx, store, convID, nil); err != nil {
				return chatroute.Status{}, err
			}
		}
	default:
		return chatroute.Status{}, fmt.Errorf("unknown session model action %q (want status, models, set, tier, follow, clear)", req.Action)
	}
	route, err := store.ChatRoute(ctx, convID)
	if err != nil {
		return chatroute.Status{}, err
	}
	var unresolved error
	following := ""
	if route != nil && route.Tier != "" {
		following = route.Tier
		resolved, err := s.resolveFollowedTier(route)
		if unresolved = err; err == nil {
			resolved.Tier = following
			route = resolved
		}
	}
	result := chatroute.Status{Override: route, Note: "Normal main-chat routing. Changes apply to the next message; delegation and background routing are unchanged."}
	if route != nil {
		result.Note = "Session main-chat override; applies to the next message and persists on resume. No fallback. Delegation and background routing are unchanged. Model availability is checked by the provider on the next request."
	}
	if following != "" {
		result.Note = "Main chat follows the " + following + " tier settings, starting with the next message. No fallback. Delegation and background routing are unchanged."
	}
	if unresolved != nil {
		result.Note = unresolved.Error()
	}
	cfg := s.cfgSvc.Get()
	result.Default, result.ConfiguredTiers = configuredChatRoutes(cfg, s.openModels.Model)
	effective := sessionTierRoute(cfg, s.openModels.Model, route)
	if effective.Profile == config.ProfileNameLocal {
		result.Effective = &effective
	} else if p, ok := cfg.Profile(effective.Profile); ok {
		result.Effective = &effective
		for _, q := range []config.CostTier{config.CostPremium, config.CostStandard, config.CostEconomy} {
			result.Tiers = append(result.Tiers, chatroute.TierChoice{Tier: string(q), Model: cfg.ModelProfiles.ResolveCloudModelForTier(p, q.CapabilityTier())})
		}
	}
	if result.Effective != nil {
		result.Effective.Tier = "" // The tier belongs to the override.
	}
	for _, p := range cfg.CloudProfiles {
		result.Profiles = append(result.Profiles, chatroute.Profile{Name: p.Name, Provider: p.Provider, Label: providerLabel(p), DisplayName: p.Label, Model: cfg.ModelProfiles.ResolveCloudModelForTier(p, cfg.TaskAssignment(config.TaskChat).Quality.CapabilityTier())})
	}
	return result, nil
}

func writeSessionChatRoute(ctx context.Context, store chatroute.Store, id string, route *chatroute.Route) error {
	a := conversation.ForegroundAccount(ctx)
	if a == nil {
		// Non-scoped callers retain the mutation-error recorder.
		err := store.SetChatRoute(ctx, id, route)
		if conversation.IsMutationFailure(err) {
			persistsvc.ReportWriteFailure(ctx, err)
		}
		return err
	}

	// A refusal before entry was never a route write. Once an attempt enters
	// storage, retain the existing fail-closed policy for a failed mutation.
	const policy = conversation.AbandonBeforeEntry
	record, err := a.BeginWrite(policy)
	if err != nil {
		a.Fail(err)
		return err
	}
	var result conversation.StorageResult
	if v, ok := store.(interface {
		SetChatRouteResult(context.Context, string, *chatroute.Route) conversation.StorageResult
	}); ok {
		result = v.SetChatRouteResult(ctx, id, route)
	} else {
		result = conversation.NewStorageResult(conversation.OutcomeUnknown, store.SetChatRoute(ctx, id, route))
	}
	if recordErr := record(result); recordErr != nil {
		a.Fail(recordErr)
		if result.Err != nil {
			return result.Err
		}
		return recordErr
	}
	disposition := policy.Disposition(result)
	err = result.Err
	if err == nil && (disposition == conversation.WriteUncertain || disposition == conversation.WritePending) {
		err = fmt.Errorf("session model route write is not confirmed")
	}
	if err != nil && disposition != conversation.WriteAbandoned {
		// Gate dependent success without creating another write obligation.
		a.Fail(err)
	}
	return err
}

// SessionModel is a direct user control, usable even when the selected model is
// unavailable. Agent-initiated changes use the permission-gated capability.
func (s *Server) SessionModel(ctx context.Context, req *proto.SessionModelRequest) (*proto.SessionModelResponse, error) {
	if s.persistSvc.Store() == nil {
		return nil, fmt.Errorf("session model persistence unavailable")
	}
	// CLI sessions may not have sent their first message yet.
	if req.GetConversationId() == "" {
		return nil, fmt.Errorf("conversation id required")
	}
	if req.GetAction() == "set" || req.GetAction() == "tier" || req.GetAction() == "follow" {
		if err := s.persistSvc.Store().EnsureConversation(ctx, req.GetConversationId(), req.GetWorkDir(), ""); err != nil {
			return nil, err
		}
	}
	result, err := s.sessionModel(ctx, req.GetConversationId(), chatroute.Request{Action: req.GetAction(), Profile: req.GetProfile(), Model: req.GetModel()})
	if err != nil {
		return nil, err
	}
	data, err := json.Marshal(result)
	if err != nil {
		return nil, err
	}
	return &proto.SessionModelResponse{ResultJson: data, SupportsOwnedChange: s.coexistence != nil}, nil
}

// resolveFollowedTier turns a followed tier into an exact route using the
// current settings. Other routes pass through. There is no fallback: a tier
// that no longer resolves is an error the user can act on.
func (s *Server) resolveFollowedTier(route *chatroute.Route) (*chatroute.Route, error) {
	if route == nil || route.Tier == "" {
		return route, nil
	}
	_, tiers := configuredChatRoutes(s.cfgSvc.Get(), s.openModels.Model)
	for _, t := range tiers {
		if t.Tier == route.Tier {
			return &chatroute.Route{Profile: t.Profile, Model: t.Model}, nil
		}
	}
	return nil, fmt.Errorf("the %s tier has no cloud model configured for main chat; choose another chat model", route.Tier)
}

// configuredChatRoutes reports what the settings select for main chat, following
// destination redirects as the router does. The local runtime cannot be a
// session override, so it yields a default but no tiers.
func configuredChatRoutes(cfg config.Config, openModelFor func(config.Tier) string) (*chatroute.ConfiguredRoute, []chatroute.ConfiguredRoute) {
	tiers := []chatroute.ConfiguredRoute{}
	assignment := cfg.TaskAssignment(config.TaskChat)
	destination, err := cfg.ResolveDestination(assignment.Destination)
	if err != nil {
		return nil, tiers
	}
	name, _ := cfg.DestinationProfiles(destination)
	if destination == config.DestinationLocal || name == config.ProfileNameLocal || (name == "" && destination == config.DestinationPrimary) {
		return &chatroute.ConfiguredRoute{Profile: config.ProfileNameLocal, Provider: "Local", Model: openModelFor(assignment.Quality.CapabilityTier())}, tiers
	}
	p, ok := cfg.Profile(name)
	if !ok {
		return nil, tiers
	}
	route := chatroute.ConfiguredRoute{Profile: p.Name, Provider: providerLabel(p)}
	for _, q := range []config.CostTier{config.CostPremium, config.CostStandard, config.CostEconomy} {
		if model := cfg.ModelProfiles.ResolveCloudModelForTier(p, q.CapabilityTier()); model != "" {
			tier := route
			tier.Tier, tier.Model = string(q), model
			tiers = append(tiers, tier)
		}
	}
	route.Model = cfg.ModelProfiles.ResolveCloudModelForTier(p, assignment.Quality.CapabilityTier())
	return &route, tiers
}

func providerLabel(p config.CloudProfile) string {
	id := cloudcatalog.ProviderIDFor(cloudcatalog.ProfileRef{Name: p.Name, Flavor: p.Flavor, Backend: p.Backend, BaseURL: p.BaseURL, Route: p.Route})
	if id == "" {
		id = p.Provider
	}
	if id == "" {
		return p.Name
	}
	return cloudcatalog.DisplayName(id)
}

func sessionTierRoute(cfg config.Config, openModelFor func(config.Tier) string, override *chatroute.Route) chatroute.Route {
	if override != nil {
		return *override
	}
	assignment := cfg.TaskAssignment(config.TaskChat)
	name, _ := cfg.DestinationProfiles(assignment.Destination)
	if name == "" {
		name = cfg.ActiveCloudProfile
	}
	if name == config.ProfileNameLocal {
		// The reserved local profile rides the open runtime's per-tier models.
		return chatroute.Route{Profile: name, Model: openModelFor(assignment.Quality.CapabilityTier())}
	}
	p, ok := cfg.Profile(name)
	if !ok {
		return chatroute.Route{}
	}
	return chatroute.Route{Profile: name, Model: cfg.ModelProfiles.ResolveCloudModelForTier(p, assignment.Quality.CapabilityTier())}
}
