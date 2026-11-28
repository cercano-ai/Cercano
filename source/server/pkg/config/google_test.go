package config

import (
	"gopkg.in/yaml.v3"
	"testing"
)

func TestGoogleConfigurationExplicitAndCloned(t *testing.T) {
	var c Config
	if e := yaml.Unmarshal([]byte("google_workspace:\n  enabled: true\n  connection: work\n  client_id: registered-test.apps.googleusercontent.com\n  client_secret: public-installed-client-metadata\n  topology: same-desktop\n  scopes_approved: true\n  scopes: [openid, email]\n"), &c); e != nil {
		t.Fatal(e)
	}
	if issue := c.GoogleWorkspace.SetupIssue(); issue != "" {
		t.Fatal(issue)
	}
	clone := c.Clone()
	clone.GoogleWorkspace.Scopes[0] = "different"
	if c.GoogleWorkspace.Scopes[0] != "openid" {
		t.Fatal("clone aliases scopes")
	}
	if (Config{}).GoogleWorkspace.SetupIssue() == "" {
		t.Fatal("enabled by default")
	}
	for _, mutate := range []func(*GoogleWorkspaceConfig){func(g *GoogleWorkspaceConfig) { g.Enabled = false }, func(g *GoogleWorkspaceConfig) { g.ClientID = "" }, func(g *GoogleWorkspaceConfig) { g.ClientSecret = "" }, func(g *GoogleWorkspaceConfig) { g.ScopesApproved = false }, func(g *GoogleWorkspaceConfig) { g.Scopes = []string{"openid"} }, func(g *GoogleWorkspaceConfig) { g.Scopes = []string{"openid", "email", "email"} }, func(g *GoogleWorkspaceConfig) { g.Topology = "remote" }, func(g *GoogleWorkspaceConfig) { g.Connection = "../bad" }} {
		g := c.GoogleWorkspace
		mutate(&g)
		if g.SetupIssue() == "" {
			t.Fatal("invalid configuration accepted", g)
		}
	}
}
