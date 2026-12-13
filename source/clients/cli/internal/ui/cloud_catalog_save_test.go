package ui

import (
	"context"
	"maps"
	"sync/atomic"
	"testing"

	tea "charm.land/bubbletea/v2"

	"cercano/source/clients/cli/internal/form"
	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
)

type catalogSaveStub struct {
	proto.UnimplementedAgentServer
	key, reject atomic.Bool
	discoveries atomic.Int32
}

func (s *catalogSaveStub) UpsertCloudProfile(context.Context, *proto.UpsertCloudProfileRequest) (*proto.UpsertCloudProfileResponse, error) {
	return &proto.UpsertCloudProfileResponse{Ok: true}, nil
}
func (s *catalogSaveStub) SetCloudProfileKey(context.Context, *proto.SetCloudProfileKeyRequest) (*proto.SetCloudProfileKeyResponse, error) {
	if s.reject.Load() {
		return &proto.SetCloudProfileKeyResponse{Error: "fixture rejected key"}, nil
	}
	s.key.Store(true)
	return &proto.SetCloudProfileKeyResponse{Ok: true}, nil
}
func (s *catalogSaveStub) GetCloudProviders(context.Context, *proto.GetCloudProvidersRequest) (*proto.GetCloudProvidersResponse, error) {
	return &proto.GetCloudProvidersResponse{Providers: []*proto.CloudProvider{{Id: "mistral", Label: "Mistral", Flavor: "chat_completions", BaseUrl: "https://api.mistral.ai/v1", PrimaryProfile: "mistral", Profiles: []*proto.CloudProfileInfo{{Name: "mistral", Flavor: "chat_completions", BaseUrl: "https://api.mistral.ai/v1", HasKey: s.key.Load()}}}}}, nil
}
func (s *catalogSaveStub) ListCloudProfileModels(context.Context, *proto.ListCloudProfileModelsRequest) (*proto.ListCloudProfileModelsResponse, error) {
	s.discoveries.Add(1)
	return &proto.ListCloudProfileModelsResponse{Models: []*proto.CloudModelInfo{{Id: "available-model"}}}, nil
}
func TestCatalogSaveSchedulesFreshDiscovery(t *testing.T) {
	l, err := listenUIFixture()
	if err != nil {
		t.Fatal(err)
	}
	server := grpc.NewServer()
	stub := &catalogSaveStub{}
	proto.RegisterAgentServer(server, stub)
	go server.Serve(l)
	defer server.Stop()
	endpoint := l.Addr().String()
	client, err := agentclient.DialExisting(context.Background(), endpoint)
	if err != nil {
		t.Fatalf("dial catalog save fixture at %s: %v", endpoint, err)
	}
	defer client.Close()
	p := cloudSamplePage()
	p.scope = scopeCloud
	p.agent = client
	p.profilesLoaded = false
	p.snapshotSections()
	p.selectCloudRow("profile:mistral")
	p.form = form.New(p.snapshotSections())
	p.form.OnReload = p.snapshotSections
	if p.startCatalog(false, false) != nil || stub.discoveries.Load() != 0 {
		t.Fatal("missing saved key triggered discovery")
	}
	stub.reject.Store(true)
	_, cmd, err := p.onCommit("cloud-key", "synthetic-token")
	if err == nil || cmd != nil || !p.cloudDraft.apiKeyEdited {
		t.Fatal("failed key save lost draft or scheduled discovery")
	}
	stub.reject.Store(false)
	_, cmd, err = p.onCommit("cloud-save", form.ButtonActivate)
	if err != nil || cmd == nil {
		t.Fatal("successful save did not schedule discovery", err)
	}
	// Form.commit reloads the provider snapshot before executing its returned command.
	p.form.Reload()
	kick, ok := cmd().(cloudCatalogKickMsg)
	if !ok || kick.page != p {
		t.Fatal("missing page-scoped post-save command")
	}
	fetch := p.startCatalog(false, false)
	if fetch == nil {
		t.Fatal("saved credential still blocked discovery")
	}
	p.applyCatalogResult(fetch().(cloudCatalogResultMsg))
	if stub.discoveries.Load() != 1 || len(p.cloudModels) != 1 || p.cloudModels[0].ID != "available-model" {
		t.Fatal("fresh catalog did not populate after save")
	}
	if p.cloudDraft.apiKey != "" || p.cloudDraft.apiKeyEdited || p.cloudDirty {
		t.Fatal("save retained credential draft")
	}
}

// catalogSaveStub uses only in-memory RPC fixtures, never host credentials.
func (*catalogSaveStub) GetCredentialPolicy(context.Context, *proto.GetCredentialPolicyRequest) (*proto.GetCredentialPolicyResponse, error) {
	return &proto.GetCredentialPolicyResponse{CredentialsDisabled: true}, nil
}

// routingSaveStub starts from the catalogEntryStub (provider "openai", profile
// "work" with economy/standard/premium quality models) and records the exact
// UpsertCloudProfile payload so the routing-initiated save can be asserted
// field by field.
type routingSaveStub struct {
	catalogEntryStub
	saved  atomic.Pointer[agentclient.CloudProfileInfo]
	reject atomic.Bool
}

func (s *routingSaveStub) GetCloudProviders(context.Context, *proto.GetCloudProvidersRequest) (*proto.GetCloudProvidersResponse, error) {
	return &proto.GetCloudProvidersResponse{Providers: []*proto.CloudProvider{
		{Id: "openai", Label: "OpenAI", Flavor: "chat_completions", Profiles: []*proto.CloudProfileInfo{
			{Name: "work", Flavor: "chat_completions", Provider: "openai", HasKey: true, EffectiveQualityModels: map[string]string{"economy": "gpt-light", "standard": "gpt-standard", "premium": "gpt-premium"}},
		}},
	}}, nil
}

