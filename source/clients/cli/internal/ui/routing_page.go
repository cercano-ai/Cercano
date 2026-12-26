package ui

import (
	"cercano/source/server/pkg/agentclient"
	"context"
	"fmt"
	"reflect"
	"strconv"
	"strings"
	"time"

	tea "charm.land/bubbletea/v2"

	"cercano/source/clients/cli/internal/form"
	"cercano/source/server/pkg/config"
)

// profileLocal is the reserved profile name for the local open runtime. It is
// never a cloud profile; the server rejects creating one under this name.
const profileLocal = "local"

func (sp *settingsPage) ensureRoutingDraft() {
	if sp.routingDraft != nil {
		return
	}
	sp.routingDraft = sp.cloudView.Assignments.Clone()
	if sp.cloudView.Assignments == nil {
		sp.routingDraft.Primary = sp.cloudView.Active
		if sp.cloudView.Backup != "" {
			sp.routingDraft.SetPrimaryBackupAccounts([]string{sp.cloudView.Backup})
		}
	}
}

// Fresh server snapshots own model-tier fields; only task edits remain drafts.
func (sp *settingsPage) refreshRoutingModelTiers() {
	pending := sp.routingDirty && sp.routingDraft != nil
	previous := sp.routingDraft
	sp.routingDraft = nil
	sp.ensureRoutingDraft()
	saved := sp.routingDraft.Clone()
	if pending {
		sp.routingDraft.Tasks = previous.Clone().Tasks
	}
	sp.routingDirty = !reflect.DeepEqual(sp.routingDraft, saved)
}

