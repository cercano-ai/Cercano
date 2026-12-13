package ui

import (
	"context"
	"errors"
	"net"
	"strings"
	"sync/atomic"
	"testing"

	"cercano/source/clients/cli/internal/form"
	"cercano/source/clients/cli/internal/theme"
	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/proto"
	"github.com/charmbracelet/x/ansi"
	"google.golang.org/grpc"
)

// routingModelsPage builds a Routing page with two accounts and a local runtime.
func routingModelsPage(t *testing.T) *settingsPage {
	t.Helper()
	sp := routingUXPage(t)
	sp.profiles = []agentclient.CloudProfileInfo{
		{Name: "work", Provider: "openai", EffectiveQualityModels: map[string]string{"economy": "gpt-light", "standard": "gpt-standard", "premium": "gpt-premium"}},
		{Name: "infra", Provider: "deepinfra", EffectiveQualityModels: map[string]string{"economy": "deepseek-ai/DeepSeek-V4-Flash-0731", "standard": "zai-org/GLM-5.3-Flash", "premium": "zai-org/GLM-5.3"}},
		{Name: "spare", Provider: "mistral", EffectiveQualityModels: map[string]string{"standard": "mistral-standard"}},
	}
	sp.routingDraft.Primary = "work"
	sp.routingDraft.Secondary = "infra"
	sp.cfg = &agentclient.Config{OpenRuntime: "llama_server", ModelTiers: map[string]string{
		"llama_server.fast_light":   "llama_server:catalog:local-light",
		"llama_server.everyday":     "local-everyday",
		"llama_server.most_capable": "local-capable",
	}}
	return sp
}

// routingModelsGroups returns the groups of the Configured models section.
func routingModelsGroups(t *testing.T, sp *settingsPage) []form.Group {
	t.Helper()
	for _, sec := range sp.buildRoutingSections() {
		if sec.Title == routingModelsTitle {
			return sec.Groups
		}
	}
	t.Fatalf("missing %q section", routingModelsTitle)
	return nil
}

// routingModelsValues maps each quality label in a group to its displayed model.
func routingModelsValues(g form.Group) map[string]string {
	out := map[string]string{}
	for _, f := range g.Fields {
		out[f.Label()] = f.Display()
	}
	return out
}

func routingModelsGroup(t *testing.T, sp *settingsPage, titlePrefix string) form.Group {
	t.Helper()
	var titles []string
	for _, g := range routingModelsGroups(t, sp) {
		if strings.HasPrefix(g.Title, titlePrefix) {
			return g
		}
		titles = append(titles, g.Title)
	}
	t.Fatalf("no group with prefix %q in %q", titlePrefix, titles)
	return form.Group{}
}

func TestRoutingModelsSectionIsSeparateAndLast(t *testing.T) {
	sp := routingModelsPage(t)
	sections := sp.buildRoutingSections()
	if len(sections) != 3 || sections[0].Title != "Model tiers" || sections[1].Title != "Task routing" || sections[2].Title != routingModelsTitle {
		t.Fatalf("unexpected sections: %d", len(sections))
	}
	// Model names must not appear in the two editing sections.
	styles := theme.NewStyles(sp.palette)
	editing := ansi.Strip(form.New(sections[:2]).View(110, sp.palette, styles))
	for _, model := range []string{"gpt-light", "DeepSeek-V4-Flash-0731", "local-everyday"} {
		if strings.Contains(editing, model) {
			t.Fatalf("model %q leaked into an editing section", model)
		}
	}
}