func (s *routingSaveStub) UpsertCloudProfile(ctx context.Context, req *proto.UpsertCloudProfileRequest) (*proto.UpsertCloudProfileResponse, error) {
	if s.reject.Load() {
		return &proto.UpsertCloudProfileResponse{Ok: false, Error: "fixture rejected save"}, nil
	}
	info := agentclient.CloudProfileInfo{Name: req.GetName(), Flavor: req.GetFlavor(), Backend: req.GetBackend(), Route: req.GetRoute(), BaseURL: req.GetBaseUrl(), Provider: req.GetStructure().GetProvider()}
	if choices := req.GetModelChoices(); choices != nil {
		info.Choices = &agentclient.CloudModelChoices{TierOverrides: maps.Clone(choices.GetTierOverrides()), ImageModel: choices.GetImageModel()}
	}
	s.saved.Store(&info)
	return &proto.UpsertCloudProfileResponse{Ok: true}, nil
}

func (s *routingSaveStub) GetCredentialPolicy(context.Context, *proto.GetCredentialPolicyRequest) (*proto.GetCredentialPolicyResponse, error) {
	return &proto.GetCredentialPolicyResponse{CredentialsDisabled: true}, nil
}

// TestRoutingPickSaveFlow exercises the existing cloud save mechanism behind
// the picker a Configured models row opens for one profile/quality pair: the
// saved payload must keep every other profile field, cancellation must not
// touch the draft, the inherited recommendation must commit, and a failed
// save must keep the draft so the same edit can be retried.
func TestRoutingPickSaveFlow(t *testing.T) {
	stub := &routingSaveStub{}
	m, _ := catalogEntryModel(t, stub)
	next, _ := m.Update(openCloudCatalogMsg{profile: "work", quality: "standard"})
	m, _ = adoptUpdate(m, next, nil)
	sp, ok := m.content.(*settingsPage)
	if !ok || sp.scope != scopeRouting || sp.catalogField != "cloud-quality-standard" {
		t.Fatal("pick message did not open the quality picker for profile work over Routing")
	}
	structure := agentclient.CloudProfileInfo{Name: sp.cloudDraft.Name, Flavor: sp.cloudDraft.Flavor, Backend: sp.cloudDraft.Backend, Route: sp.cloudDraft.Route, BaseURL: sp.cloudDraft.BaseURL, Provider: sp.cloudDraft.Provider}

	// Cancellation closes the picker without mutating the draft or saving.
	before := maps.Clone(sp.cloudDraft.Choices.Clone().TierOverrides)
	sp.updateCatalogKey(tea.KeyPressMsg{Code: tea.KeyEscape})
	if sp.catalogPicker != nil || !maps.Equal(before, sp.cloudDraft.Choices.Clone().TierOverrides) || stub.saved.Load() != nil {
		t.Fatal("cancel mutated the draft or saved behind the user's back")
	}

	// Reopening and confirming the inherited recommendation commits through
	// the normal save path with no quality override and intact fields.
	if sp.openCatalog("cloud-quality-standard", false) == nil {
		t.Fatal("picker did not reopen")
	}
	sp.updateCatalogKey(tea.KeyPressMsg{Code: tea.KeyEnter})
	saved := stub.saved.Load()
	if saved == nil {
		t.Fatal("inherit selection did not save")
	}
	if saved.Name != structure.Name || saved.Flavor != structure.Flavor || saved.Backend != structure.Backend || saved.Route != structure.Route || saved.BaseURL != structure.BaseURL || saved.Provider != structure.Provider {
		t.Fatalf("save clobbered profile fields: got %+v, want %+v", saved, structure)
	}
	if saved.Choices != nil && len(saved.Choices.TierOverrides) != 0 {
		t.Fatalf("inherit left tier overrides behind: %+v", saved.Choices)
	}
	if sp.cloudDirty || sp.hasUnsavedSettings() {
		t.Fatal("save left dirty state")
	}

	// A failed save keeps the draft so the same quality edit can be retried.
	stub.reject.Store(true)
	if _, _, err := sp.onCommit("cloud-quality-premium", "gpt-premium"); err == nil {
		t.Fatal("rejected save did not report an error")
	}
	if !sp.cloudDirty || !sp.cloudSaveFailed {
		t.Fatal("failed save dropped the pending quality edit")
	}
	saved = stub.saved.Load()
	if saved == nil || saved.Choices == nil || saved.Choices.TierOverrides["premium"] == "gpt-premium" {
		t.Fatalf("rejected save still landed: %+v", saved)
	}
	stub.reject.Store(false)
	if _, cmd, err := sp.onCommit("cloud-save", form.ButtonActivate); err != nil || cmd == nil {
		t.Fatal("retry after failure did not commit", err)
	}
	saved = stub.saved.Load()
	if saved.Choices == nil || saved.Choices.TierOverrides["premium"] != "gpt-premium" {
		t.Fatalf("retry did not save the picked quality: %+v", saved)
	}
	if saved.Name != structure.Name || saved.Flavor != structure.Flavor || saved.Backend != structure.Backend || saved.Route != structure.Route || saved.BaseURL != structure.BaseURL || saved.Provider != structure.Provider {
		t.Fatalf("retry clobbered profile fields: got %+v, want %+v", saved, structure)
	}
	if sp.cloudDirty || sp.cloudSaveFailed {
		t.Fatal("retry left dirty state")
	}
}