func qualityLabel(q config.CostTier) string { return q.Label() }
func (sp *settingsPage) routingConfig() config.Config {
	sp.ensureRoutingDraft()
	a := sp.routingDraft
	c := config.Config{SecondaryRedirect: config.Destination(a.SecondaryRedirect), LocalRedirect: config.Destination(a.LocalRedirect), TaskAssignments: map[config.Task]config.TaskAssignment{}}
	for k, v := range a.Tasks {
		c.TaskAssignments[config.Task(k)] = config.TaskAssignment{Destination: config.Destination(v.Destination), Quality: config.CostTier(v.Quality)}
	}
	return c
}
func destinationLabel(d config.Destination) string { return d.Label() }
func taskChoiceOptions(values []form.Option, current, defaultValue string) []form.Option {
	options := append([]form.Option(nil), values...)
	for i := range options {
		if options[i].Value == current && current != defaultValue {
			options[i].Label += " (overridden)"
		}
	}
	return options
}
func (sp *settingsPage) buildRoutingSections() []form.Section {
	sp.ensureRoutingDraft()
	a := sp.routingDraft
	profileOptions := func(empty string) []form.Option {
		options := []form.Option{{Label: empty, Value: ""}}
		seen := map[string]bool{"": true}
		for _, p := range sp.profiles {
			if !seen[p.Name] {
				options = append(options, form.Option{Label: sp.routingAccountLabel(p.Name), Value: p.Name})
				seen[p.Name] = true
			}
		}
		for _, name := range append(append([]string{a.Primary, a.Secondary}, a.SecondaryBackupAccounts()...), a.PrimaryBackupAccounts()...) {
			// The reserved local runtime is always configured, so it is never
			// an unavailable reference.
			if !seen[name] && name != profileLocal {
				options = append(options, form.Option{Label: name + " (unavailable)", Value: name})
				seen[name] = true
			}
		}
		if !seen[profileLocal] {
			options = append(options, form.Option{Label: "Local (open runtime)", Value: profileLocal})
			seen[profileLocal] = true
		}
		return options
	}
	primaryOptions := func(current string, primary bool) []form.Option {
		selected := map[string]bool{}
		for _, name := range a.PrimaryBackupAccounts() {
			selected[name] = true
		}
		if !primary {
			selected[a.Primary] = true
		}
		var out []form.Option
		for _, option := range profileOptions("Choose account…") {
			if option.Value == current || !selected[option.Value] {
				out = append(out, option)
			}
		}
		return out
	}
	backups := a.PrimaryBackupAccounts()
	primaryFields := []form.Field{
		form.NewSelect("routing-primary", "Account 1 (first)", primaryOptions(a.Primary, true), a.Primary),
		form.NewButton("routing-primary-down", "  Move down", len(backups) > 0),
		form.NewButton("routing-primary-remove", "  Remove account", a.Primary != ""),
	}
	for i, name := range backups {
		key := fmt.Sprintf("routing-primary-backup-%d", i)
		primaryFields = append(primaryFields,
			form.NewSelect(key, fmt.Sprintf("Account %d", i+2), primaryOptions(name, false), name),
			form.NewButton(key+"-up", "  Move up", true),
			form.NewButton(key+"-down", "  Move down", i+1 < len(backups)),
			form.NewButton(key+"-remove", "  Remove account", true))
	}
	primaryFields = append(primaryFields, form.NewSelect("routing-primary-backup-add", "Add provider", primaryOptions("", false), ""))
	secondaryOptions := func(current string, secondary bool) []form.Option {
		selected := map[string]bool{}
		for _, name := range a.SecondaryBackupAccounts() {
			selected[name] = true
		}
		if !secondary {
			selected[a.Secondary] = true
		}
		var out []form.Option
		for _, option := range profileOptions("Choose account…") {
			if option.Value == current || !selected[option.Value] {
				out = append(out, option)
			}
		}
		return out
	}
	secondaryBackups := a.SecondaryBackupAccounts()
	secondaryFields := []form.Field{
		form.NewSelect("routing-secondary", "Account", secondaryOptions(a.Secondary, true), a.Secondary),
		form.NewButton("routing-secondary-down", "  Move down", len(secondaryBackups) > 0),
		form.NewButton("routing-secondary-remove", "  Remove account", a.Secondary != ""),
	}
	for i, name := range secondaryBackups {
		key := fmt.Sprintf("routing-secondary-backup-%d", i)
		secondaryFields = append(secondaryFields,
			form.NewSelect(key, fmt.Sprintf("Account %d", i+2), secondaryOptions(name, false), name),
			form.NewButton(key+"-up", "  Move up", true),
			form.NewButton(key+"-down", "  Move down", i+1 < len(secondaryBackups)),
			form.NewButton(key+"-remove", "  Remove account", true))
	}
	secondaryFields = append(secondaryFields, form.NewSelect("routing-secondary-backup-add", "Add provider", secondaryOptions("", false), ""))
	tiers := form.Section{Title: "Model tiers", Groups: []form.Group{
		{Title: "Primary", Fields: primaryFields},
		{Title: "Secondary", Fields: append(secondaryFields,
			form.NewSelect("routing-secondary-redirect", "Redirect all work to", []form.Option{{Label: "No redirect", Value: ""}, {Label: "Primary", Value: "primary"}, {Label: "Local", Value: "local"}}, a.SecondaryRedirect))},
		{Title: "Local", Fields: []form.Field{
			form.NewReadOnly("routing-local-setup", "Setup", "Runtime and Local Models tabs", ""),
			form.NewSelect("routing-local-redirect", "Redirect all work to", []form.Option{{Label: "No redirect", Value: ""}, {Label: "Primary", Value: "primary"}, {Label: "Secondary", Value: "secondary"}}, a.LocalRedirect),
		}},
		{Fields: []form.Field{form.NewReadOnly("routing-behavior", "Behavior", "Accounts are tried in order, starting with Account 1. Quota exhaustion advances to the next account and stays there. Redirects send all work to another model tier.", "")}},
	}}
	c := sp.routingConfig()
	var tasks []form.Field
	for _, d := range config.TaskDefinitions() {
		task := string(d.Task)
		assignment := c.TaskAssignment(d.Task)
		destination, quality := string(assignment.Destination), string(assignment.Quality)
		destinations := taskChoiceOptions([]form.Option{{Label: "Primary", Value: "primary"}, {Label: "Secondary", Value: "secondary"}, {Label: "Local", Value: "local"}}, destination, string(d.Default.Destination))
		qualities := taskChoiceOptions([]form.Option{{Label: "Light", Value: "economy"}, {Label: "Standard", Value: "standard"}, {Label: "Premium", Value: "premium"}}, quality, string(d.Default.Quality))
		note := ""
		final, err := c.ResolveDestination(assignment.Destination)
		if err != nil {
			note = "Invalid redirect: " + err.Error()
		} else if final != assignment.Destination {
			note = "Redirected to " + destinationLabel(final)
		}
		modified := assignment != d.Default
		row := form.NewSelectPair("routing-task-"+task, d.Label,
			form.NewSelect("routing-task-"+task+"-destination", "Model tier", destinations, destination),
			form.NewSelect("routing-task-"+task+"-quality", "Quality", qualities, quality), modified, note)
		if modified {
			row.Help = "Defaults: " + destinationLabel(d.Default.Destination) + " / " + qualityLabel(d.Default.Quality)
		}
		tasks = append(tasks, row)
	}
	status := "No unsaved changes"
	if sp.routingDirty {
		status = "Unsaved changes"
	}
	tiers.Groups = append(tiers.Groups, form.Group{Fields: []form.Field{form.NewReadOnly("routing-autosave", "", "Changes save automatically", "")}})
	routing := form.Section{Title: "Task routing", ColumnHeadings: [3]string{"Task", "Model tier", "Quality"}, Groups: []form.Group{
		{Fields: tasks},
		{Title: status, Fields: []form.Field{form.NewButton("routing-save", "Save routing", sp.routingDirty), form.NewButton("routing-discard", "Discard routing", sp.routingDirty)}},
	}}
	return []form.Section{tiers, routing, sp.buildRoutingModelsSection(c)}
}
func (sp *settingsPage) commitRouting(field, value string) (message string, command tea.Cmd, err error) {
	// A Configured models row opens the Cloud catalog; it never edits routing.
	if strings.HasPrefix(field, "routing-cloud-pick-") {
		return sp.commitRoutingCloudPick(field)
	}
	// A Local configured-models row opens the Local Models tab's tier picker;
	// it never edits routing either.
	if strings.HasPrefix(field, "routing-local-pick-") {
		return sp.commitRoutingLocalPick(field)
	}
	sp.ensureRoutingDraft()
	before, beforeDirty := sp.routingDraft.Clone(), sp.routingDirty
	focus := reorderFocusTarget(field, len(sp.routingDraft.PrimaryBackupAccounts()), len(sp.routingDraft.SecondaryBackupAccounts()))
	sp.routingFocusKey = ""
	// A failed immediate update must not leave an apparently applied selection.
	defer func() {
		if err != nil {
			sp.routingDraft = before
			sp.routingDirty = beforeDirty
			return
		}
		sp.routingFocusKey = focus
	}()
	switch field {
	case "routing-discard":
		sp.routingDraft = nil
		sp.routingDirty = false
		return "discarded routing draft", nil, nil
	case "routing-save":
		if err := sp.routingConfig().ValidateDestinationRedirects(); err != nil {
			return "", nil, err
		}
		if sp.agent == nil {
			return "", nil, fmt.Errorf("agent reconnecting — retry in a moment")
		}
		ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
		defer cancel()
		warning, err := sp.agent.UpdateRoutingAssignments(ctx, sp.routingDraft.Clone())
		return sp.finishRoutingSave(warning, err)
	case "routing-primary-down":
		if len(sp.routingDraft.PrimaryBackupAccounts()) > 0 {
			if err := sp.editPrimaryBackup("0-up", ""); err != nil {
				return "", nil, err
			}
		}
	case "routing-primary-remove":
		backups := sp.routingDraft.PrimaryBackupAccounts()
		sp.routingDraft.Primary = ""
		if len(backups) > 0 {
			sp.routingDraft.Primary = backups[0]
			backups = backups[1:]
		}
		sp.routingDraft.SetPrimaryBackupAccounts(backups)
	case "routing-primary":
		for _, name := range sp.routingDraft.PrimaryBackupAccounts() {
			if value != "" && name == value {
				return "", nil, fmt.Errorf("account is already a backup")
			}
		}
		if value == "" {
			backups := sp.routingDraft.PrimaryBackupAccounts()
			if len(backups) > 0 {
				value = backups[0]
				sp.routingDraft.SetPrimaryBackupAccounts(backups[1:])
			}
		}
		sp.routingDraft.Primary = value
	case "routing-primary-backup":
		if value == "" {
			sp.routingDraft.SetPrimaryBackupAccounts(nil)
		} else {
			sp.routingDraft.SetPrimaryBackupAccounts([]string{value})
		}
	case "routing-secondary":
		for _, name := range sp.routingDraft.SecondaryBackupAccounts() {
			if value != "" && name == value {
				return "", nil, fmt.Errorf("account is already a backup")
			}
		}
		if value == "" {
			backups := sp.routingDraft.SecondaryBackupAccounts()
			if len(backups) > 0 {
				value = backups[0]
				sp.routingDraft.SetSecondaryBackupAccounts(backups[1:])
			}
		}
		sp.routingDraft.Secondary = value
	case "routing-secondary-down":
		if len(sp.routingDraft.SecondaryBackupAccounts()) > 0 {
			if err := sp.editSecondaryBackup("0-up", ""); err != nil {
				return "", nil, err
			}
		}
	case "routing-secondary-remove":
		backups := sp.routingDraft.SecondaryBackupAccounts()
		sp.routingDraft.Secondary = ""
		if len(backups) > 0 {
			sp.routingDraft.Secondary = backups[0]
			backups = backups[1:]
		}
		sp.routingDraft.SetSecondaryBackupAccounts(backups)
	case "routing-secondary-redirect":
		sp.routingDraft.SecondaryRedirect = value
	case "routing-local-redirect":
		sp.routingDraft.LocalRedirect = value
	default:
		if strings.HasPrefix(field, "routing-primary-backup-") {
			if err := sp.editPrimaryBackup(strings.TrimPrefix(field, "routing-primary-backup-"), value); err != nil {
				return "", nil, err
			}
			break
		}
		// The single "routing-secondary-backup" select was replaced by the
		// ordered "routing-secondary-backup-N" list. The exact key is retired:
		// field keys are only ever produced by buildRoutingSections, which no
		// longer emits it, and drafts persist RoutingAssignments, not field keys.
		if strings.HasPrefix(field, "routing-secondary-backup-") {
			if err := sp.editSecondaryBackup(strings.TrimPrefix(field, "routing-secondary-backup-"), value); err != nil {
				return "", nil, err
			}
			break
		}
		key := strings.TrimPrefix(field, "routing-task-")
		cut := strings.LastIndex(key, "-")
		if cut < 0 {
			return "", nil, fmt.Errorf("unknown routing field %q", field)
		}
		task, part := key[:cut], key[cut+1:]
		if !config.ValidTask(config.Task(task)) {
			return "", nil, fmt.Errorf("unknown task %q", task)
		}
		a := sp.routingDraft.Tasks[task]
		defaults := (config.Config{}).TaskAssignment(config.Task(task))
		switch part {
		case "destination":
			if value == string(defaults.Destination) {
				value = ""
			}
			a.Destination = value
		case "quality":
			if value == string(defaults.Quality) {
				value = ""
			}
			a.Quality = value
		case "reset":
			a.Destination = ""
			a.Quality = ""
		default:
			return "", nil, fmt.Errorf("unknown routing field %q", field)
		}
		if a.Destination == "" && a.Quality == "" {
			delete(sp.routingDraft.Tasks, task)
		} else {
			sp.routingDraft.Tasks[task] = a
		}
	}
	saved := sp.cloudView.Assignments.Clone()
	if sp.cloudView.Assignments == nil {
		saved.Primary = sp.cloudView.Active
		if sp.cloudView.Backup != "" {
			saved.SetPrimaryBackupAccounts([]string{sp.cloudView.Backup})
		}
	}
	if !strings.HasPrefix(field, "routing-task-") {
		return sp.saveModelTierChange(saved)
	}
	sp.routingDirty = !reflect.DeepEqual(sp.routingDraft, saved)
	if !sp.routingDirty {
		return "routing matches saved settings", nil, nil
	}
	return "routing draft changed; Save to apply", nil, nil
}

