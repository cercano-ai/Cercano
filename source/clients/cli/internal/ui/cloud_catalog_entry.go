package ui

import (
	tea "charm.land/bubbletea/v2"
)

// openCloudCatalogMsg asks the host model to open the existing Cloud tab
// catalog for one exact configured account and quality. It is emitted by
// commitRoutingCloudPick when a Configured models row is activated; it never
// carries a model choice and nothing is saved by handling it.
type openCloudCatalogMsg struct {
	profile string
	quality string
}

// openCloudCatalogFor reuses the Cloud tab's own entry point: it switches to
// the existing Cloud catalog page, selects the exact configured account, and
// opens the existing catalog picker for that quality. Nothing is created,
// saved, or auto-committed here; a later save stays on the Cloud tab's path.
func (m *Model) openCloudCatalogFor(profile, quality string) tea.Cmd {
	if m.configSurface == nil {
		return nil
	}
	// Resolve the profile on the current page first: an unknown profile must
	// not switch tabs. Routing and Cloud pages load the configured profiles
	// when they are built, so the list is already populated here.
	cur, ok := m.content.(*settingsPage)
	if !ok {
		return nil
	}
	found := false
	for _, p := range cur.profiles {
		if p.Name == profile {
			found = true
			break
		}
	}
	if !found {
		return nil
	}
	if m.configSurface.active != configTabCloud {
		m.switchConfigTab(configTabCloud)
		if m.configSurface == nil || m.configSurface.active != configTabCloud {
			// Navigation was deferred behind an unsaved-edit prompt. The user
			// can press the row again after resolving the prompt.
			return nil
		}
	}
	sp, ok := m.content.(*settingsPage)
	if !ok || sp.scope != scopeCloud {
		return nil
	}
	sp.selectCloudRow("profile:" + profile)
	if sp.form != nil {
		sp.form.Reload()
	}
	return sp.openCatalog("cloud-quality-"+quality, false)
}
