package ui

import (
	"testing"

	"charm.land/bubbles/v2/textinput"
	tea "charm.land/bubbletea/v2"

	"cercano/source/clients/cli/internal/theme"
	"cercano/source/server/pkg/agentclient"
)

func focusNavTestDashboard() *runtimeDashboard {
	d := newCatalogTestDashboard(runtimeDashboardSnapshot{
		Config: &agentclient.Config{},
		Status: &agentclient.RuntimeStatus{
			Models: []agentclient.RuntimeModel{{
				ID: "llama_server:catalog:m", DisplayName: "M",
				Runtime: "llama_server", DownloadState: "downloaded", Path: "/x/m.gguf",
			}},
		},
	})
	d.height = 24 // short viewport: tiers sit below the fold
	// The bare-struct fixture skips the constructor — focus changes
	// call catalogSearch.Focus(), which needs a real textinput.
	d.catalogSearch = textinput.New()
	return d
}

// The Models-mode fixture yields two action sections in PAGE order:
// model tiers (every slot) first, then installed models (start + delete
// for the downloaded model). Downloads and processes are empty here so
// tab skips them. The page reads: tiers → catalog search → catalog
// rows → installed models.
func TestTabWalksSections(t *testing.T) {
	d := focusNavTestDashboard()
	starts := d.sectionStarts()
	if len(starts) != 2 {
		t.Fatalf("sectionStarts = %v, want [tiers, installed]", starts)
	}
	if rows := d.actionSections()[0].rows(); len(rows) == 0 || rows[0].Action.Kind != runtimeActionTierPick {
		t.Fatal("first action section must be the model tiers")
	}
	tab := tea.KeyPressMsg{Code: tea.KeyTab}

	// Entry focus (set by newRuntimeDashboard): the first tier row.
	d.focus = runtimeFocusActions
	d.operationCursor = starts[0]

	d.Update(tab) // tiers -> catalog search
	if d.focus != runtimeFocusFilter {
		t.Fatalf("after 1 tab: focus=%v, want filter", d.focus)
	}
	d.Update(tab) // search -> catalog rows
	if d.focus != runtimeFocusList {
		t.Fatalf("after 2 tabs: focus=%v, want list", d.focus)
	}
	d.Update(tab) // rows -> installed models (below the catalog)
	if d.focus != runtimeFocusActions || d.operationCursor != starts[1] {
		t.Fatalf("after 3 tabs: focus=%v cursor=%d, want actions@%d", d.focus, d.operationCursor, starts[1])
	}
	d.Update(tab) // wraps back up to the tiers
	if d.focus != runtimeFocusActions || d.operationCursor != starts[0] {
		t.Fatalf("after 4 tabs: focus=%v cursor=%d, want actions@%d (wrap to tiers)", d.focus, d.operationCursor, starts[0])
	}
}

func TestShiftTabWalksSectionsInReverse(t *testing.T) {
	d := focusNavTestDashboard()
	starts := d.sectionStarts()
	shiftTab := tea.KeyPressMsg{Code: tea.KeyTab, Mod: tea.ModShift}

	// Entry focus: the first tier row.
	d.focus = runtimeFocusActions
	d.operationCursor = starts[0]

	d.Update(shiftTab) // tiers wraps to the LAST stop — installed models
	if d.focus != runtimeFocusActions || d.operationCursor != starts[len(starts)-1] {
		t.Fatalf("shift+tab from tiers: focus=%v cursor=%d, want actions@%d", d.focus, d.operationCursor, starts[len(starts)-1])
	}
	d.Update(shiftTab) // -> catalog rows
	if d.focus != runtimeFocusList {
		t.Fatalf("second shift+tab: focus=%v, want list", d.focus)
	}
	d.Update(shiftTab) // -> catalog search
	if d.focus != runtimeFocusFilter {
		t.Fatalf("third shift+tab: focus=%v, want filter", d.focus)
	}
	d.Update(shiftTab) // -> back up to the tiers
	if d.focus != runtimeFocusActions || d.operationCursor != starts[0] {
		t.Fatalf("fourth shift+tab: focus=%v cursor=%d, want actions@%d (tiers)", d.focus, d.operationCursor, starts[0])
	}
}