// Persist only model-tier fields. Pending task edits remain local until their
// separate Save routing action; a subsequent task discard cannot undo this save.
func (sp *settingsPage) saveModelTierChange(saved *agentclient.RoutingAssignments) (string, tea.Cmd, error) {
	if err := sp.routingConfig().ValidateDestinationRedirects(); err != nil {
		return "", nil, err
	}
	candidate := sp.routingDraft.Clone()
	candidate.Tasks = saved.Clone().Tasks
	if reflect.DeepEqual(candidate, saved) {
		sp.routingDirty = !reflect.DeepEqual(sp.routingDraft, saved)
		return "model tiers match saved settings", nil, nil
	}
	if sp.agent == nil {
		return "", nil, fmt.Errorf("agent reconnecting — change was not saved; retry in a moment")
	}
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()
	sp.profilesLoaded = false // Reconcile server state even if a reply is lost.
	warning, err := sp.agent.UpdateRoutingAssignments(ctx, candidate)
	if err != nil {
		return "", nil, err
	}
	sp.cloudView.Assignments = candidate.Clone()
	sp.routingDirty = !reflect.DeepEqual(sp.routingDraft, sp.cloudView.Assignments)
	if warning != "" {
		return "saved model tiers; provider unavailable: " + warning, nil, nil
	}
	return "saved model tiers", nil, nil
}

