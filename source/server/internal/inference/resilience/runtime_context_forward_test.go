package resilience

import (
	"context"
	"testing"

	"cercano/source/server/internal/llm"
)

// fakeRuntimeProvider is a local-runtime member: a scripted fake whose
// Name() marks it as the managed llama-server runtime and which exposes
// runtime-confirmed capacity through llm.RuntimeContextProvider.
type fakeRuntimeProvider struct {
	fakeProvider
	window     int
	instanceID string
}

func (f *fakeRuntimeProvider) RuntimeContext(_ context.Context, _ string, _ bool) (llm.RuntimeContext, error) {
	return llm.RuntimeContext{Window: f.window, InstanceID: f.instanceID}, nil
}

// A failover chain whose active member is the local runtime must resolve the
// member's runtime-confirmed capacity through the wrapper. Regression for
// secondary-destination dispatch being refused with "llama-server provider
// does not expose runtime-confirmed capacity": the wrapper forwarded
// Name()=="llama_server" but not the llm.RuntimeContextProvider interface.
func TestRuntimeContextForwardsToLocalMember(t *testing.T) {
	local := &fakeRuntimeProvider{fakeProvider{name: "llama_server"}, 131072, "llama-1"}
	cloud := &fakeProvider{name: "deepinfra"}
	chain := New(local, Options{Backup: cloud, BackupModelFor: func(string) string { return "backup-model" }})

	if chain.Name() != "llama_server" {
		t.Fatalf("chain Name() = %q, want the local member's name", chain.Name())
	}
	rc, err := llm.ResolveRuntimeContext(context.Background(), chain, "local-model", false)
	if err != nil {
		t.Fatalf("ResolveRuntimeContext through the chain failed: %v", err)
	}
	if rc.Window != 131072 || rc.InstanceID != "llama-1" {
		t.Fatalf("resolved RuntimeContext = %+v, want the member's confirmed window 131072/llama-1", rc)
	}
}

// When the primary is construction-unavailable the wrapper already
// impersonates the backup (Name/Capabilities); RuntimeContext must forward
// there too, so a local backup serving the chain still exposes capacity.
func TestRuntimeContextForwardsToBackupWhenPrimaryUnavailable(t *testing.T) {
	localBackup := &fakeRuntimeProvider{fakeProvider{name: "llama_server"}, 65536, "llama-2"}
	chain := New(&fakeProvider{name: "dead-cloud"}, Options{
		PrimaryUnavailable: true,
		Backup:            localBackup,
		BackupModelFor:    func(string) string { return "backup-model" },
	})

	if chain.Name() != "llama_server" {
		t.Fatalf("chain Name() = %q, want the backup's name", chain.Name())
	}
	rc, err := llm.ResolveRuntimeContext(context.Background(), chain, "local-model", true)
	if err != nil {
		t.Fatalf("ResolveRuntimeContext through the chain failed: %v", err)
	}
	if rc.Window != 65536 || rc.InstanceID != "llama-2" {
		t.Fatalf("resolved RuntimeContext = %+v, want the backup's confirmed window 65536/llama-2", rc)
	}
}

// Cloud-named members never need the interface: the resolver takes the
// catalog path (Name() != "llama_server") and returns a zero context, so a
// cloud-only chain still resolves without error.
func TestRuntimeContextCloudMembersResolveWithoutInterface(t *testing.T) {
	cloud := &fakeProvider{name: "anthropic"}
	chain := New(cloud, Options{Backup: &fakeProvider{name: "deepinfra"}, BackupModelFor: func(string) string { return "backup-model" }})

	rc, err := llm.ResolveRuntimeContext(context.Background(), chain, "claude-x", false)
	if err != nil {
		t.Fatalf("cloud-named chain must resolve without the runtime interface: %v", err)
	}
	if rc != (llm.RuntimeContext{}) {
		t.Fatalf("cloud-named chain resolved %+v, want the zero catalog-path context", rc)
	}
}
