package ui

import (
	"context"
	"net"
	"reflect"
	"testing"

	tea "charm.land/bubbletea/v2"

	"cercano/source/clients/cli/internal/theme"
	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
)

// catalogEntryStub serves configured cloud profiles so the catalog entry point
// can be exercised end to end without credentials. Model listing is left
// unimplemented: opening the picker must never depend on a successful fetch.
type catalogEntryStub struct {
	proto.UnimplementedAgentServer
}

func (s *catalogEntryStub) GetCloudProviders(context.Context, *proto.GetCloudProvidersRequest) (*proto.GetCloudProvidersResponse, error) {
	return &proto.GetCloudProvidersResponse{Providers: []*proto.CloudProvider{
		{Id: "openai", Label: "OpenAI", Flavor: "chat_completions", Profiles: []*proto.CloudProfileInfo{
			{Name: "work", Flavor: "chat_completions", Provider: "openai", EffectiveQualityModels: map[string]string{"economy": "gpt-light", "standard": "gpt-standard", "premium": "gpt-premium"}},
		}},
	}}, nil
}

// catalogEntryModel builds the host model showing the Routing tab, backed by
// the given fixture stub (usually a catalogEntryStub).
func catalogEntryModel(t *testing.T, stub proto.AgentServer) (*Model, *settingsPage) {
	t.Helper()
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	server := grpc.NewServer()
	proto.RegisterAgentServer(server, stub)
	go server.Serve(listener)
	t.Cleanup(server.Stop)
	client, err := agentclient.DialExisting(context.Background(), listener.Addr().String())
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { client.Close() })
	themes, active := scopeTestThemes(t)
	m := &Model{agent: client, palette: active.Palette, styles: theme.NewStyles(active.Palette), width: 100, height: 40, themes: themes, theme: active}
	m.configSurface = &configSurface{active: configTabRouting}
	page, _ := m.buildConfigTabPage(configTabRouting)
	m.content = page
	return m, page.(*settingsPage)
}

func TestRoutingCloudPickCommitsExactProfileAndQuality(t *testing.T) {
	sp := routingModelsPage(t)
	// The section already renders the activatable row for this fixture pair.
	msg, cmd, err := sp.onCommit("routing-cloud-pick-work-standard", "")
	if err != nil || msg != "" {
		t.Fatalf("commit = %q, %v", msg, err)
	}
	if cmd == nil {
		t.Fatal("commit returned no command")
	}
	got, ok := cmd().(openCloudCatalogMsg)
	if !ok {
		t.Fatalf("command emitted %T, want openCloudCatalogMsg", cmd())
	}
	if got.profile != "work" || got.quality != "standard" {
		t.Fatalf("msg = %+v, want profile work quality standard", got)
	}
	if sp.routingDirty || sp.routingDraft.Primary != "work" {
		t.Fatalf("activation touched routing state: dirty=%v draft=%+v", sp.routingDirty, sp.routingDraft)
	}
	// An unknown quality in the key is rejected without mutating state.
	if _, _, err := sp.onCommit("routing-cloud-pick-work-image", ""); err == nil {
		t.Fatal("expected an error for a non-routing quality")
	}
}

// adoptUpdate folds a value-receiver Update result back into the fixture
// model, mirroring how the bubbletea program keeps the returned model.
func adoptUpdate(m *Model, next tea.Model, cmd tea.Cmd) (*Model, tea.Cmd) {
	// Model.Update has a value receiver, so its returned tea.Model carries a
	// Model value; accept the pointer form too for safety.
	if nm, ok := next.(Model); ok {
		return &nm, cmd
	}
	if nm, ok := next.(*Model); ok {
		return nm, cmd
	}
	return m, cmd
}