func (sp *settingsPage) finishRoutingSave(warning string, err error) (string, tea.Cmd, error) {
	sp.profilesLoaded = false
	if err != nil {
		return "", nil, err
	}
	sp.cloudView.Assignments = sp.routingDraft.Clone()
	sp.routingDirty = false
	if warning != "" {
		return "saved routing; provider unavailable: " + warning, nil, nil
	}
	return "saved routing assignments", nil, nil
}
func (sp *settingsPage) hasUnsavedSettings() bool {
	switch sp.scope {
	case scopeRouting:
		return sp.routingDirty
	case scopeCloud:
		return sp.cloudDirty
	default:
		return sp.cloudDirty || sp.routingDirty
	}
}
func (sp *settingsPage) discardSettingsDrafts() {
	if sp.scope != scopeRouting {
		sp.selectCloudRow(sp.cloudSelected)
	}
	if sp.scope != scopeCloud {
		sp.routingDraft = nil
		sp.routingDirty = false
	}
	sp.settingsPendingLeave = ""
}

func (sp *settingsPage) routingAccountLabel(name string) string {
	if name == profileLocal {
		return "Local"
	}
	for _, provider := range sp.cloudView.Providers {
		for _, p := range provider.Profiles {
			if p.Name == name {
				return p.DistinctAccountLabel(provider.Label, provider.Profiles)
			}
		}
	}
	for _, p := range sp.cloudView.CustomProfiles {
		if p.Name == name {
			return p.DistinctAccountLabel(p.Provider, sp.cloudView.CustomProfiles)
		}
	}
	for _, p := range sp.profiles {
		if p.Name == name {
			if p.Provider != "" {
				return p.DistinctAccountLabel(p.Provider, sp.profiles)
			}
			if p.Flavor != "" {
				return p.DistinctAccountLabel(p.Flavor, sp.profiles)
			}
			return p.DistinctAccountLabel("", sp.profiles)
		}
	}
	return name
}

