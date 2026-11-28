package config

import "strings"

// GoogleWorkspaceConfig contains public Desktop application metadata, not user
// credentials. No registration or permissions are supplied by Defaults. Scope
// approval is a human/release configuration gate, not a runtime consent bypass.
// Configuration changes require an agent restart.
type GoogleWorkspaceConfig struct {
	Enabled        bool     `yaml:"enabled,omitempty"`
	Connection     string   `yaml:"connection,omitempty"`
	ClientID       string   `yaml:"client_id,omitempty"`
	ClientSecret   string   `yaml:"client_secret,omitempty"` // Public Desktop client metadata.
	ScopesApproved bool     `yaml:"scopes_approved,omitempty"`
	Scopes         []string `yaml:"scopes,omitempty"`
	Topology       string   `yaml:"topology,omitempty"` // Only same-desktop is supported.
}

// SetupIssue is safe to show in internal status; never reflects config values.
func (g GoogleWorkspaceConfig) SetupIssue() string {
	if !g.Enabled {
		return "Enable Google Workspace only after application registration and scope approval"
	}
	if g.Topology != "same-desktop" {
		return "Google sign-in requires same-desktop browser and agent; remote/container topology is unsupported"
	}
	if strings.TrimSpace(g.Connection) == "" || strings.ContainsAny(g.Connection, "/\\ \t\r\n") {
		return "Configure a stable application-controlled Google connection identifier"
	}
	if !strings.HasSuffix(g.ClientID, ".apps.googleusercontent.com") || strings.ContainsAny(g.ClientID, " \t\r\n") || g.ClientID == ".apps.googleusercontent.com" || strings.TrimSpace(g.ClientSecret) == "" {
		return "Configure the genuine registered Cercano Google Desktop client ID and public installed-app client secret metadata"
	}
	if !g.ScopesApproved || len(g.Scopes) == 0 {
		return "Human approval of the complete supported-feature and identity scope set is required"
	}
	seen := map[string]bool{}
	for _, scope := range g.Scopes {
		if scope == "" || strings.ContainsAny(scope, " \t\r\n") || seen[scope] {
			return "Configure unique explicit Google OAuth scope values"
		}
		seen[scope] = true
	}
	if !seen["openid"] || !seen["email"] {
		return "Explicit human approval and configuration of openid and email identity scopes is required"
	}
	return ""
}
