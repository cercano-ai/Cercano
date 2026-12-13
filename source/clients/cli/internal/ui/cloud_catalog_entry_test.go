package ui

import (
	"context"
	"net"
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

func TestCloudCatalogEntryOpensExactProfileQualityPicker(t *testing.T) {
	m, _ := catalogEntryModel(t, &catalogEntryStub{})
	// A pick message switches to the existing Cloud tab and opens the catalog
	// for exactly the requested profile and quality.
	next, _ := m.Update(openCloudCatalogMsg{profile: "work", quality: "standard"})
	m, _ = adoptUpdate(m, next, nil)
	cloud, ok := m.content.(*settingsPage)
	if !ok || cloud.scope != scopeCloud {
		t.Fatal("pick message did not land on the Cloud tab")
	}
	if cloud.cloudSelected != "profile:work" {
		t.Fatalf("cloudSelected = %q, want profile:work", cloud.cloudSelected)
	}
	if cloud.cloudDraft.Name != "work" || cloud.cloudDraftNew {
		t.Fatalf("draft = %+v new=%v, want the saved work profile", cloud.cloudDraft, cloud.cloudDraftNew)
	}
	if cloud.catalogPicker == nil {
		t.Fatal("catalog picker did not open")
	}
	if cloud.catalogField != "cloud-quality-standard" {
		t.Fatalf("catalogField = %q, want cloud-quality-standard", cloud.catalogField)
	}
	if cloud.catalogPicker.Browse {
		t.Fatal("picker opened in browse mode")
	}
	// Opening the picker must not save anything on the Cloud tab.
	if cloud.cloudDirty || cloud.hasUnsavedSettings() {
		t.Fatal("opening the catalog marked the cloud tab dirty")
	}
	// The picker must be live even when the model fetch cannot start: the
	// fixture stub profile carries no API key, so startCatalog stops on the
	// existing prerequisite and the picker renders its own state instead.
	// Opening must not depend on a successful model fetch.
}

func TestCloudCatalogEntryDropsUnknownProfile(t *testing.T) {
	m, _ := catalogEntryModel(t, &catalogEntryStub{})
	next, _ := m.Update(openCloudCatalogMsg{profile: "gone", quality: "standard"})
	m, _ = adoptUpdate(m, next, nil)
	if cloud, ok := m.content.(*settingsPage); ok && cloud.scope == scopeCloud {
		t.Fatal("unknown profile switched tabs")
	}
}

func TestCloudCatalogEntryDefersBehindUnsavedRoutingEdits(t *testing.T) {
	m, routing := catalogEntryModel(t, &catalogEntryStub{})
	routing.routingDirty = true
	next, _ := m.Update(openCloudCatalogMsg{profile: "work", quality: "standard"})
	m, _ = adoptUpdate(m, next, nil)
	if cloud, ok := m.content.(*settingsPage); ok && cloud.scope == scopeCloud {
		t.Fatal("unsaved routing edits were bypassed")
	}
	// The navigation is parked behind the existing unsaved-edit prompt, still
	// pointing at the Cloud tab.
	if !routing.settingsNavigationPrompt {
		t.Fatal("unsaved edits did not raise the navigation prompt")
	}
	cloudTab := configTabCloud
	if m.configSurface == nil || m.configSurface.pendingTab == nil || *m.configSurface.pendingTab != cloudTab {
		t.Fatalf("pendingTab = %v, want the Cloud tab parked behind the prompt", m.configSurface.pendingTab)
	}
	if m.configSurface.active != configTabRouting {
		t.Fatalf("active tab = %v, want routing still shown", m.configSurface.active)
	}
}
