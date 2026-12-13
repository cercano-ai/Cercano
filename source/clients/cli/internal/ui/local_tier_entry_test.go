package ui

import (
	"context"
	"errors"
	"strings"
	"testing"

	tea "charm.land/bubbletea/v2"

	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/proto"
)

var errLocalTierSave = errors.New("fixture save failure")

// localTierStub serves local config for the configured-models local entry point
// without any live config or credentials. UpdateConfig records every save and
// optionally rejects them (SaveErr), so tests can pin the exact tier key and
// value that reach the existing UpdateConfig path. SaveErr also fails
// GetConfig, exercising the unavailable-local-config degraded path.
type localTierStub struct {
	proto.UnimplementedAgentServer
	saved   []agentclient.ConfigUpdate
	SaveErr error
}

func (s *localTierStub) GetConfig(context.Context, *proto.GetConfigRequest) (*proto.GetConfigResponse, error) {
	if s.SaveErr != nil {
		return nil, errLocalTierSave
	}
	return &proto.GetConfigResponse{
		OpenRuntime: "llama_server",
		ModelTiers:  map[string]string{"llama_server.everyday": "local-everyday"},
	}, nil
}

func (s *localTierStub) GetRuntimeStatus(context.Context, *proto.GetRuntimeStatusRequest) (*proto.GetRuntimeStatusResponse, error) {
	return &proto.GetRuntimeStatusResponse{Models: []*proto.RuntimeModel{
		{Id: "model-1", DisplayName: "model-1", Runtime: "llama_server", DownloadState: "downloaded"},
		{Id: "model-2", DisplayName: "model-2", Runtime: "llama_server", DownloadState: "downloaded"},
	}}, nil
}

func (s *localTierStub) UpdateConfig(_ context.Context, req *proto.UpdateConfigRequest) (*proto.UpdateConfigResponse, error) {
	if s.SaveErr != nil {
		return nil, s.SaveErr
	}
	s.saved = append(s.saved, agentclient.ConfigUpdate{
		ModelTierKey:   req.GetModelTierKey(),
		ModelTierValue: req.GetModelTierValue(),
	})
	return &proto.UpdateConfigResponse{}, nil
}

// applyLocalSnapshot installs a fixture snapshot on the entry dashboard (the
// snapshot fetch normally runs asynchronously off the UI thread; tests apply
// the same message directly). Config nil or an error stands in for a host
// whose local config could not be read.
func applyLocalSnapshot(t *testing.T, d *runtimeDashboard, snap runtimeDashboardSnapshot) {
	t.Helper()
	d.applySnapshot(runtimeDashboardSnapshotMsg{snapshot: snap, mode: dashboardModeModels})
}

func localSnapshotWithConfig() runtimeDashboardSnapshot {
	return runtimeDashboardSnapshot{
		Config: &agentclient.Config{
			OpenRuntime: "llama_server",
			ModelTiers:  map[string]string{"llama_server.everyday": "local-everyday"},
		},
		Status: &agentclient.RuntimeStatus{Models: []agentclient.RuntimeModel{
			{ID: "model-1", DisplayName: "model-1", Runtime: "llama_server", DownloadState: "downloaded"},
			{ID: "model-2", DisplayName: "model-2", Runtime: "llama_server", DownloadState: "downloaded"},
		}},
	}
}

// TestRoutingLocalPickCommitsExactQuality pins the row-commit contract: a Local
// configured-models row emits a pick message for exactly its quality and never
// mutates routing state, while non-routing qualities are rejected.
func TestRoutingLocalPickCommitsExactQuality(t *testing.T) {
	sp := routingModelsPage(t)
	msg, cmd, err := sp.onCommit("routing-local-pick-standard", "")
	if err != nil || msg != "" {
		t.Fatalf("commit = %q, %v", msg, err)
	}
	if cmd == nil {
		t.Fatal("commit returned no command")
	}
	got, ok := cmd().(openLocalTierPickerMsg)
	if !ok {
		t.Fatalf("command emitted %T, want openLocalTierPickerMsg", cmd())
	}
	if got.quality != "standard" {
		t.Fatalf("quality = %q, want standard", got.quality)
	}
	if sp.routingDirty || sp.routingDraft.Primary != "work" {
		t.Fatalf("activation touched routing state: dirty=%v draft=%+v", sp.routingDirty, sp.routingDraft)
	}
	// Vision and embedding are not reachable from routing rows.
	if _, _, err := sp.onCommit("routing-local-pick-vision", ""); err == nil {
		t.Fatal("expected an error for a non-routing quality")
	}
	if _, _, err := sp.onCommit("routing-local-pick-nonsense", ""); err == nil {
		t.Fatal("expected an error for an unknown row")
	}
}

