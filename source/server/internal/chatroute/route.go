// Package chatroute defines a conversation-scoped, explicit main-chat target.
// It never changes task-routing defaults or delegated/background work.
package chatroute

import (
	"context"
	"fmt"
	"strings"

	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/inference/profilechain"
	"cercano/source/server/pkg/config"
)

// Route is an exact profile and model, or a followed quality tier. A stored
// followed tier has only Tier: the server resolves its profile and model from
// the current settings when each turn starts.
type Route struct {
	Profile string `json:"profile"`
	Model   string `json:"model"`
	Tier    string `json:"tier,omitempty"`
}

type Request struct {
	Action  string `json:"action"`
	Profile string `json:"profile,omitempty"`
	Model   string `json:"model,omitempty"`
}

type Profile struct {
	Name     string `json:"name"`
	Provider string `json:"provider"`
	Model    string `json:"configured_model"`
	Label    string `json:"provider_label"`
	// DisplayName is the user-chosen account name, when one is set.
	DisplayName string `json:"display_name,omitempty"`
}

// ConfiguredRoute is what the saved settings select, ignoring any override.
type ConfiguredRoute struct {
	Tier     string `json:"tier,omitempty"`
	Profile  string `json:"profile"`
	Provider string `json:"provider"` // display label
	Model    string `json:"model"`
}

type Model struct {
	ID   string `json:"id"`
	Name string `json:"name"`
}

type TierChoice struct {
	Tier  string `json:"tier"`
	Model string `json:"model"`
}

type Status struct {
	Effective *Route       `json:"effective,omitempty"`
	Tiers     []TierChoice `json:"tiers,omitempty"`
	Models    []Model      `json:"models,omitempty"`
	Override  *Route       `json:"override"`
	Profiles  []Profile    `json:"profiles,omitempty"`
	Note      string       `json:"note"`
	// Default is the route used with no override.
	Default *ConfiguredRoute `json:"default,omitempty"`
	// ConfiguredTiers are the tiers "follow" accepts. Its presence, even when
	// empty, tells a client that this agent supports following a tier.
	ConfiguredTiers []ConfiguredRoute `json:"configured_tiers"`
}

type Control func(context.Context, string, Request) (Status, error)

type Store interface {
	ChatRoute(context.Context, string) (*Route, error)
	SetChatRoute(context.Context, string, *Route) error
}

type Resolver interface {
	ResolveChatRoute(context.Context, Route) (inference.Provider, error)
}

// ProfileFor validates the explicit target without changing the saved profile.
// An explicit cloud choice requires a configured cloud profile in the provider
// set; a host with no cloud profile at all has no session chat override.
func ProfileFor(cfg config.Config, route Route) (config.CloudProfile, error) {
	if len(cfg.CloudProfiles) == 0 {
		return config.CloudProfile{}, fmt.Errorf("session chat override requires a configured cloud profile")
	}
	if strings.TrimSpace(route.Profile) == "" || strings.TrimSpace(route.Model) == "" {
		return config.CloudProfile{}, fmt.Errorf("session chat override requires a saved profile name and exact model ID")
	}
	p, ok := cfg.Profile(route.Profile)
	if !ok {
		return config.CloudProfile{}, fmt.Errorf("cloud profile %q not found", route.Profile)
	}
	p.Model = route.Model
	return p, nil
}

// Build constructs one provider, not a profile backup chain, and pins its model.
func Build(cfg config.Config, route Route, build func(config.CloudProfile) (inference.Provider, error)) (inference.Provider, error) {
	p, err := ProfileFor(cfg, route)
	if err != nil {
		return nil, err
	}
	provider, err := build(p)
	if err != nil {
		return nil, fmt.Errorf("session chat override %s / %s: %w", route.Profile, route.Model, err)
	}
	provider = profilechain.BindAccount(provider, route.Profile, string(config.DestinationPrimary))
	assignment := cfg.TaskAssignment(config.TaskChat)
	return inference.WithTaskRoute(provider, config.TaskChat, assignment, config.DestinationPrimary, route.Model), nil
}