func TestRoutingModelsListsEachAccountWithItsModels(t *testing.T) {
	sp := routingModelsPage(t)
	groups := routingModelsGroups(t, sp)
	// Accounts that routing uses come first, in routing order; unused ones follow.
	wantTitles := []string{"openai — work  ·  Primary", "deepinfra — infra  ·  Secondary", "mistral — spare  ·  " + routingUnusedByTier, "Local  ·  llama_server"}
	for i, want := range wantTitles {
		if groups[i].Title != want {
			t.Fatalf("group %d title = %q, want %q", i, groups[i].Title, want)
		}
	}
	got := routingModelsValues(groups[1])
	want := map[string]string{"Light": "deepseek-ai/DeepSeek-V4-Flash-0731", "Standard": "zai-org/GLM-5.3-Flash", "Premium": "zai-org/GLM-5.3"}
	for label, model := range want {
		if got[label] != model {
			t.Fatalf("infra %s = %q, want %q", label, got[label], model)
		}
	}
	// A quality with no model says so; it must not render as "(unset)".
	spare := routingModelsValues(groups[2])
	if spare["Light"] != routingNoModel || spare["Standard"] != "mistral-standard" || spare["Premium"] != routingNoModel {
		t.Fatalf("spare models = %v", spare)
	}
}

func TestRoutingModelsShowsLocalRuntimeModels(t *testing.T) {
	sp := routingModelsPage(t)
	local := routingModelsValues(routingModelsGroup(t, sp, "Local"))
	// Light, Standard and Premium map to the fast_light, everyday and
	// most_capable local slots. Transport prefixes are removed.
	if local["Light"] != "local-light" || local["Standard"] != "local-everyday" || local["Premium"] != "local-capable" {
		t.Fatalf("local models = %v", local)
	}
	// An empty runtime name defaults to llama_server, as the server does.
	sp.cfg.OpenRuntime = ""
	if g := routingModelsGroup(t, sp, "Local"); g.Title != "Local" || routingModelsValues(g)["Standard"] != "local-everyday" {
		t.Fatalf("default runtime group = %q %v", g.Title, routingModelsValues(g))
	}
	// Without a config snapshot the section still renders and says why.
	sp.cfg = nil
	g := routingModelsGroup(t, sp, "Local")
	if len(g.Fields) != 1 || !strings.Contains(g.Fields[0].Display(), "not available") {
		t.Fatalf("missing-config group = %+v", routingModelsValues(g))
	}
}

func TestRoutingModelsRolesFollowRoutingOrderAndRedirects(t *testing.T) {
	sp := routingModelsPage(t)
	sp.routingDraft.SetPrimaryBackupAccounts([]string{"infra"})
	sp.routingDraft.SecondaryBackup = "gone"
	sp.routingDraft.SecondaryRedirect = "primary"
	sp.routingDraft.LocalRedirect = "secondary"
	groups := routingModelsGroups(t, sp)
	wantTitles := []string{
		"openai — work  ·  Primary account 1",
		// One account can serve more than one tier; every use is listed.
		"deepinfra — infra  ·  Primary account 2, Secondary (redirected to Primary)",
		"gone (unavailable)  ·  Secondary backup (redirected to Primary)",
		"mistral — spare  ·  " + routingUnusedByTier,
		// Redirect chains resolve to the final tier.
		"Local  ·  llama_server (redirected to Primary)",
	}
	for i, want := range wantTitles {
		if groups[i].Title != want {
			t.Fatalf("group %d title = %q, want %q", i, groups[i].Title, want)
		}
	}
	if v := groups[2].Fields[0].Display(); !strings.Contains(v, "Account not found") {
		t.Fatalf("missing account row = %q", v)
	}
}

// routingModelsConfigServer reports local model slots and counts GetConfig calls.
type routingModelsConfigServer struct {
	proto.UnimplementedAgentServer
	calls atomic.Int32
	fail  atomic.Bool
}

func (s *routingModelsConfigServer) GetConfig(context.Context, *proto.GetConfigRequest) (*proto.GetConfigResponse, error) {
	s.calls.Add(1)
	if s.fail.Load() {
		return nil, errors.New("fixture config unavailable")
	}
	return &proto.GetConfigResponse{OpenRuntime: "ollama", ModelTiers: map[string]string{"ollama.everyday": "qwen3:8b"}}, nil
}

func routingModelsLivePage(t *testing.T, fail bool) (*settingsPage, *routingModelsConfigServer) {
	t.Helper()
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	server := grpc.NewServer()
	stub := &routingModelsConfigServer{}
	stub.fail.Store(fail)
	proto.RegisterAgentServer(server, stub)
	go server.Serve(listener)
	t.Cleanup(server.Stop)
	client, err := agentclient.DialExisting(context.Background(), listener.Addr().String())
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { client.Close() })
	themes, active := scopeTestThemes(t)
	sp, _ := newScopedSettingsPage(client, active.Palette, theme.NewStyles(active.Palette), "palette:accent", 100, 40, themes, active, scopeRouting)
	return sp, stub
}