// TestRoutingCloudPickOpensPickerOverRouting reproduces the reported bug:
// activating a Configured models row on the Routing tab must open the cloud
// catalog picker as an overlay over the Routing tab itself. It must never
// switch to (or select) the Cloud tab, and cancel or a save from the picker
// must leave the user on Routing with routing context, focus, and any pending
// routing task draft exactly as they were.
func TestRoutingCloudPickOpensPickerOverRouting(t *testing.T) {
	stub := &routingSaveStub{}
	m, routing := catalogEntryModel(t, stub)
	row := "routing-cloud-pick-work-standard"
	if !routing.form.FocusKey(row) {
		t.Fatalf("fixture has no %s row to activate", row)
	}
	// Pending routing edits: an unsaved task draft must survive the pick.
	routing.routingDraft.Tasks["research"] = agentclient.TaskAssignment{Destination: "work", Quality: "premium"}
	routing.routingDirty = true
	draft := routing.routingDraft.Clone()
	offset := routing.offset

	// Open the picker as the model would after the row's openCloudCatalogMsg.
	next, _ := m.Update(openCloudCatalogMsg{profile: "work", quality: "standard"})
	m, _ = adoptUpdate(m, next, nil)

	if m.configSurface == nil || m.configSurface.active != configTabRouting {
		t.Fatalf("active tab = %v, want Routing with the picker overlayed", m.configSurface)
	}
	sp, ok := m.content.(*settingsPage)
	if !ok || sp != routing || sp.scope != scopeRouting {
		t.Fatalf("pick rebuilt or left the routing page: content=%T page=%v scope=%v", m.content, sp == routing, sp.scope)
	}
	if sp.catalogPicker == nil || sp.catalogPicker.Browse {
		t.Fatal("catalog picker did not open over Routing")
	}
	if sp.catalogField != "cloud-quality-standard" {
		t.Fatalf("catalogField = %q, want cloud-quality-standard", sp.catalogField)
	}
	if sp.cloudSelected != "profile:work" || sp.cloudDraft.Name != "work" || sp.cloudDraftNew {
		t.Fatalf("picker targets %+v (selected=%q new=%v), want the saved work profile", sp.cloudDraft, sp.cloudSelected, sp.cloudDraftNew)
	}
	if sp.cloudDirty {
		t.Fatal("opening the picker marked cloud state dirty")
	}
	if !sp.routingDirty || !reflect.DeepEqual(sp.routingDraft, draft) {
		t.Fatalf("opening the picker mutated routing state: dirty=%v draft=%+v", sp.routingDirty, sp.routingDraft)
	}
	if key := sp.form.FocusedKey(); key != row {
		t.Fatalf("focus after open = %q, want %q", key, row)
	}
	if sp.offset != offset {
		t.Fatalf("offset after open = %d, want %d", sp.offset, offset)
	}

	// Cancel keeps the user on Routing with the routing draft intact.
	sp.updateCatalogKey(tea.KeyPressMsg{Code: tea.KeyEscape})
	if sp.catalogPicker != nil {
		t.Fatal("cancel left the picker open")
	}
	if m.configSurface.active != configTabRouting || sp.scope != scopeRouting {
		t.Fatal("cancel left the Routing tab")
	}
	if !sp.routingDirty || !reflect.DeepEqual(sp.routingDraft, draft) {
		t.Fatalf("cancel mutated routing state: dirty=%v draft=%+v", sp.routingDirty, sp.routingDraft)
	}
	if key := sp.form.FocusedKey(); key != row {
		t.Fatalf("focus after cancel = %q, want %q", key, row)
	}

	// Reopen, then save the highlighted entry (inherited recommendation):
	// the save goes through the normal cloud save path but must still leave
	// the user on Routing with routing state and focus preserved.
	next, _ = m.Update(openCloudCatalogMsg{profile: "work", quality: "standard"})
	m, _ = adoptUpdate(m, next, nil)
	sp, ok = m.content.(*settingsPage)
	if !ok || sp != routing || m.configSurface.active != configTabRouting {
		t.Fatal("reopening the picker left the Routing tab")
	}
	sp.updateCatalogKey(tea.KeyPressMsg{Code: tea.KeyEnter})
	saved := stub.saved.Load()
	if saved == nil || saved.Name != "work" {
		t.Fatalf("selection did not save the work profile: %+v", saved)
	}
	if sp.catalogPicker != nil {
		t.Fatal("save left the picker open")
	}
	if m.configSurface.active != configTabRouting || sp.scope != scopeRouting {
		t.Fatal("save left the Routing tab")
	}
	if !sp.routingDirty || !reflect.DeepEqual(sp.routingDraft, draft) {
		t.Fatalf("save mutated routing state: dirty=%v draft=%+v", sp.routingDirty, sp.routingDraft)
	}
	if key := sp.form.FocusedKey(); key != row {
		t.Fatalf("focus after save = %q, want %q", key, row)
	}
	if sp.cloudDirty || sp.cloudSaveFailed {
		t.Fatal("save left the cloud draft dirty")
	}
}

func TestCloudCatalogEntryOpensExactProfileQualityPicker(t *testing.T) {
	m, _ := catalogEntryModel(t, &catalogEntryStub{})
	// A pick message opens the catalog for exactly the requested profile and
	// quality on the page that is already showing (here: Routing).
	next, _ := m.Update(openCloudCatalogMsg{profile: "work", quality: "standard"})
	m, _ = adoptUpdate(m, next, nil)
	sp, ok := m.content.(*settingsPage)
	if !ok || sp.scope != scopeRouting || m.configSurface.active != configTabRouting {
		t.Fatal("pick message did not open the picker over the Routing page")
	}
	if sp.cloudSelected != "profile:work" {
		t.Fatalf("cloudSelected = %q, want profile:work", sp.cloudSelected)
	}
	if sp.cloudDraft.Name != "work" || sp.cloudDraftNew {
		t.Fatalf("draft = %+v new=%v, want the saved work profile", sp.cloudDraft, sp.cloudDraftNew)
	}
	if sp.catalogPicker == nil {
		t.Fatal("catalog picker did not open")
	}
	if sp.catalogField != "cloud-quality-standard" {
		t.Fatalf("catalogField = %q, want cloud-quality-standard", sp.catalogField)
	}
	if sp.catalogPicker.Browse {
		t.Fatal("picker opened in browse mode")
	}
	// Opening the picker must not mark anything dirty.
	if sp.cloudDirty || sp.hasUnsavedSettings() {
		t.Fatal("opening the catalog marked the page dirty")
	}
	// The picker must be live even when the model fetch cannot start: the
	// fixture stub profile carries no API key, so startCatalog stops on the
	// existing prerequisite and the picker renders its own state instead.
	// Opening must not depend on a successful model fetch.
}

