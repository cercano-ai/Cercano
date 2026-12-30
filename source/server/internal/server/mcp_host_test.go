package server

import (
	"context"
	"testing"

	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"

	mcphost "cercano/source/server/internal/mcp_host"
	"cercano/source/server/pkg/proto"
)

type fakeMgr struct {
	created   string
	added     string
	removed   string
	restarted string
	enabled   []bool
}

func (f *fakeMgr) List() []mcphost.ServerStatus {
	return []mcphost.ServerStatus{{Name: "github", RegistrationID: "current", State: mcphost.StateReady, ToolCount: 3, Transport: mcphost.TransportStdio}}
}
func (f *fakeMgr) Add(_ context.Context, name string, _ mcphost.ServerConfig) error {
	f.added = name
	return nil
}
func (f *fakeMgr) Create(_ context.Context, name string, _ mcphost.ServerConfig) error {
	if name == f.created {
		return mcphost.ErrServerExists
	}
	f.created = name
	return nil
}
func (f *fakeMgr) Remove(_ context.Context, name string) error  { f.removed = name; return nil }
func (f *fakeMgr) Restart(_ context.Context, name string) error { f.restarted = name; return nil }

func TestListAndAddMcpServers(t *testing.T) {
	s := &Server{}
	s.SetMcpManager(&fakeMgr{})

	resp, err := s.ListMcpServers(context.Background(), &proto.ListMcpServersRequest{})
	if err != nil {
		t.Fatal(err)
	}
	if len(resp.Servers) != 1 || resp.Servers[0].Name != "github" || resp.Servers[0].State != "ready" {
		t.Fatalf("list = %+v", resp.Servers)
	}

	fm := &fakeMgr{}
	s.SetMcpManager(fm)
	if _, err := s.AddMcpServer(context.Background(), &proto.AddMcpServerRequest{
		Name: "fs", Command: "mcp-fs", Args: []string{"/tmp"},
	}); err != nil {
		t.Fatal(err)
	}
	if fm.added != "fs" {
		t.Fatalf("Add not called with fs: %q", fm.added)
	}
}

func TestRemoveAndRestartMcpServers(t *testing.T) {
	fm := &fakeMgr{}
	s := &Server{}
	s.SetMcpManager(fm)

	if _, err := s.RemoveMcpServer(context.Background(), &proto.RemoveMcpServerRequest{Name: "github"}); err != nil {
		t.Fatal(err)
	}
	if fm.removed != "github" {
		t.Fatalf("Remove not called with github: %q", fm.removed)
	}

	resp, err := s.RestartMcpServer(context.Background(), &proto.RestartMcpServerRequest{Name: "github"})
	if err != nil {
		t.Fatal(err)
	}
	if fm.restarted != "github" {
		t.Fatalf("Restart not called with github: %q", fm.restarted)
	}
	// tool_count is populated from the post-restart List() snapshot (github → 3).
	if resp.GetToolCount() != 3 {
		t.Fatalf("restart tool_count = %d, want 3", resp.GetToolCount())
	}
}

func TestMcpHandlersNilManager(t *testing.T) {
	s := &Server{} // no manager set
	if resp, _ := s.ListMcpServers(context.Background(), &proto.ListMcpServersRequest{}); len(resp.GetServers()) != 0 {
		t.Fatal("nil manager should list no servers")
	}
	if resp, _ := s.AddMcpServer(context.Background(), &proto.AddMcpServerRequest{Name: "x"}); resp.GetOk() {
		t.Fatal("nil manager Add should not be ok")
	}
	if resp, _ := s.RestartMcpServer(context.Background(), &proto.RestartMcpServerRequest{Name: "x"}); resp.GetOk() {
		t.Fatal("nil manager Restart should not be ok")
	}
}

