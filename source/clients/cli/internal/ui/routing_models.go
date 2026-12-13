package ui

import (
	"fmt"
	"strings"

	tea "charm.land/bubbletea/v2"

	"cercano/source/clients/cli/internal/form"
	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/config"
)

// routingModelsTitle names the read-only section that shows which model each
// configured account, and the local runtime, uses for each quality.
const routingModelsTitle = "Configured models"

// routingModelQualities fixes the row order inside each account. It matches the
// Quality choices in Task routing, so a task row can be read against it.
var routingModelQualities = []config.CostTier{config.CostEconomy, config.CostStandard, config.CostPremium}

const (
	routingNoModel      = "No model configured"
	routingUnusedByTier = "not used by a model tier"
)

// buildRoutingModelsSection lists every configured account with the model that
// each quality resolves to, then the local runtime. Task routing stores only a
// model tier and a quality; this section is where those become model names.
// Activating an account row opens the existing Cloud tab catalog for that
// exact profile and quality (see commitRoutingCloudPick); nothing is saved.
func (sp *settingsPage) buildRoutingModelsSection(c config.Config) form.Section {
	a := sp.routingDraft
	redirected := func(d config.Destination) string {
		if final, err := c.ResolveDestination(d); err == nil && final != d {
			return " (redirected to " + destinationLabel(final) + ")"
		}
		return ""
	}

	// Accounts that routing uses come first, in the order that routing tries them.
	var order []string
	roles := map[string][]string{}
	use := func(name, role string) {
		if name == "" {
			return
		}
		if _, seen := roles[name]; !seen {
			order = append(order, name)
		}
		roles[name] = append(roles[name], role)
	}
	backups := a.PrimaryBackupAccounts()
	primaryRole := "Primary"
	if len(backups) > 0 {
		primaryRole = "Primary account 1"
	}
	use(a.Primary, primaryRole)
	for i, name := range backups {
		use(name, fmt.Sprintf("Primary account %d", i+2))
	}
	secondaryNote := redirected(config.DestinationSecondary)
	use(a.Secondary, "Secondary"+secondaryNote)
	use(a.SecondaryBackup, "Secondary backup"+secondaryNote)

	known := map[string]agentclient.CloudProfileInfo{}
	for _, p := range sp.profiles {
		if _, dup := known[p.Name]; dup {
			continue
		}
		known[p.Name] = p
		if _, used := roles[p.Name]; !used {
			order = append(order, p.Name)
		}
	}

	var groups []form.Group
	for i, name := range order {
		usage := routingUnusedByTier
		if len(roles[name]) > 0 {
			usage = strings.Join(roles[name], ", ")
		}
		key := fmt.Sprintf("routing-models-%d", i)
		p, ok := known[name]
		if !ok {
			// Routing names an account that is no longer configured.
			groups = append(groups, form.Group{Title: name + " (unavailable)  ·  " + usage, Fields: []form.Field{
				form.NewReadOnly(key+"-missing", "Models", "Account not found. Choose another account in Model tiers.", ""),
			}})
			continue
		}
		var fields []form.Field
		for _, q := range routingModelQualities {
			model := p.EffectiveQualityModels[string(q)]
			if model == "" {
				model = routingNoModel
			}
			// The row key carries the exact account and quality so activation
			// can open the Cloud catalog for precisely this pair. Local rows
			// follow the same pattern ("routing-local-pick-<quality>"), opening
			// the Local Models tab's tier picker for the active runtime.
			pickKey := fmt.Sprintf("routing-cloud-pick-%s-%s", name, q)
			fields = append(fields, form.NewRow(pickKey, qualityLabel(q), model, false))
		}
		groups = append(groups, form.Group{Title: sp.routingAccountLabel(name) + "  ·  " + usage, Fields: fields})
	}
	if len(order) == 0 {
		groups = append(groups, form.Group{Title: "Accounts", Fields: []form.Field{
			form.NewReadOnly("routing-models-none", "Models", "No accounts configured. Add one on the Cloud tab.", ""),
		}})
	}

	groups = append(groups, sp.routingLocalModelsGroup(redirected(config.DestinationLocal)))
	groups = append(groups, form.Group{Fields: []form.Field{
		// Two short lines: the form hard-wraps long values in the middle of a word.
		form.NewReadOnly("routing-models-help", "", "Enter on an account row opens that account's model catalog.\nEnter on a Local model opens its tier picker on the Local Models tab.", ""),
	}})
	return form.Section{Title: routingModelsTitle, Groups: groups}
}

// commitRoutingCloudPick handles enter on a Configured models row: it asks the
// host to open the existing Cloud tab catalog for that exact profile and
// quality. Nothing is created or saved here; the Cloud tab's picker owns any
// later change.
func (sp *settingsPage) commitRoutingCloudPick(key string) (string, tea.Cmd, error) {
	rest := strings.TrimPrefix(key, "routing-cloud-pick-")
	sep := strings.LastIndex(rest, "-")
	if sep <= 0 {
		return "", nil, fmt.Errorf("unknown configured-models row %q", key)
	}
	name, quality := rest[:sep], rest[sep+1:]
	valid := false
	for _, q := range routingModelQualities {
		if string(q) == quality {
			valid = true
			break
		}
	}
	if !valid {
		return "", nil, fmt.Errorf("unknown model quality in %q", key)
	}
	return "", func() tea.Msg {
		return openCloudCatalogMsg{profile: name, quality: quality}
	}, nil
}

// commitRoutingLocalPick handles enter on a Local configured-models row: it
// asks the host to open the Local Models tab's tier picker for the row's
// quality, reusing the same picker and UpdateConfig save path that tab already
// uses for the active runtime. Nothing is saved here; that picker owns any
// later change.
func (sp *settingsPage) commitRoutingLocalPick(key string) (string, tea.Cmd, error) {
	quality := strings.TrimPrefix(key, "routing-local-pick-")
	valid := false
	for _, q := range routingModelQualities {
		if string(q) == quality {
			valid = true
			break
		}
	}
	if !valid {
		return "", nil, fmt.Errorf("unknown local model quality in %q", key)
	}
	return "", func() tea.Msg {
		return openLocalTierPickerMsg{quality: quality}
	}, nil
}

// routingLocalModelsGroup shows the local runtime's model for each quality. The
// names come from GetConfig, which the Routing tab loads on a best-effort basis.
// Each row activates: enter opens the Local Models tab's tier picker for that
// quality's open slot on the active runtime (see commitRoutingLocalPick).
func (sp *settingsPage) routingLocalModelsGroup(note string) form.Group {
	title := "Local" + note
	if sp.cfg == nil {
		return form.Group{Title: title, Fields: []form.Field{
			form.NewReadOnly("routing-models-local-missing", "Models", "Local model names are not available.", ""),
		}}
	}
	if sp.cfg.OpenRuntime != "" {
		title = "Local  ·  " + sp.cfg.OpenRuntime + note
	}
	var fields []form.Field
	for _, q := range routingModelQualities {
		model := stripModelNamespace(sp.cfg.ModelTiers[activeTierKey(sp.cfg, string(q.CapabilityTier()))])
		if model == "" {
			model = routingNoModel
		}
		fields = append(fields, form.NewRow("routing-local-pick-"+string(q), qualityLabel(q), model, false))
	}
	return form.Group{Title: title, Fields: fields}
}
