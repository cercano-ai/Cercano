package ui

import (
	tea "charm.land/bubbletea/v2"
)

// openCloudCatalogMsg asks the host model to open the cloud catalog picker
// for one exact configured account and quality. It is emitted by
// commitRoutingCloudPick when a Configured models row is activated; it never
// carries a model choice and nothing is saved by handling it.
type openCloudCatalogMsg struct {
	profile string
	quality string
}

// openCloudCatalogFor opens the cloud catalog picker on the page that is
// already showing: the Routing tab hosts the picker as an overlay so routing
// focus, scroll position, and any pending routing draft survive untouched,
// while a Cloud-scope page keeps its own entry point (select the row, rebuild
// its sections, open the picker). Nothing is created, saved, or
// auto-committed here; a later save goes through the normal cloud save path.
func (m *Model) openCloudCatalogFor(profile, quality string) tea.Cmd {
	if m.configSurface == nil {
		return nil
	}
	// Resolve the profile on the current page first: an unknown profile must
	// not change anything. Routing and Cloud pages load the configured
	// profiles when they are built, so the list is already populated here.
	sp, ok := m.content.(*settingsPage)
	if !ok {
		return nil
	}
	found := false
	for _, p := range sp.profiles {
		if p.Name == profile {
			found = true
			break
		}
	}
	if !found {
		return nil
	}
	offset := sp.offset
	sp.selectCloudRow("profile:" + profile)
	if sp.scope == scopeCloud {
		if sp.form != nil {
			sp.form.Reload()
		}
	} else {
		// Hosting pages keep their own scroll position: selectCloudRow's
		// reset is only meaningful for the Cloud tab's editor view.
		sp.offset = offset
	}
	return sp.openCatalog("cloud-quality-"+quality, false)
}
