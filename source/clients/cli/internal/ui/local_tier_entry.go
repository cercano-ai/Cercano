package ui

import tea "charm.land/bubbletea/v2"

// openLocalTierPickerMsg asks the host to open the Local Models tab's tier
// picker for one routing quality (economy/standard/premium). It is emitted by
// activating a Local row on the Routing tab's Configured models section and
// reuses that tab's existing picker and UpdateConfig save path — it introduces
// no new editing or persistence machinery.
type openLocalTierPickerMsg struct{ quality string }

// localQualityTierSlot maps a routing quality to its open tier slot — the slot
// must be one the Local Models tab edits (light/standard/premium; vision and
// embedding are not reachable from routing).
func localQualityTierSlot(quality string) (string, bool) {
	for _, q := range routingModelQualities {
		if string(q) != quality {
			continue
		}
		tier := string(q.CapabilityTier())
		for _, slot := range tierSlotOrder {
			if slot.Tier == tier {
				return tier, true
			}
		}
	}
	return "", false
}

// openLocalTierPickerFor switches to the Models tab (through switchConfigTab,
// so the existing unsaved-edit navigation guards still apply) and parks the
// tier pick until the dashboard's snapshot resolves the active runtime.
func (m *Model) openLocalTierPickerFor(quality string) tea.Cmd {
	if m.configSurface == nil {
		return nil
	}
	tier, ok := localQualityTierSlot(quality)
	if !ok {
		return nil
	}
	if m.configSurface.active != configTabModels {
		m.switchConfigTab(configTabModels)
		if m.configSurface == nil || m.configSurface.active != configTabModels {
			// The switch parked behind the unsaved-edit prompt; the pick dies
			// with the discarded page (same behavior as the cloud catalog entry).
			return nil
		}
	}
	d, ok := m.content.(*runtimeDashboard)
	if !ok {
		return nil
	}
	d.pendingTierPicker(tier)
	return nil
}