func TestCreateMcpServer(t *testing.T) {
	ctx := context.Background()
	s := &Server{}
	req := &proto.AddMcpServerRequest{Name: "fs", Command: "fixture"}
	if resp, err := s.CreateMcpServer(ctx, req); err != nil || resp.GetOk() || resp.GetError() != "mcp host not enabled" {
		t.Fatalf("disabled: %v, %v", resp, err)
	}
	fm := &fakeMgr{}
	s.SetMcpManager(fm)
	if resp, err := s.CreateMcpServer(ctx, req); err != nil || !resp.GetOk() || fm.created != "fs" {
		t.Fatalf("create: %v, %v", resp, err)
	}
	if _, err := s.CreateMcpServer(ctx, req); status.Code(err) != codes.AlreadyExists || fm.added != "" {
		t.Fatalf("duplicate: %v, added=%q", err, fm.added)
	}
}

func (f *fakeMgr) RemoveRegistration(_ context.Context, name, id string) error {
	if name != "github" || id != "current" {
		return mcphost.ErrStaleRegistration
	}
	return nil
}
func (f *fakeMgr) RestartRegistration(_ context.Context, name, id string) (int, error) {
	if name != "github" || id != "current" {
		return 0, mcphost.ErrStaleRegistration
	}
	return 4, nil
}

func (f *fakeMgr) SetRegistrationEnabled(_ context.Context, name, id string, enabled bool) error {
	if name != "github" || id != "current" {
		return mcphost.ErrStaleRegistration
	}
	f.enabled = append(f.enabled, enabled)
	return nil
}

func TestSetMcpRegistrationEnabled(t *testing.T) {
	s := &Server{}
	req := &proto.SetMcpRegistrationEnabledRequest{Name: "github", RegistrationId: "current"}
	if resp, err := s.SetMcpRegistrationEnabled(t.Context(), req); err != nil || resp.GetOk() || resp.GetError() == "" {
		t.Fatal(resp, err)
	}
	f := &fakeMgr{}
	s.SetMcpManager(f)
	list, err := s.ListMcpServers(t.Context(), nil)
	if err != nil {
		t.Fatal(err)
	}
	// Presence matters: a disabled server must not look like an older agent.
	if got := list.Servers[0]; got.Enabled == nil || got.GetEnabled() || got.GetTransport() != "stdio" {
		t.Fatal(got)
	}
	for _, enabled := range []bool{false, true} {
		req.Enabled = enabled
		if resp, err := s.SetMcpRegistrationEnabled(t.Context(), req); err != nil || !resp.GetOk() {
			t.Fatal(resp, err)
		}
	}
	req.RegistrationId = "old"
	if _, err := s.SetMcpRegistrationEnabled(t.Context(), req); status.Code(err) != codes.FailedPrecondition {
		t.Fatal(err)
	}
	if len(f.enabled) != 2 || f.enabled[0] || !f.enabled[1] {
		t.Fatal(f.enabled)
	}
}

func TestGuardedMcpRegistration(t *testing.T) {
	ctx := t.Context()
	s := &Server{}
	f := &fakeMgr{}
	s.SetMcpManager(f)
	for _, id := range []string{"", "old"} {
		req := &proto.McpRegistrationRequest{Name: "github", RegistrationId: id}
		if _, err := s.RemoveMcpRegistration(ctx, req); status.Code(err) != codes.FailedPrecondition {
			t.Fatal(err)
		}
		if _, err := s.RestartMcpRegistration(ctx, req); status.Code(err) != codes.FailedPrecondition {
			t.Fatal(err)
		}
	}
	list, err := s.ListMcpServers(ctx, nil)
	if err != nil {
		t.Fatal(err)
	}
	req := &proto.McpRegistrationRequest{Name: "github", RegistrationId: list.Servers[0].RegistrationId}
	if resp, err := s.RestartMcpRegistration(ctx, req); err != nil || !resp.GetOk() || resp.GetToolCount() != 4 {
		t.Fatal(resp, err)
	}
	if resp, err := s.RemoveMcpRegistration(ctx, req); err != nil || !resp.GetOk() {
		t.Fatal(resp, err)
	}
	if f.removed != "" || f.restarted != "" {
		t.Fatal("name-only fallback")
	}
}
