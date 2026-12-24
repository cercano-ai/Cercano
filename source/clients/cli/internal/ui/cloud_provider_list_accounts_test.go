package ui

import (
	"strings"
	"testing"

	"cercano/source/server/pkg/agentclient"
)

// Regression: the Cloud provider list must render every configured account
// under a provider, not only the family's primary. Extra accounts render as
// indented sub-rows (buildCloudRowsFromProviders marks them SubProfile);
// the render loop used to skip them, hiding all but one account per provider.
func TestCloudProviderListShowsAllAccounts(t *testing.T) {
	profiles := []agentclient.CloudProfileInfo{
		{Name: "openai-responses", Flavor: "responses", Route: "chatgpt", AccountEmail: "b@wowzer.net"},
		{Name: "openai-responses-2", Flavor: "responses", Route: "chatgpt", AccountEmail: "bryan@qeetbarecords.com"},
		{Name: "openai-responses-3", Flavor: "responses", Route: "chatgpt", AccountEmail: "bryan@qeetbarecords.com"},
	}
	view := agentclient.CloudProvidersView{Providers: []agentclient.CloudProvider{{ID: "openai-responses", Label: "ChatGPT", Profiles: profiles}}}
	sp := cloudSamplePage()
	sp.profiles = profiles
	sp.cloudView = view

	section := sp.cloudProviderListSection()
	rows := map[string]string{}
	for _, f := range section.Fields {
		if id, ok := strings.CutPrefix(f.Key(), "cloud-row:profile:"); ok {
			rows[id] = f.Label()
		}
	}
	if len(rows) != 3 {
		t.Fatalf("provider list rendered %d account rows, want 3: %v", len(rows), rows)
	}
	if label := rows["openai-responses"]; label != "OpenAI — b@wowzer.net" {
		t.Fatalf("primary row label = %q, want family label with account identity %q", label, "OpenAI — b@wowzer.net")
	}
	// A single-account provider keeps its bare family label.
	single := cloudSamplePage()
	single.profiles = profiles[:1]
	single.cloudView = view
	single.cloudView.Providers[0].Profiles = profiles[:1]
	section = single.cloudProviderListSection()
	for _, f := range section.Fields {
		if f.Key() == "cloud-row:profile:openai-responses" {
			if got := f.Label(); got != "OpenAI" {
				t.Fatalf("single-account provider label = %q, want bare family label %q", got, "OpenAI")
			}
			return
		}
	}
	t.Fatal("openai-responses row missing from single-account provider list")
	for _, id := range []string{"openai-responses-2", "openai-responses-3"} {
		label, ok := rows[id]
		if !ok {
			t.Fatalf("sub-account %s missing from provider list", id)
		}
		if !strings.HasPrefix(label, profileSubIndent) {
			t.Fatalf("sub-account %s not rendered indented: %q", id, label)
		}
		if !strings.Contains(label, "bryan@qeetbarecords.com") || !strings.Contains(label, id) {
			t.Fatalf("sub-account %s label does not identify the account: %q", id, label)
		}
	}
}
