package ui

import (
	"reflect"
	"testing"

	tea "charm.land/bubbletea/v2"

	"cercano/source/clients/cli/internal/form"
)

// reorderFocusPage is the Routing tab with accounts a (first), b, c and a live
// form, so key presses travel the same path as in the running client.
func reorderFocusPage(t *testing.T) (*settingsPage, *routingAutosaveServer) {
	t.Helper()
	sp := accountOrderPage()
	sp.scope = scopeRouting
	stub := attachRoutingAutosaveAgent(t, sp)
	sp.form = form.New(sp.snapshotSections())
	sp.form.OnCommit = sp.onCommit
	sp.form.OnReload = sp.snapshotSections
	return sp, stub
}

func pressRoutingButton(t *testing.T, sp *settingsPage, key string) {
	t.Helper()
	if !sp.form.FocusKey(key) {
		t.Fatalf("no routing field %q", key)
	}
	sp.Update(tea.KeyPressMsg{Code: tea.KeyEnter})
}

func wantRoutingOrder(t *testing.T, sp *settingsPage, primary string, backups ...string) {
	t.Helper()
	if sp.routingDraft.Primary != primary || !reflect.DeepEqual(sp.routingDraft.PrimaryBackupAccounts(), backups) {
		t.Fatalf("order = %q + %v, want %q + %v", sp.routingDraft.Primary, sp.routingDraft.PrimaryBackupAccounts(), primary, backups)
	}
}

func TestMoveUpKeepsFocusOnMovedAccount(t *testing.T) {
	sp, _ := reorderFocusPage(t)
	pressRoutingButton(t, sp, "routing-primary-backup-1-up")
	wantRoutingOrder(t, sp, "a", "c", "b")
	if got := sp.form.FocusedKey(); got != "routing-primary-backup-0-up" {
		t.Fatalf("focus after move up = %q, want the moved account's Move up", got)
	}
	// A second Enter, with no caret movement, must move the same account again.
	sp.Update(tea.KeyPressMsg{Code: tea.KeyEnter})
	wantRoutingOrder(t, sp, "c", "a", "b")
	if got := sp.form.FocusedKey(); got != "routing-primary" {
		t.Fatalf("focus after reaching first = %q, want the first account row", got)
	}
}

func TestMoveDownKeepsFocusOnMovedAccount(t *testing.T) {
	sp, _ := reorderFocusPage(t)
	pressRoutingButton(t, sp, "routing-primary-down")
	wantRoutingOrder(t, sp, "b", "a", "c")
	if got := sp.form.FocusedKey(); got != "routing-primary-backup-0-down" {
		t.Fatalf("focus after first account moved down = %q", got)
	}
	sp.Update(tea.KeyPressMsg{Code: tea.KeyEnter})
	wantRoutingOrder(t, sp, "b", "c", "a")
	if got := sp.form.FocusedKey(); got != "routing-primary-backup-1-down" {
		t.Fatalf("focus after second move down = %q", got)
	}
	// The account is last: Move down is disabled, so nothing changes.
	sp.Update(tea.KeyPressMsg{Code: tea.KeyEnter})
	wantRoutingOrder(t, sp, "b", "c", "a")
	if got := sp.form.FocusedKey(); got != "routing-primary-backup-1-down" {
		t.Fatalf("focus moved off the last account: %q", got)
	}
}

func TestFailedMoveLeavesFocusInPlace(t *testing.T) {
	sp, stub := reorderFocusPage(t)
	stub.reject.Store(true)
	pressRoutingButton(t, sp, "routing-primary-backup-1-up")
	wantRoutingOrder(t, sp, "a", "b", "c")
	if got := sp.form.FocusedKey(); got != "routing-primary-backup-1-up" {
		t.Fatalf("focus after rejected move = %q, want it unchanged", got)
	}
}