// With an EMPTY catalog (offline agent, failed catalog fetch, or no
// matches), the list has no rows, so the stop order collapses to
// tiers → search. Tab and ↓ from the search box must reach the model
// tiers — not bounce back — so the tiers stay reachable by keyboard
// however empty the catalog is.
func TestTabAndDownReachTiersWithEmptyCatalog(t *testing.T) {
	keys := []tea.KeyPressMsg{
		{Code: tea.KeyTab},
		{Code: tea.KeyDown},
	}
	for _, key := range keys {
		d := newCatalogTestDashboard(runtimeDashboardSnapshot{
			Config: &agentclient.Config{},
			Status: &agentclient.RuntimeStatus{},
		})
		d.catalogSearch = textinput.New()
		starts := d.sectionStarts()
		if len(starts) == 0 {
			t.Fatal("fixture must yield actionable tiers rows")
		}

		d.Update(key)
		if d.focus != runtimeFocusActions || d.operationCursor != starts[0] {
			t.Fatalf("%s from filter with empty catalog: focus=%v cursor=%d, want actions@%d",
				key.String(), d.focus, d.operationCursor, starts[0])
		}
	}
}

// ↓ at the bottom of the catalog list must continue into the next
// section BELOW the catalog (installed models here), so the list is not
// a focus trap and the vertical flow follows the page top to bottom.
func TestDownPastCatalogListReachesNextSection(t *testing.T) {
	d := focusNavTestDashboard()
	d.focus = runtimeFocusList
	// One catalog row (the merged status model) — cursor already at the
	// last row, so ↓ falls off the bottom.
	d.catalogCursor = 0

	starts := d.sectionStarts()
	if len(starts) < 2 {
		t.Fatal("fixture must yield a section below the catalog")
	}
	d.Update(tea.KeyPressMsg{Code: tea.KeyDown})
	if d.focus != runtimeFocusActions || d.operationCursor != starts[1] {
		t.Fatalf("down past list bottom: focus=%v cursor=%d, want actions@%d", d.focus, d.operationCursor, starts[1])
	}
}

// ↑ from the catalog search hops back up to the model tiers above it —
// not to the tab strip — so the arrow keys walk the page in both
// directions, mirroring tab/shift+tab.
func TestUpFromFilterHopsToTiers(t *testing.T) {
	d := focusNavTestDashboard()
	starts := d.sectionStarts()
	d.Update(tea.KeyPressMsg{Code: tea.KeyUp})
	if d.focus != runtimeFocusActions || d.operationCursor != starts[0] {
		t.Fatalf("up from filter: focus=%v cursor=%d, want actions@%d (tiers)", d.focus, d.operationCursor, starts[0])
	}
}

// ↑ at the first row of a section below the catalog returns to the
// catalog rows (the search box when the list is empty), completing the
// two-way arrow walk.
func TestUpFromSectionBelowCatalogReturnsToCatalog(t *testing.T) {
	d := focusNavTestDashboard()
	starts := d.sectionStarts()
	d.focus = runtimeFocusActions
	d.operationCursor = starts[1] // first installed-model row
	d.Update(tea.KeyPressMsg{Code: tea.KeyUp})
	if d.focus != runtimeFocusList {
		t.Fatalf("up from section start: focus=%v, want list", d.focus)
	}
}