// TestCloudCatalogKeepsOwnEntryPoint locks in the Cloud tab's normal
// behavior: a Cloud-scope page still selects the exact row, rebuilds its
// editor, and opens the exact profile/quality picker when the host asks for
// it — without any routing involvement.
func TestCloudCatalogKeepsOwnEntryPoint(t *testing.T) {
	m, _ := catalogEntryModel(t, &catalogEntryStub{})
	m.configSurface.active = configTabCloud
	cloudPage, _ := m.buildConfigTabPage(configTabCloud)
	m.content = cloudPage
	m.openCloudCatalogFor("work", "standard")
	cloud, ok := m.content.(*settingsPage)
	if !ok || cloud.scope != scopeCloud {
		t.Fatal("cloud entry point did not keep the Cloud page")
	}
	if cloud.cloudSelected != "profile:work" {
		t.Fatalf("cloudSelected = %q, want profile:work", cloud.cloudSelected)
	}
	if cloud.cloudDraft.Name != "work" || cloud.cloudDraftNew {
		t.Fatalf("draft = %+v new=%v, want the saved work profile", cloud.cloudDraft, cloud.cloudDraftNew)
	}
	if cloud.catalogPicker == nil || cloud.catalogPicker.Browse {
		t.Fatal("catalog picker did not open on the Cloud page")
	}
	if cloud.catalogField != "cloud-quality-standard" {
		t.Fatalf("catalogField = %q, want cloud-quality-standard", cloud.catalogField)
	}
	if cloud.cloudDirty || cloud.hasUnsavedSettings() {
		t.Fatal("cloud entry point marked the page dirty")
	}
}

func TestCloudCatalogEntryDropsUnknownProfile(t *testing.T) {
	m, routing := catalogEntryModel(t, &catalogEntryStub{})
	next, _ := m.Update(openCloudCatalogMsg{profile: "gone", quality: "standard"})
	m, _ = adoptUpdate(m, next, nil)
	// An unknown profile is a no-op: the page, tab, and cloud state stay as
	// they were and no picker opens.
	if m.configSurface.active != configTabRouting {
		t.Fatalf("unknown profile changed the active tab to %v", m.configSurface.active)
	}
	sp, ok := m.content.(*settingsPage)
	if !ok || sp != routing || sp.scope != scopeRouting {
		t.Fatal("unknown profile rebuilt or left the routing page")
	}
	if sp.catalogPicker != nil || sp.cloudSelected != "" {
		t.Fatalf("unknown profile opened a picker or selected a row: picker=%v selected=%q", sp.catalogPicker, sp.cloudSelected)
	}
}

func TestCloudCatalogEntryIgnoresUnsavedRoutingEdits(t *testing.T) {
	m, routing := catalogEntryModel(t, &catalogEntryStub{})
	routing.routingDirty = true
	draft := routing.routingDraft.Clone()
	next, _ := m.Update(openCloudCatalogMsg{profile: "work", quality: "standard"})
	m, _ = adoptUpdate(m, next, nil)
	// The picker hosts over Routing, so unsaved routing edits neither block
	// nor defer it: no navigation prompt is raised and no tab is parked.
	if m.configSurface == nil || m.configSurface.active != configTabRouting {
		t.Fatalf("active tab = %v, want routing still shown", m.configSurface.active)
	}
	if m.configSurface.pendingTab != nil {
		t.Fatalf("pendingTab = %v, want no parked navigation", m.configSurface.pendingTab)
	}
	if routing.settingsNavigationPrompt {
		t.Fatal("the pick raised an unsaved-edit navigation prompt")
	}
	if routing.catalogPicker == nil || routing.catalogPicker.Browse {
		t.Fatal("unsaved routing edits blocked the picker")
	}
	if !routing.routingDirty || !reflect.DeepEqual(routing.routingDraft, draft) {
		t.Fatalf("the pick mutated routing state: dirty=%v draft=%+v", routing.routingDirty, routing.routingDraft)
	}
}
