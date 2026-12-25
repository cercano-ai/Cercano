package ui

import (
	"strings"
	"testing"

	"cercano/source/server/pkg/agentclient"
)

// Regression: a provider with several accounts must render as a provider
// label ("OpenAI") followed by one indented row per account — every account
// visible, no mixed provider/account naming. Earlier shapes hid all but the
// primary account entirely, or labeled rows with a mix of "OpenAI" and
// "ChatGPT" prefixes.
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
	type row struct{ key, label string }
	var got []row
	for _, f := range section.Fields {
		if id, ok := strings.CutPrefix(f.Key(), "cloud-row:"); ok {
			got = append(got, row{id, f.Label()})
		}
	}
	want := []row{
		{"family:openai-responses", "OpenAI"},
		{"profile:openai-responses", profileSubIndent + "b@wowzer.net"},
		{"profile:openai-responses-2", profileSubIndent + "bryan@qeetbarecords.com (openai-responses-2)"},
		{"profile:openai-responses-3", profileSubIndent + "bryan@qeetbarecords.com (openai-responses-3)"},
	}
	if len(got) != len(want) {
		t.Fatalf("provider list rendered %d rows, want %d: %+v", len(got), len(want), got)
	}
	for i := range want {
		if got[i] != want[i] {
			t.Fatalf("row %d = %+v, want %+v", i, got[i], want[i])
		}
	}
}

// A single-account provider gets the same treatment: provider heading, then
// one account row under it.
func TestCloudProviderListSingleAccountAlsoHeaded(t *testing.T) {
	profiles := []agentclient.CloudProfileInfo{
		{Name: "openai-responses", Flavor: "responses", Route: "chatgpt", AccountEmail: "b@wowzer.net"},
	}
	view := agentclient.CloudProvidersView{Providers: []agentclient.CloudProvider{{ID: "openai-responses", Label: "ChatGPT", Profiles: profiles}}}
	sp := cloudSamplePage()
	sp.profiles = profiles
	sp.cloudView = view

	section := sp.cloudProviderListSection()
	type row struct{ key, label string }
	var got []row
	for _, f := range section.Fields {
		if id, ok := strings.CutPrefix(f.Key(), "cloud-row:"); ok {
			got = append(got, row{id, f.Label()})
		}
	}
	want := []row{
		{"family:openai-responses", "OpenAI"},
		{"profile:openai-responses", profileSubIndent + "b@wowzer.net"},
	}
	if len(got) != len(want) {
		t.Fatalf("provider list rendered %d rows, want %d: %+v", len(got), len(want), got)
	}
	for i := range want {
		if got[i] != want[i] {
			t.Fatalf("row %d = %+v, want %+v", i, got[i], want[i])
		}
	}
}

// Selecting a family heading does nothing: no editor opens, nothing closes.
func TestCloudFamilyHeadingNotSelectable(t *testing.T) {
	profiles := []agentclient.CloudProfileInfo{
		{Name: "work-anthropic", Flavor: "messages", Route: "subscription"},
		{Name: "personal-anthropic", Flavor: "messages", HasKey: true},
	}
	view := agentclient.CloudProvidersView{Providers: []agentclient.CloudProvider{{ID: "anthropic", Label: "anthropic", Profiles: profiles}}}
	sp := cloudSamplePage()
	sp.profiles = profiles
	sp.cloudView = view
	sp.selectCloudRow("profile:personal-anthropic")
	before := sp.cloudSelected
	sp.selectCloudRow("family:anthropic")
	if sp.cloudSelected != before {
		t.Fatalf("selecting a family heading changed selection: %q -> %q", before, sp.cloudSelected)
	}
}
