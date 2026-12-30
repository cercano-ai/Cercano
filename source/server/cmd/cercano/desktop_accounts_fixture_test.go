package main

import (
	"fmt"
	"io"
	"net"
	"os"
	"path/filepath"
	"testing"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/credentialtest"
	"cercano/source/server/internal/engine"
	"cercano/source/server/internal/secrets"
	"cercano/source/server/internal/server"
	"cercano/source/server/pkg/config"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
)

// Host for the desktop's CloudAccountEditIntegrationTests, which builds and runs this
// test binary. Home and config are temporary and credentials stay in memory.
func TestDesktopAccountsFixture(t *testing.T) {
	if os.Getenv("CERCANO_DESKTOP_ACCOUNTS") == "" {
		t.Skip("run by the desktop tests")
	}
	credentialtest.Enable(t)
	dir := t.TempDir()
	path := filepath.Join(dir, "config.yaml")
	if err := os.WriteFile(path, []byte(`active_cloud_profile: work
secondary_cloud_profile: other
secondary_backup_cloud_profile: work
cloud_profiles:
  - name: work
    flavor: messages
    route: direct
    provider: anthropic
    base_url: https://provider.invalid
    source_connection_id: connection-1
    account_identity: {email: person@example.invalid}
    tier_overrides: {economy: small-model}
    image_model: image-model
  - name: other
    flavor: messages
    provider: anthropic
    base_url: https://provider.invalid
`), 0o600); err != nil {
		t.Fatal(err)
	}
	before, err := config.Load(path)
	if err != nil {
		t.Fatal(err)
	}
	store := secrets.NewMemory()
	for _, name := range []string{"work", "other"} {
		if err := store.Set(name, "fixture-key-"+name); err != nil {
			t.Fatal(err)
		}
	}
	routing := composeProductionRouting(productionRoutingDependencies{open: &compositionRunner{name: "fixture"}, classificationDisabled: true})
	srv := server.NewServerWithLogs(agent.NewAgent(routing.router, routing.coordinator), routing.router, routing.coordinator, nil,
		engine.NewEngineRegistry(), filepath.Join(dir, "routing"), filepath.Join(dir, "failures"))
	if err := srv.SetSecrets(store); err != nil {
		t.Fatal(err)
	}
	if err := srv.SetConfigPersistence(path, before); err != nil {
		t.Fatal(err)
	}
	transport := grpc.NewServer()
	pb.RegisterAgentServer(transport, srv)
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	go transport.Serve(listener)
	t.Cleanup(transport.Stop)
	fmt.Printf("\nREADY %s\n", listener.Addr())
	_, _ = io.Copy(io.Discard, os.Stdin) // the desktop closes stdin when it is done

	after, err := config.Load(path)
	if err != nil {
		t.Fatal(err)
	}
	want, _ := before.Profile("work")
	want = want.Clone()
	want.Label = "Client A"
	want.TierOverrides = map[config.CostTier]string{config.CostPremium: "large-model"}
	if got, _ := after.Profile("work"); !got.Equal(want) {
		t.Errorf("saved %+v, want %+v", got, want)
	}
	other, _ := before.Profile("other")
	if got, _ := after.Profile("other"); !got.Equal(other) {
		t.Errorf("other account changed: %+v", got)
	}
	if len(after.CloudProfiles) != 2 || after.ActiveCloudProfile != "work" || after.SecondaryCloudProfile != "other" || after.SecondaryBackupCloudProfile != "work" {
		t.Errorf("references changed: %+v", after)
	}
	names, err := store.List()
	if err != nil || len(names) != 2 {
		t.Errorf("credentials: %v %v", names, err)
	}
	for _, name := range []string{"work", "other"} {
		if key, _ := store.Get(name); key != "fixture-key-"+name {
			t.Errorf("credential for %s changed", name)
		}
	}
}