// The Runtime tab never renders a catalog block (fullContent's mode guard),
// so it must never start — or land back on — catalog focus: doing so would
// route arrow keys/Enter to an invisible model list instead of the visible
// runtime picker, and Enter there fires a real download (see
// newRuntimeDashboard's mode comment).
func TestNewRuntimeDashboard_RuntimeModeStartsOnActions(t *testing.T) {
	d, _ := newRuntimeDashboard(nil, theme.Palette{}, theme.Styles{}, 80, 24, dashboardModeRuntime)
	if d.focus != runtimeFocusActions {
		t.Fatalf("Runtime-mode dashboard focus = %v, want runtimeFocusActions", d.focus)
	}
}

// The Models tab leads with the model tiers (the first action section,
// above the catalog on the page), so the cursor must START there — on
// the most-capable tier row — not in the catalog search.
func TestNewRuntimeDashboard_ModelsModeStartsOnTiers(t *testing.T) {
	d, _ := newRuntimeDashboard(nil, theme.Palette{}, theme.Styles{}, 80, 24, dashboardModeModels)
	if d.focus != runtimeFocusActions {
		t.Fatalf("Models-mode dashboard focus = %v, want runtimeFocusActions (model tiers)", d.focus)
	}
	if d.operationCursor != 0 {
		t.Fatalf("Models-mode entry cursor = %d, want 0 (first tier row)", d.operationCursor)
	}
}

// In Runtime mode there is exactly one action section (the runtime/open-model
// picker), so Tab past its end must wrap within actions, not fall back to the
// nonexistent catalog.
func TestAdvanceSection_RuntimeModeWrapsWithinActions(t *testing.T) {
	d := newCatalogTestDashboard(runtimeDashboardSnapshot{Config: &agentclient.Config{}})
	d.mode = dashboardModeRuntime
	d.focus = runtimeFocusActions
	d.catalogSearch = textinput.New()

	starts := d.sectionStarts()
	if len(starts) == 0 {
		t.Fatal("expected at least one action section in runtime mode")
	}
	d.operationCursor = starts[len(starts)-1]

	d.advanceSection(1)
	if d.focus != runtimeFocusActions {
		t.Fatalf("focus after wrap = %v, want runtimeFocusActions (never catalog in runtime mode)", d.focus)
	}
	if d.operationCursor != starts[0] {
		t.Fatalf("operationCursor after wrap = %d, want %d (first section)", d.operationCursor, starts[0])
	}

	d.advanceSection(-1)
	if d.focus != runtimeFocusActions {
		t.Fatalf("focus after reverse wrap = %v, want runtimeFocusActions", d.focus)
	}
	if d.operationCursor != starts[len(starts)-1] {
		t.Fatalf("operationCursor after reverse wrap = %d, want %d (last section)", d.operationCursor, starts[len(starts)-1])
	}
}

func TestActionCursorScrollFollowsIntoTiers(t *testing.T) {
	d := focusNavTestDashboard()
	d.focus = runtimeFocusActions

	// Jump to the last action row — a model-tiers row, far below the
	// fold on this short viewport.
	d.Update(tea.KeyPressMsg{Code: tea.KeyEnd})
	if d.selectedActionLine < 0 {
		t.Fatal("selected action line not tracked during render")
	}
	_, contentH := d.fullContent()
	if d.scrollOffset == 0 {
		t.Fatalf("viewport did not scroll (selected line %d, height %d)", d.selectedActionLine, contentH)
	}
	if d.selectedActionLine < d.scrollOffset || d.selectedActionLine >= d.scrollOffset+contentH {
		t.Fatalf("selected line %d outside viewport [%d, %d)", d.selectedActionLine, d.scrollOffset, d.scrollOffset+contentH)
	}

	// And Home brings the viewport back up.
	d.Update(tea.KeyPressMsg{Code: tea.KeyHome})
	if d.selectedActionLine < d.scrollOffset || d.selectedActionLine >= d.scrollOffset+contentH {
		t.Fatalf("after home: selected line %d outside viewport [%d, %d)", d.selectedActionLine, d.scrollOffset, d.scrollOffset+contentH)
	}
}
