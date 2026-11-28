package mcphost

import (
	"encoding/json"
	"errors"
	"os"
	"path/filepath"
	"strings"

	"gopkg.in/yaml.v3"
)

// ServerConfig contains only non-secret HTTP routing references or a stdio launch.
type ServerConfig struct {
	Transport         string            `yaml:"transport,omitempty" json:"transport,omitempty"`
	Endpoint          string            `yaml:"endpoint,omitempty" json:"endpoint,omitempty"`
	CredentialRef     string            `yaml:"credentialRef,omitempty" json:"credentialRef,omitempty"`
	ConnectionID      string            `yaml:"connectionId,omitempty" json:"connectionId,omitempty"`
	AllowLoopbackHTTP bool              `yaml:"allowLoopbackHTTP,omitempty" json:"allowLoopbackHTTP,omitempty"`
	Command           string            `yaml:"command" json:"command"`
	Args              []string          `yaml:"args" json:"args"`
	Env               map[string]string `yaml:"env" json:"env"`
}

// Config is the parsed mcp.yaml. The YAML/JSON key is "mcpServers" to match
// Claude Code's .mcp.json shape.
type Config struct {
	Servers map[string]ServerConfig `yaml:"mcpServers" json:"mcpServers"`
}

// ToolName returns the model-facing tool name: mcp__<server>__<tool>. Double
// underscore because the Anthropic API rejects "/" in tool names.
func ToolName(server, tool string) string {
	return "mcp__" + server + "__" + tool
}

// DisplayName converts a model-facing mcp__a__b name to the human form
// mcp/a/b. Names without the mcp__ prefix pass through unchanged.
func DisplayName(fqName string) string {
	if !strings.HasPrefix(fqName, "mcp__") {
		return fqName
	}
	rest := strings.TrimPrefix(fqName, "mcp__")
	parts := strings.SplitN(rest, "__", 2)
	if len(parts) != 2 {
		return fqName
	}
	return "mcp/" + parts[0] + "/" + parts[1]
}

// LoadConfig reads <dir>/mcp.yaml as the canonical config and, if present,
// imports <dir>/mcp.json (Claude Code shape). On key collision YAML wins.
// Missing files are not an error — they yield an empty Config.
func LoadConfig(dir string) (Config, error) {
	out := Config{Servers: map[string]ServerConfig{}}

	if data, err := os.ReadFile(filepath.Join(dir, "mcp.json")); err == nil {
		var c Config
		if err := json.Unmarshal(data, &c); err != nil {
			return out, err
		}
		for k, v := range c.Servers {
			out.Servers[k] = v
		}
	} else if !os.IsNotExist(err) {
		return out, err
	}

	if data, err := os.ReadFile(filepath.Join(dir, "mcp.yaml")); err == nil {
		var c Config
		if err := yaml.Unmarshal(data, &c); err != nil {
			return out, err
		}
		for k, v := range c.Servers { // YAML overrides JSON
			out.Servers[k] = v
		}
	} else if !os.IsNotExist(err) {
		return out, err
	}

	for _, cfg := range out.Servers {
		if err := cfg.Validate(); err != nil {
			return Config{Servers: map[string]ServerConfig{}}, err
		}
	}
	return out, nil
}

// Validate prevents ambiguous routing and secret-bearing URL configuration.
func (c ServerConfig) Validate() error {
	switch c.Transport {
	case "", "stdio":
		if c.Endpoint != "" || c.CredentialRef != "" || c.ConnectionID != "" || c.AllowLoopbackHTTP {
			return errors.New("mcp: HTTP fields are incompatible with stdio")
		}
	case "http":
		if c.Command != "" || len(c.Args) != 0 || len(c.Env) != 0 {
			return errors.New("mcp: HTTP and stdio configuration are mutually exclusive")
		}
		if !validReference(c.CredentialRef) || !validReference(c.ConnectionID) {
			return errors.New("mcp: HTTP requires credential and connection references")
		}
		_, err := validateEndpoint(c.Endpoint, c.AllowLoopbackHTTP)
		return err
	default:
		return errors.New("mcp: unsupported transport")
	}
	return nil
}

func validReference(s string) bool {
	if len(s) == 0 || len(s) > 128 {
		return false
	}
	for _, r := range s {
		if !(r >= 'a' && r <= 'z' || r >= 'A' && r <= 'Z' || r >= '0' && r <= '9' || r == '-' || r == '_' || r == ':' || r == '.') {
			return false
		}
	}
	return true
}
