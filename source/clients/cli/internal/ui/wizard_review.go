package ui

import (
	"fmt"
	"strings"
)

// wizardTemplateName names the setup template the wizard will apply, derived
// from configuration: which side serves main work (cloud account vs local
// picks) and whether the other side participates.
func wizardTemplateName(cloudSide, localSide bool) string {
	switch {
	case cloudSide && localSide:
		return "Cloud + local helpers"
	case cloudSide:
		return "Cloud"
	case localSide:
		return "Local only"
	}
	return ""
}

// compactSummary is the confirmation overview. Full assignment changes and
// diagnostics remain available through View details, without additional writes.
func (wp *wizardPage) compactSummary() string {
	var b strings.Builder
	cloudSide := wp.state.CloudProvider != "" || wp.state.CloudProfile != ""
	localSide := len(wp.selectedOpenPicks()) > 0 || wp.state.UseLocal
	fmt.Fprintf(&b, "Template: %s\n", wizardTemplateName(cloudSide, localSide))
	switch {
	case cloudSide && localSide:
		b.WriteString("Main work goes to the cloud; helpers run locally.\n")
	case cloudSide:
		b.WriteString("Work runs in the cloud. No local downloads.\n")
	case localSide:
		b.WriteString("No cloud use or fallback. Local models must be ready.\n")
	}
	if cloudSide {
		b.WriteString("\nCloud account\n")
		if p := wp.selectedCloudProfile(); p != nil {
			fmt.Fprintf(&b, "  %s", p.Name)
			if p.Name != wp.curActiveProfile {
				fmt.Fprintf(&b, " (was: %s)", wp.curActiveProfile)
			}
			b.WriteByte('\n')
			choices, err := wizardCloudChoices(wp.state, p.Choices)
			if err != nil {
				fmt.Fprintf(&b, "  Cannot apply: %s\n", err)
			}
			for _, tier := range []struct{ label, quality string }{{"Deep reasoning", "premium"}, {"Everyday development", "standard"}, {"Lightweight tasks", "economy"}} {
				model := p.EffectiveQualityModels[tier.quality]
				edited := false
				slotQuality := map[string]string{"most_capable.cloud": "premium", "everyday.cloud": "standard", "fast_light.cloud": "economy", "fast_light_text.cloud": "economy"}
				for key, changed := range wp.state.CloudPicksEdited {
					if _, present := wp.state.TierPicks[key]; present && changed && slotQuality[key] == tier.quality {
						edited = true
					}
				}
				if choices != nil && edited {
					model = choices.TierOverrides[tier.quality]
					if model == "" {
						model = "automatic account default"
					}
				}
				if model == "" {
					model = "account default"
				}
				fmt.Fprintf(&b, "  %s: %s\n", tier.label, model)
			}
		} else {
			fmt.Fprintf(&b, "  %s\n", firstNonEmpty(wp.state.CloudProvider, "Not selected"))
		}
	}
	if localSide {
		order := []string{}
		groups := map[string][]string{}
		displayNames := map[string]string{}
		for _, tier := range openTierOrder() {
			pick := wp.state.TierPicks[wizardOpenTierKey(tier)]
			if pick == "" {
				continue
			}
			if model, ok := openModelByLabel(wp.catalog, pick); ok {
				pick = model.ID
				displayNames[pick] = firstNonEmpty(model.DisplayName, model.ID)
			}
			if _, ok := groups[pick]; !ok {
				order = append(order, pick)
			}
			name := map[string]string{"most_capable": "Deep reasoning", "everyday": "Everyday development", "fast_light": "Lightweight tasks", "fast_light_text": "Lightweight text", "embedding": "Embeddings"}[string(tier)]
			if name == "" {
				name = string(tier)
			}
			groups[pick] = append(groups[pick], name)
		}
		downloads, unknown := 0, 0
		for _, pick := range order {
			fmt.Fprintf(&b, "  %s — %s\n", normalizeModelLabel(firstNonEmpty(displayNames[pick], pick)), strings.Join(groups[pick], ", "))
			model, ok := openModelByLabel(wp.catalog, pick)
			if !wp.catalogOK || !ok {
				unknown++
			} else if model.DownloadState != "downloaded" {
				downloads++
			}
		}
		if len(order) == 0 {
			b.WriteString("  No models selected.\n")
		}
		if downloads > 0 {
			fmt.Fprintf(&b, "\n%d model download(s) after confirmation.\n", downloads)
		}
		if unknown > 0 || !wp.catalogOK {
			b.WriteString("Download requirements could not be fully verified.\n")
		}
		b.WriteString("Local readiness is unverified; runtime checks still apply.\n")
	}
	b.WriteString("\nNothing is applied until you confirm.")
	return b.String()
}