// TestLocalTierEntryOpensActiveRuntimeTierPicker drives the full entry: the
// pick lands on the Models tab, the picker opens for the active runtime's
// correct tier, and choosing a candidate saves through the same UpdateConfig
// path the Local Models tab already uses.
func TestLocalTierEntryOpensActiveRuntimeTierPicker(t *testing.T) {
	stub := &localTierStub{}
	m, _ := catalogEntryModel(t, stub)
	next, _ := m.Update(openLocalTierPickerMsg{quality: "standard"})
	m, _ = adoptUpdate(m, next, nil)

	d, ok := m.content.(*runtimeDashboard)
	if !ok {
		t.Fatalf("content = %T, want the Models tab runtime dashboard", m.content)
	}
	if m.configSurface == nil || m.configSurface.active != configTabModels {
		t.Fatalf("active tab = %v, want the Models tab", m.configSurface.active)
	}
	if d.loaded {
		t.Fatal("pick message synchronously loaded a snapshot")
	}
	if d.pendingTierPick != "everyday" {
		t.Fatalf("pending pick = %q, want everyday (standard quality)", d.pendingTierPick)
	}
	if len(stub.saved) != 0 {
		t.Fatalf("opening the picker saved config: %+v", stub.saved)
	}

	// The parked pick resolves against the snapshot's active runtime.
	applyLocalSnapshot(t, d, localSnapshotWithConfig())
	if d.tierPicker == nil {
		t.Fatal("snapshot did not open the parked tier picker")
	}
	if !strings.Contains(d.tierPicker.Title, "llama_server.everyday") {
		t.Fatalf("picker title = %q, want the active runtime's everyday tier", d.tierPicker.Title)
	}

	// Enter on a candidate row saves the exact tier key via UpdateConfig.
	rows := d.tierPicker.Rows
	if len(rows) < 2 || rows[len(rows)-1].Key != "-" {
		t.Fatalf("picker rows = %+v, want models plus a clear row", rows)
	}
	d.Update(tea.KeyPressMsg{Code: tea.KeyEnter})
	if len(stub.saved) != 1 {
		t.Fatalf("saved updates = %+v, want exactly one", stub.saved)
	}
	if got := stub.saved[0].ModelTierKey; got != "llama_server.everyday" {
		t.Fatalf("saved tier key = %q, want llama_server.everyday", got)
	}
	if got := stub.saved[0].ModelTierValue; got != rows[0].Key {
		t.Fatalf("saved value = %q, want the selected row %q", got, rows[0].Key)
	}
}

// TestLocalTierEntryCancellationLeavesConfig pins that dismissing the picker
// (esc) cancels the pick without writing any config.
func TestLocalTierEntryCancellationLeavesConfig(t *testing.T) {
	stub := &localTierStub{}
	m, _ := catalogEntryModel(t, stub)
	next, _ := m.Update(openLocalTierPickerMsg{quality: "economy"})
	m, _ = adoptUpdate(m, next, nil)
	d := m.content.(*runtimeDashboard)
	applyLocalSnapshot(t, d, localSnapshotWithConfig())
	if d.tierPicker == nil {
		t.Fatal("picker did not open for the light/economy slot")
	}
	d.Update(tea.KeyPressMsg{Code: tea.KeyEscape})
	if d.tierPicker != nil {
		t.Fatal("esc did not close the picker")
	}
	if len(stub.saved) != 0 {
		t.Fatalf("cancellation saved config: %+v", stub.saved)
	}
}