// reorderFocusTarget returns the field that keeps focus on an account after the
// reorder button in field moves it to another row. It returns "" when field is
// not a reorder button or the account cannot move. primaryCount and
// secondaryCount are the numbers of backup accounts before the move.
func reorderFocusTarget(field string, primaryCount, secondaryCount int) string {
	if field == "routing-primary-down" {
		if primaryCount == 0 {
			return ""
		}
		return "routing-primary-backup-0-down"
	}
	if field == "routing-secondary-down" {
		if secondaryCount == 0 {
			return ""
		}
		return "routing-secondary-backup-0-down"
	}
	if action, ok := strings.CutPrefix(field, "routing-primary-backup-"); ok {
		return backupReorderFocus(action, primaryCount, "routing-primary-backup-%d", "routing-primary")
	}
	if action, ok := strings.CutPrefix(field, "routing-secondary-backup-"); ok {
		return backupReorderFocus(action, secondaryCount, "routing-secondary-backup-%d", "routing-secondary")
	}
	return ""
}

// backupReorderFocus mirrors the primary reorder focus rules for one backup
// list: "up" from the first row promotes the account into the main slot, so
// focus lands on main; other moves land on the row the account moved into.
func backupReorderFocus(action string, backupCount int, format, main string) string {
	position, direction, ok := strings.Cut(action, "-")
	index, err := strconv.Atoi(position)
	if !ok || err != nil || index < 0 || index >= backupCount {
		return ""
	}
	switch direction {
	case "up":
		if index == 0 {
			// The account is now the main slot. That select has no Move up
			// button, so focus goes to the account itself.
			return main
		}
		return fmt.Sprintf(format+"-up", index-1)
	case "down":
		if index+1 < backupCount {
			return fmt.Sprintf(format+"-down", index+1)
		}
	}
	return ""
}

// applyRoutingFocus moves focus to the field that a reorder requested. Call it
// after the form reloads, because the reload rebuilds the fields.
func (sp *settingsPage) applyRoutingFocus() {
	key := sp.routingFocusKey
	sp.routingFocusKey = ""
	if key != "" && sp.form != nil {
		sp.form.FocusKey(key)
	}
}

