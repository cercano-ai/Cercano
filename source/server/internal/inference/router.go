package inference

import (
	"context"
	"fmt"

	v1 "github.com/bryancostanich/Cercano/source/enterpriseapi/v1"

	"cercano/source/server/pkg/config"
)

// Role selects which class of work the placement serves. Placement itself is
// governed purely by the configured provider set — the primary cloud chain
// when a cloud profile is active, the local runtime otherwise, with the
// provider set's own chain handling failure. Role still labels the work class
// and drives tier defaults at the dispatch layer.
type Role int

const (
	RoleMain   Role = iota // main agentic work
	RoleCoproc             // co-processor / one-shot work
)

// Tiers holds the candidate inference providers; either may be nil/absent.
type Tiers struct {
	// ManagedRoute binds one approved identity without inheriting personal fallbacks.
	ManagedRoute func(context.Context, v1.Route, config.Destination) (Candidate, error)
	// DeveloperConfig is the same immutable personal snapshot as this graph. Only
	// administrator-unlocked preferences may be read from it by managed routing.
	DeveloperConfig *config.Config
	// WrapManagedMain preserves the host main-call usage recorder. Worker calls
	// use their existing per-attempt accounting transport instead.
	WrapManagedMain func(Provider, bool) Provider
	// ModelFor is frozen with task assignments in the candidate graph.
	ModelFor  func(Selection, config.Tier) string
	OpenReady func(string) bool
	// ResolveDestination is captured with TaskFor from the same routing graph.
	ResolveDestination func(config.Destination) (config.Destination, error)
	TaskFor            func(config.Task) config.TaskAssignment
	Cloud              Provider
	Open               Provider
	Destinations       map[config.Destination]Candidate
}

// Candidate retains logical profile identity separately from physical placement.
type Candidate struct {
	Provider           Provider
	Profile            string
	IsCloud            bool
	SourceConnectionID string
}

// Selection is the resolved provider for a unit of work.
type Selection struct {
	// PolicyDestination is the final logical route before Primary placement.
	PolicyDestination config.Destination
	Provider          Provider
	Destination       config.Destination
	Profile           string
	IsCloud           bool
	FellBack          bool
	Notice            string
}

// Router selects an inference provider from the configured provider set.
// It knows placement policy only; backend names stay at assembly.
type Router struct {
	Tiers Tiers
}

// Select resolves a provider for role-classified work from the configured
// provider set. Local-classified work prefers the local runtime when it is
// part of the set and crosses to the primary cloud chain when the runtime is
// absent or unavailable; the set's own chain handles failure.
func (r Router) Select(role Role) (Selection, error) {
	label := "main"
	if role == RoleCoproc {
		label = "co-processor"
	}
	if r.Tiers.Open != nil && r.Tiers.Open.Name() != "NONE" {
		return Selection{Provider: r.Tiers.Open, IsCloud: false}, nil
	}
	if r.Tiers.Cloud != nil && r.Tiers.Cloud.Name() != "NONE" {
		return Selection{
			Provider: r.Tiers.Cloud,
			IsCloud:  true,
			FellBack: true,
			Notice:   fmt.Sprintf("local runtime unavailable — ran on %s (%s work)", r.Tiers.Cloud.Name(), label),
		}, nil
	}
	return Selection{}, fmt.Errorf("no provider available for %s work", label)
}

// Select is a convenience wrapper for one-shot callers.
func Select(role Role, tiers Tiers) (Selection, error) {
	return Router{Tiers: tiers}.Select(role)
}

// SelectDestination never treats Primary backup as Secondary. Explicit Secondary
// has no cross-destination fallback. Primary resolves from the configured
// provider set: the primary cloud chain when it is real, the local runtime
// otherwise, with the set's own chain handling failure.
func SelectDestination(destination config.Destination, tiers Tiers) (Selection, error) {
	if tiers.ResolveDestination != nil {
		final, err := tiers.ResolveDestination(destination)
		if err != nil {
			return Selection{}, err
		}
		destination = final
	}
	if destination == config.DestinationPrimary {
		selected, err := selectPrimary(tiers)
		if err != nil {
			return Selection{}, err
		}
		selected.PolicyDestination = destination
		selected.Destination = config.DestinationLocal
		if selected.IsCloud {
			selected.Destination = destination
			if candidate, ok := tiers.Destinations[destination]; ok {
				selected.Profile = candidate.Profile
			}
		}
		return selected, nil
	}
	var candidate Candidate
	switch destination {
	case config.DestinationLocal:
		candidate = Candidate{Provider: tiers.Open}
	case config.DestinationSecondary:
		candidate = tiers.Destinations[destination]
	default:
		return Selection{}, fmt.Errorf("unknown destination %q", destination)
	}
	if candidate.Provider == nil || candidate.Provider.Name() == "NONE" {
		return Selection{}, fmt.Errorf("destination %s unavailable", destination)
	}
	return Selection{PolicyDestination: destination, Provider: candidate.Provider, Destination: destination, Profile: candidate.Profile, IsCloud: candidate.IsCloud}, nil
}

// primaryChainConfigured reports whether a primary cloud chain is part of the
// configured provider set: either a real cloud candidate is registered in the
// primary chain, or a cloud profile is configured for the primary destination.
// A bare tiers.Cloud candidate alone is availability, not configuration — it
// stays eligible as the local→cloud failover target (see dispatch's
// startupFallback) without making the set cloud-first.
// Graphs without a developer snapshot (tests, legacy wiring) default to a
// cloud-configured primary chain, matching the retired cloud-first default.
func primaryChainConfigured(tiers Tiers) bool {
	if tiers.DeveloperConfig == nil {
		return true
	}
	if cand, ok := tiers.Destinations[config.DestinationPrimary]; ok &&
		cand.Provider != nil && cand.Provider.Name() != "NONE" {
		return true
	}
	preferred, backup := tiers.DeveloperConfig.DestinationProfiles(config.DestinationPrimary)
	return preferred != "" || backup != ""
}

// selectPrimary picks the primary placement from the provider set alone. When
// the set includes a primary cloud chain it serves first and the local runtime
// covers its failure; when the set has no cloud entry the local runtime is the
// configured primary placement (not a fallback). No mode/knob participates;
// the set's own chain handles failure.
func selectPrimary(tiers Tiers) (Selection, error) {
	if !primaryChainConfigured(tiers) {
		if tiers.Open != nil && tiers.Open.Name() != "NONE" {
			return Selection{Provider: tiers.Open, IsCloud: false}, nil
		}
		return Selection{}, fmt.Errorf("no primary provider available for main work")
	}
	if tiers.Cloud != nil && tiers.Cloud.Name() != "NONE" {
		return Selection{Provider: tiers.Cloud, IsCloud: true}, nil
	}
	if tiers.Open != nil && tiers.Open.Name() != "NONE" {
		return Selection{
			Provider: tiers.Open,
			IsCloud:  false,
			FellBack: true,
			Notice:   fmt.Sprintf("primary cloud unavailable — ran on %s (main work)", tiers.Open.Name()),
		}, nil
	}
	return Selection{}, fmt.Errorf("no primary provider available for main work")
}