// TestLocalTierEntryFailedSaveKeepsPicker pins that a failed UpdateConfig save
// keeps the picker open with an error status, so the pick is not lost.
func TestLocalTierEntryFailedSaveKeepsPicker(t *testing.T) {
	stub := &localTierStub{SaveErr: errLocalTierSave}
	m, _ := catalogEntryModel(t, stub)
	next, _ := m.Update(openLocalTierPickerMsg{quality: "standard"})
	m, _ = adoptUpdate(m, next, nil)
	d := m.content.(*runtimeDashboard)
	applyLocalSnapshot(t, d, localSnapshotWithConfig())
	if d.tierPicker == nil {
		t.Fatal("picker did not open")
	}
	d.Update(tea.KeyPressMsg{Code: tea.KeyEnter})
	if d.tierPicker == nil {
		t.Fatal("failed save closed the picker")
	}
	view := d.tierPicker.ViewPanel(80, d.palette, d.styles)
	if !strings.Contains(view, "set failed") {
		t.Fatalf("picker view missing a save-failure note:\n%s", view)
	}
	if len(stub.saved) != 0 {
		t.Fatalf("failed save recorded config: %+v", stub.saved)
	}
}

// TestLocalTierEntryUnavailableLocalConfig pins the degraded path: when local
// config could not be read (snapshot carries an error / no config), the parked
// pick resolves to an explanatory message instead of a picker, and nothing is
// saved.
func TestLocalTierEntryUnavailableLocalConfig(t *testing.T) {
	stub := &localTierStub{}
	m, _ := catalogEntryModel(t, stub)
	next, _ := m.Update(openLocalTierPickerMsg{quality: "standard"})
	m, _ = adoptUpdate(m, next, nil)
	d := m.content.(*runtimeDashboard)
	applyLocalSnapshot(t, d, runtimeDashboardSnapshot{ConfigErr: errLocalTierSave})
	if d.tierPicker != nil {
		t.Fatal("picker opened without local config")
	}
	if !strings.Contains(d.actionMessage, "not available") {
		t.Fatalf("action message = %q, want an unavailability note", d.actionMessage)
	}
	if len(stub.saved) != 0 {
		t.Fatalf("unavailable config saved config: %+v", stub.saved)
	}
}

// TestLocalTierEntryDefersBehindUnsavedRoutingEdits pins that entering through
// a Local row respects the existing unsaved-edit navigation guard: the switch
// parks behind the prompt, still pointing at the Models tab.
func TestLocalTierEntryDefersBehindUnsavedRoutingEdits(t *testing.T) {
	stub := &localTierStub{}
	m, routing := catalogEntryModel(t, stub)
	routing.routingDirty = true
	next, _ := m.Update(openLocalTierPickerMsg{quality: "premium"})
	m, _ = adoptUpdate(m, next, nil)
	if _, ok := m.content.(*runtimeDashboard); ok {
		t.Fatal("unsaved routing edits were bypassed")
	}
	if !routing.settingsNavigationPrompt {
		t.Fatal("unsaved edits did not raise the navigation prompt")
	}
	modelsTab := configTabModels
	if m.configSurface.pendingTab == nil || *m.configSurface.pendingTab != modelsTab {
		t.Fatalf("pendingTab = %v, want the Models tab parked behind the prompt", m.configSurface.pendingTab)
	}
	if m.configSurface.active != configTabRouting {
		t.Fatalf("active tab = %v, want routing still shown", m.configSurface.active)
	}
	if len(stub.saved) != 0 {
		t.Fatalf("deferred entry saved config: %+v", stub.saved)
	}
}

// TestLocalTierEntryDropsUnknownQuality pins that a pick message whose quality
// maps to no editable open slot is dropped without switching tabs.
func TestLocalTierEntryDropsUnknownQuality(t *testing.T) {
	m, _ := catalogEntryModel(t, &localTierStub{})
	next, _ := m.Update(openLocalTierPickerMsg{quality: "vision"})
	m, _ = adoptUpdate(m, next, nil)
	if sp, ok := m.content.(*settingsPage); ok && sp.scope == scopeRouting {
		return // still on routing: correct
	}
	t.Fatal("unknown quality switched tabs")
}