func (sp *settingsPage) editPrimaryBackup(action, value string) error {
	a := sp.routingDraft
	backups := a.PrimaryBackupAccounts()
	parts := strings.Split(action, "-")
	index := len(backups)
	if action != "add" {
		var err error
		index, err = strconv.Atoi(parts[0])
		if err != nil || index < 0 || index >= len(backups) {
			return fmt.Errorf("invalid backup position")
		}
	}
	if len(parts) == 2 {
		switch parts[1] {
		case "up":
			if index == 0 {
				previous := a.Primary
				a.Primary = backups[0]
				if previous == "" {
					backups = backups[1:]
				} else {
					backups[0] = previous
				}
			} else {
				backups[index-1], backups[index] = backups[index], backups[index-1]
			}
		case "down":
			if index+1 == len(backups) {
				return nil
			}
			backups[index+1], backups[index] = backups[index], backups[index+1]
		case "remove":
			backups = append(backups[:index], backups[index+1:]...)
		default:
			return fmt.Errorf("unknown backup action")
		}
	} else {
		if value == "" {
			if action == "add" {
				return nil
			}
			backups = append(backups[:index], backups[index+1:]...)
		} else {
			if value == a.Primary {
				return fmt.Errorf("Primary cannot also be a backup")
			}
			for i, name := range backups {
				if name == value && i != index {
					return fmt.Errorf("account is already a backup")
				}
			}
			exists := value == profileLocal
			for _, p := range sp.profiles {
				if p.Name == value {
					exists = true
				}
			}
			if !exists {
				return fmt.Errorf("account %q is not configured", value)
			}
			if action == "add" {
				if a.Primary == "" {
					a.Primary = value
				} else {
					backups = append(backups, value)
				}
			} else {
				backups[index] = value
			}
		}
	}
	a.SetPrimaryBackupAccounts(backups)
	return nil
}

// editSecondaryBackup mirrors editPrimaryBackup for the Secondary group. Up
// from the first backup promotes it into the Secondary main slot, shifting the
// previous Secondary into the list; down, remove, and value changes edit the
// ordered backup list. Commits the new order through SetSecondaryBackupAccounts.
func (sp *settingsPage) editSecondaryBackup(action, value string) error {
	a := sp.routingDraft
	backups := a.SecondaryBackupAccounts()
	parts := strings.Split(action, "-")
	index := len(backups)
	if action != "add" {
		var err error
		index, err = strconv.Atoi(parts[0])
		if err != nil || index < 0 || index >= len(backups) {
			return fmt.Errorf("invalid backup position")
		}
	}
	if len(parts) == 2 {
		switch parts[1] {
		case "up":
			if index == 0 {
				// Promote into the Secondary main slot, shifting the previous
				// Secondary into the first backup row (or dropping the empty
				// slot) — the same displaced-account handling as primary.
				previous := a.Secondary
				a.Secondary = backups[0]
				if previous == "" {
					backups = backups[1:]
				} else {
					backups[0] = previous
				}
			} else {
				backups[index-1], backups[index] = backups[index], backups[index-1]
			}
		case "down":
			if index+1 == len(backups) {
				return nil
			}
			backups[index+1], backups[index] = backups[index], backups[index+1]
		case "remove":
			backups = append(backups[:index], backups[index+1:]...)
		default:
			return fmt.Errorf("unknown backup action")
		}
	} else {
		if value == "" {
			if action == "add" {
				return nil
			}
			backups = append(backups[:index], backups[index+1:]...)
		} else {
			if value == a.Secondary {
				return fmt.Errorf("Secondary cannot also be a backup")
			}
			for i, name := range backups {
				if name == value && i != index {
					return fmt.Errorf("account is already a backup")
				}
			}
			exists := value == profileLocal
			for _, p := range sp.profiles {
				if p.Name == value {
					exists = true
				}
			}
			if !exists {
				return fmt.Errorf("account %q is not configured", value)
			}
			if action == "add" {
				// Adding with an empty Secondary account promotes into it.
				if a.Secondary == "" {
					a.Secondary = value
				} else {
					backups = append(backups, value)
				}
			} else {
				backups[index] = value
			}
		}
	}
	a.SetSecondaryBackupAccounts(backups)
	return nil
}
