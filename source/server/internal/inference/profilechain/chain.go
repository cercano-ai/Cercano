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
//
// Secondary failover approach: the ordered account list
// (c.DestinationProfileNames(d)) is assembled into a nested resilience chain —
// each account is wrapped so its failures fall through to the next, with
// per-account BackupModelFor/BackupLabel. The Primary cycle machinery
// (cycle.go) is not reused here: its CycleState keys active-account rotation
// to the Primary destination and generalizing it per destination is not a
// cheap change, and Primary's rotation state must stay Primary-only. With
// exactly one usable backup the shape is identical to the historical
// single-backup build (raw backup provider on the engine), so single-backup
// configs behave exactly as before.
func BuildWithOpen(c config.Config, d config.Destination, build Builder, open OpenAccount, events ...func(resilience.Event)) (inference.Provider, error) {
	if d == config.DestinationPrimary {
		return BuildPrimaryWithOpen(c, build, open, nil, events...)
	}
	return buildSecondaryWithOpen(c, d, build, open, events...)
}

func buildSecondaryWithOpen(c config.Config, d config.Destination, build Builder, open OpenAccount, events ...func(resilience.Event)) (inference.Provider, error) {
	defaultTier := config.TierMostCapable
	task := config.TaskChat
	if d == config.DestinationSecondary {
		task = config.TaskDispatch
	}
	defaultTier = c.TaskAssignment(task).Quality.CapabilityTier()

	// Ordered accounts: the preferred profile first, then every configured
	// backup in configuration order. Empty names are skipped.
	var backups []string
	var preferredName string
	if d == config.DestinationSecondary {
		names := c.DestinationProfileNames(d)
		if len(names) == 0 {
			return nil, fmt.Errorf("%s profile unavailable", d)
		}
		preferredName, backups = names[0], names[1:]
	} else {
		var backup string
		preferredName, backup = c.DestinationProfiles(d)
		backups = []string{backup}
	}
	isLocal := preferredName == config.ProfileNameLocal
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
		p, ok = c.Profile(preferredName)
		if !ok {
			return nil, fmt.Errorf("%s profile unavailable", d)
		}
	}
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
	// Usable backup accounts, in configuration order. Stale entries (missing
	// profiles, absent local runtime) are dropped so a valid account still
	// serves; they are not grounds for discarding the chain.
	type backupAccount struct {
		label    string
		provider inference.Provider
		modelFor func(string) string
	}
	var backupAccounts []backupAccount
	seen := map[string]bool{preferredName: true}
	for _, name := range backups {
		if name == "" || seen[name] {
			continue
		}
		seen[name] = true
		if name == config.ProfileNameLocal {
			if open == nil {
				continue
			}
			provider, m, err := open()
			if err != nil || provider == nil || provider.Name() == "NONE" {
				continue
			}
			if m == nil {
				m = func(string) string { return "" }
			}
			backupAccounts = append(backupAccounts, backupAccount{config.ProfileNameLocal, &routeProvider{Provider: provider, profile: config.ProfileNameLocal, destination: string(d)}, m})
			continue
		}
		b, ok := c.Profile(name)
		if !ok {
			continue
		}
		b.Model = modelFor(b)("")
		provider, err := build(b)
		if err != nil {
			switch llm.ClassOf(err) {
			case llm.ErrAuth, llm.ErrCredential, llm.ErrLoginRequired, llm.ErrPermission:
				provider = &unavailableProvider{err: err}
			}
		}
		if provider == nil {
			continue
		}
		backupAccounts = append(backupAccounts, backupAccount{b.Name, &routeProvider{Provider: provider, profile: b.Name, destination: string(d)}, accountModelFor(c, b, defaultTier, provider)})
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
	usableBackup := false
	switch len(backupAccounts) {
	case 0:
		// No backup account is usable.
	case 1:
		// Historical single-backup shape: the raw backup provider rides on
		// the engine directly, unchanged.
		a := backupAccounts[0]
		options.Backup = a.provider
		options.BackupModelFor = a.modelFor
		options.BackupLabel = a.label
		usableBackup = true
	default:
		// Nested failover: each account wrapped so its failures fall through
		// to the next account, in configuration order. The loop covers every
		// backup account including the first (which becomes the top engine's
		// Backup), so the first configured backup is never skipped.
		var tail *namedEngine
		for j := len(backupAccounts) - 1; j >= 0; j-- {
			a := backupAccounts[j]
			opts := resilience.Options{PrimaryModelFor: a.modelFor, PrimaryLabel: a.label}
			if len(events) > 0 {
				opts.OnEvent = events[0]
			}
			if tail != nil {
				next := backupAccounts[j+1]
				opts.Backup = tail
				opts.BackupLabel = next.label
				nextEngine := tail
				opts.BackupModelFor = func(tier string) string {
					if tier == "" {
						tier = string(defaultTier)
					}
					return inference.TargetForCall(nextEngine, inference.Call{Tier: tier}).Model
				}
			}
			tail = &namedEngine{Provider: resilience.New(a.provider, opts), label: a.label}
		}
		first := backupAccounts[0]
		options.Backup = tail
		options.BackupLabel = first.label
		firstEngine := tail
		options.BackupModelFor = func(tier string) string {
			if tier == "" {
				tier = string(defaultTier)
			}
			return inference.TargetForCall(firstEngine, inference.Call{Tier: tier}).Model
		}
		usableBackup = true
	}
	if primaryErr != nil {
		class := llm.ClassOf(primaryErr)
		actionable := class == llm.ErrLoginRequired || class == llm.ErrCredential || class == llm.ErrPermission
		if !usableBackup && !actionable {
			return nil, primaryErr
		}
		primary = &unavailableProvider{err: primaryErr}
		options.PrimaryUnavailable = !actionable
		options.PrimaryBlocked = actionable
	}
	primary = &routeProvider{Provider: primary, profile: p.Name, destination: string(d)}
	return resilience.New(primary, options), nil
}