func TestRoutingTabLoadsLocalModelsOnce(t *testing.T) {
	sp, stub := routingModelsLivePage(t, false)
	local := routingModelsGroup(t, sp, "Local")
	if local.Title != "Local  ·  ollama" || routingModelsValues(local)["Standard"] != "qwen3:8b" {
		t.Fatalf("local group = %q %v", local.Title, routingModelsValues(local))
	}
	// Reloads after each commit must reuse the snapshot.
	sp.snapshotSections()
	sp.snapshotSections()
	if n := stub.calls.Load(); n != 1 {
		t.Fatalf("GetConfig calls = %d, want 1", n)
	}
}

func TestRoutingTabRendersWhenConfigFetchFails(t *testing.T) {
	sp, stub := routingModelsLivePage(t, true)
	if titles := sectionTitles(sp); len(titles) != 3 || titles[0] != "Model tiers" {
		t.Fatalf("a failed config fetch replaced the page: %v", titles)
	}
	local := routingModelsGroup(t, sp, "Local")
	if !strings.Contains(local.Fields[0].Display(), "not available") {
		t.Fatalf("local group = %v", routingModelsValues(local))
	}
	// A failed fetch is not retried on each reload.
	sp.snapshotSections()
	if n := stub.calls.Load(); n != 1 {
		t.Fatalf("GetConfig calls = %d, want 1", n)
	}
}

func TestRoutingModelsWithoutAccounts(t *testing.T) {
	sp := routingUXPage(t)
	groups := routingModelsGroups(t, sp)
	if groups[0].Title != "Accounts" || !strings.Contains(groups[0].Fields[0].Display(), "No accounts configured") {
		t.Fatalf("empty state = %q %q", groups[0].Title, groups[0].Fields[0].Display())
	}
	if groups[1].Title != "Local" {
		t.Fatalf("local group missing from empty state: %q", groups[1].Title)
	}
}

func TestRoutingModelsRendersWithinWidthAndIsInert(t *testing.T) {
	sp := routingModelsPage(t)
	styles := theme.NewStyles(sp.palette)
	for _, width := range []int{48, 80, 110} {
		view := ansi.Strip(form.New(sp.buildRoutingSections()).View(width, sp.palette, styles))
		for _, want := range []string{routingModelsTitle, "DeepSeek-V4-Flash-0731", "local-everyday"} {
			if !strings.Contains(view, want) {
				t.Fatalf("width %d: view lacks %q", width, want)
			}
		}
		if strings.Contains(view, "(unset)") {
			t.Fatalf("width %d leaks (unset)", width)
		}
		for _, line := range strings.Split(view, "\n") {
			if ansi.StringWidth(line) > width {
				t.Fatalf("width %d overflow: %q", width, line)
			}
		}
	}
	// Every remaining row is either a read-only informational row or an
	// activatable pick row: account-quality rows open the Cloud catalog and
	// Local rows open the Local Models tier picker (neither edits routing
	// directly).
	for _, g := range routingModelsGroups(t, sp) {
		for _, f := range g.Fields {
			isPick := strings.HasPrefix(f.Key(), "routing-cloud-pick-") ||
				strings.HasPrefix(f.Key(), "routing-local-pick-")
			if isPick {
				if _, ok := f.(*form.RowField); !ok {
					t.Fatalf("field %q is not an activatable row", f.Key())
				}
				continue
			}
			if _, ok := f.(*form.ReadOnlyField); !ok {
				t.Fatalf("field %q is editable", f.Key())
			}
		}
	}
	if sp.routingDirty {
		t.Fatal("building the section marked routing dirty")
	}
	if testing.Verbose() {
		t.Log("\n" + ansi.Strip(form.New(sp.buildRoutingSections()[2:]).View(100, sp.palette, styles)))
	}
}
