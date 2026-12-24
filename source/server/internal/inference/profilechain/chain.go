// Package profilechain assembles a destination's independent provider failover.
package profilechain

import (
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/inference/resilience"
	"cercano/source/server/internal/llm"
	"cercano/source/server/pkg/config"
	"fmt"
)

type Builder func(config.CloudProfile) (inference.Provider, error)

// OpenAccount supplies the reserved local member (config.ProfileNameLocal): the
// local open runtime's provider and a modelFor mapping a tier string ("" means
// the chat default tier) to the local runtime's per-tier model override.
type OpenAccount func() (inference.Provider, func(string) string, error)

func Build(c config.Config, d config.Destination, build Builder, events ...func(resilience.Event)) (inference.Provider, error) {
	return BuildWithOpen(c, d, build, nil, events...)
}

// BuildWithOpen extends Build with a source for the reserved local member. A
// nil source is valid for callers that never bind "local".
func BuildWithOpen(c config.Config, d config.Destination, build Builder, open OpenAccount, events ...func(resilience.Event)) (inference.Provider, error) {
	if d == config.DestinationPrimary {
		return BuildPrimaryWithOpen(c, build, open, nil, events...)
	}
	preferred, backup := c.DestinationProfiles(d)
	isLocal := preferred == config.ProfileNameLocal
	var p config.CloudProfile
	var localModelFor func(string) string
	var primary inference.Provider
	var primaryErr error
	if isLocal {
		if open != nil {
			primary, localModelFor, primaryErr = open()
		} else {
			primaryErr = fmt.Errorf("%s references the local runtime but no open source is configured", d)
		}
		if primary != nil && primary.Name() == "NONE" {
			// Absent-cloud sentinel: the local member cannot serve.
			primary = nil
		}
		if primary == nil && primaryErr == nil {
			primaryErr = fmt.Errorf("%s local runtime provider unavailable", d)
		}
		if localModelFor == nil {
			localModelFor = func(string) string { return "" }
		}
		p = config.CloudProfile{Name: config.ProfileNameLocal}
	} else {
		var ok bool
		p, ok = c.Profile(preferred)
		if !ok {
			return nil, fmt.Errorf("%s profile unavailable", d)
		}
	}
	defaultTier := config.TierMostCapable
	task := config.TaskChat
	if d == config.DestinationSecondary {
		task = config.TaskDispatch
	}
	defaultTier = c.TaskAssignment(task).Quality.CapabilityTier()
	modelFor := func(p config.CloudProfile) func(string) string {
		return func(tier string) string {
			if tier == "" {
				tier = string(defaultTier)
			}
			return c.ModelProfiles.ResolveCloudModelForTier(p, config.Tier(tier))
		}
	}
	if !isLocal {
		p.Model = modelFor(p)("")
		primary, primaryErr = build(p)
		if primary == nil && primaryErr == nil {
			primaryErr = fmt.Errorf("%s provider unavailable", d)
		}
	}
	options := resilience.Options{}
	if isLocal {
		options.PrimaryModelFor = localModelFor
	} else {
		options.PrimaryModelFor = accountModelFor(c, p, defaultTier, primary)
	}
	if len(events) > 0 {
		options.OnEvent = events[0]
	}
	if backup != "" && backup != preferred {
		if backup == config.ProfileNameLocal {
			if open != nil {
				provider, m, err := open()
				if err == nil && provider != nil && provider.Name() != "NONE" {
					options.Backup = &routeProvider{Provider: provider, profile: config.ProfileNameLocal, destination: string(d)}
					if m != nil {
						options.BackupModelFor = m
					} else {
						options.BackupModelFor = func(string) string { return "" }
					}
					options.BackupLabel = config.ProfileNameLocal
				}
			}
		} else if b, ok := c.Profile(backup); ok {
			b.Model = modelFor(b)("")
			provider, err := build(b)
			if err != nil {
				switch llm.ClassOf(err) {
				case llm.ErrAuth, llm.ErrCredential, llm.ErrLoginRequired, llm.ErrPermission:
					provider = &unavailableProvider{err: err}
				}
			}
			if provider != nil {
				options.Backup = &routeProvider{Provider: provider, profile: b.Name, destination: string(d)}
				options.BackupModelFor = accountModelFor(c, b, defaultTier, provider)
				options.BackupLabel = b.Name
			}
		}
	}
	if primaryErr != nil {
		class := llm.ClassOf(primaryErr)
		actionable := class == llm.ErrLoginRequired || class == llm.ErrCredential || class == llm.ErrPermission
		if options.Backup == nil && !actionable {
			return nil, primaryErr
		}
		primary = &unavailableProvider{err: primaryErr}
		options.PrimaryUnavailable = !actionable
		options.PrimaryBlocked = actionable
	}
	primary = &routeProvider{Provider: primary, profile: p.Name, destination: string(d)}
	return resilience.New(primary, options), nil
}
