package main

import (
	"cercano/source/server/internal/agenttools"
	projectctx "cercano/source/server/internal/context"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/engine"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/localruntime"
	mcphost "cercano/source/server/internal/mcp_host"
	"cercano/source/server/internal/secrets"
	"cercano/source/server/internal/server"
	"cercano/source/server/internal/toolstack"
	"cercano/source/server/internal/worker"
	"cercano/source/server/pkg/config"
	"cercano/source/server/pkg/proto"
	"context"
	"errors"
	"path/filepath"
	"reflect"
	"strings"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
)

// Inference/embedding calls terminate in these in-memory transports. Prepared
// constructor tests use temporary stores and injected credential/runtime factories;
// they do not use native credentials or production runtime services.
type compositionRunner struct {
	name  string
	calls int
}

func (r *compositionRunner) Name() string { return r.name }
func (r *compositionRunner) Process(_ context.Context, _ *agent.Request) (*agent.Response, error) {
	r.calls++
	return &agent.Response{Output: r.name}, nil
}

type compositionEmbedding struct {
	calls int
	model string
	err   error
}

func (e *compositionEmbedding) Name() string { return "memory" }
func (e *compositionEmbedding) Embed(_ context.Context, model, _ string) ([]float64, error) {
	e.calls++
	e.model = model
	return []float64{1, 0}, e.err
}

func TestProductionCompositionLazyRouting(t *testing.T) {
	t.Setenv("CERCANO_DISABLE_CREDENTIALS", "1")
	// Both callers supply the same graph inputs; lifecycle policy is outside this
	// slice. Explicit memory sessions are created per composition, not globally.
	for _, mode := range []string{"ordinary", "prepared-local"} {
		t.Run(mode, func(t *testing.T) {
			open, cloud := &compositionRunner{name: "open"}, &compositionRunner{name: "cloud"}
			embedding := &compositionEmbedding{}
			graph := composeProductionRouting(productionRoutingDependencies{
				open: open, cloud: cloud, embedder: embedding, embeddingModel: "fixture-embed",
				cloudFactory: func(context.Context, string, string, string, string) (agent.TurnRunner, error) {
					t.Fatal("unexpected provider construction")
					return nil, nil
				},
			})
			if graph.sessions == nil || graph.coordinator == nil || graph.router == nil {
				t.Fatal("incomplete production routing graph")
			}
			if embedding.calls != 0 {
				t.Fatal("composition eagerly invoked embedding transport")
			}
			tiers := graph.router.Tiers()
			if tiers.Open != open || tiers.Cloud != cloud {
				t.Fatal("providers not preserved")
			}
			response, err := tiers.Open.Process(context.Background(), &agent.Request{Input: "fixture"})
			if err != nil || response.Output != "open" || open.calls != 1 || cloud.calls != 0 {
				t.Fatalf("direct open transport: %v, %v", response, err)
			}
			if embedding.calls != 0 {
				t.Fatal("direct lane initialized classifier")
			}
			if _, err := graph.router.ClassifyIntent(&agent.Request{Input: "fixture"}); err != nil {
				t.Fatal(err)
			}
			if embedding.calls == 0 || embedding.model != "fixture-embed" {
				t.Fatal("classifier did not use injected embedding transport/model")
			}
		})
	}
}

func TestProductionCompositionFailureAndIsolation(t *testing.T) {
	t.Setenv("CERCANO_DISABLE_CREDENTIALS", "1")
	failed := &compositionEmbedding{err: errors.New("fixture transport unavailable")}
	first := composeProductionRouting(productionRoutingDependencies{open: &compositionRunner{name: "first"}, embedder: failed})
	second := composeProductionRouting(productionRoutingDependencies{open: &compositionRunner{name: "second"}, classificationDisabled: true, embedder: &compositionEmbedding{}})
	if first.sessions == second.sessions || first.coordinator == second.coordinator || first.router == second.router {
		t.Fatal("composition shared invocation-local state")
	}
	for i := 0; i < 2; i++ {
		_, err := first.router.ClassifyIntent(&agent.Request{Input: "fixture"})
		if err == nil || !strings.Contains(err.Error(), "fixture transport unavailable") {
			t.Fatalf("embedding failure hidden: %v", err)
		}
	}
	if failed.calls != 1 {
		t.Fatalf("initialization failure retried: %d", failed.calls)
	}
	if _, err := second.router.ClassifyIntent(&agent.Request{Input: "fixture"}); err == nil || !strings.Contains(err.Error(), "local embedding classification is disabled") {
		t.Fatalf("cloud-only policy lost: %v", err)
	}
	replacement := &compositionRunner{name: "replacement"}
	second.router.SetOpenProvider(replacement)
	if first.router.Tiers().Open.Name() != "first" || second.router.Tiers().Open != replacement {
		t.Fatal("provider update leaked across compositions")
	}
}

// This checks shared concrete agent construction, exact store binding and service
// registration, not production opener, worker execution, provider, transport or
// lifecycle parity. The prepared graph is built below the credential admission
// boundary with an explicit temporary store.
func TestProductionCompositionSharedServiceRegistrationParity(t *testing.T) {
	t.Setenv("CERCANO_DISABLE_CREDENTIALS", "1")
	t.Setenv("HOME", t.TempDir())
	routing := composeProductionRouting(productionRoutingDependencies{open: &compositionRunner{name: "memory"}, classificationDisabled: true})
	store, err := conversation.Open(":memory:")
	if err != nil {
		t.Fatal(err)
	}
	defer store.Close()
	a, loader, err := composeProductionAgent(routing, store, config.Defaults(), productionScheduling{})
	if err != nil {
		t.Fatal(err)
	}
	logs := t.TempDir()
	ordinary := server.NewServerWithLogs(a, routing.router, routing.coordinator, nil, engine.NewEngineRegistry(), filepath.Join(logs, "ordinary-routing.jsonl"), filepath.Join(logs, "ordinary-failures.jsonl"))
	defer ordinary.Shutdown()
	if err := ordinary.SetSecrets(secrets.NewMemory()); err != nil {
		t.Fatal(err)
	}
	if err := ordinary.SetConfigPersistence("", config.Defaults()); err != nil {
		t.Fatal(err)
	}
	ordinary.SetOpenLLMProvider(&developmentSyntheticProvider{})
	bindProductionAgent(ordinary, a, loader, agent.NewStaticPermissionStore(agent.ModeStrict), agent.NewPendingDecisions())
	if err := composeProductionServices(ordinary, a, loader, toolstack.EngineDeps{}, productionExecutionPolicy{legacy: true}); err != nil {
		t.Fatal(err)
	}
	if a.PersistentStore() != store {
		t.Fatal("composition replaced caller store")
	}
	if got := ordinary.GoogleLifecycle().PrivateToolsState(); got != "setup-required" {
		t.Fatalf("ordinary production activated packaged runtime: %s", got)
	}
	o, _ := developmentProductionFixture(t)
	spawn, err := worker.NewSpawnPolicy(worker.SpawnOptions{GenerationDir: o.Generation, ManifestPath: filepath.Join(o.Generation, "manifest.json"), HostInstance: o.Host, ResourceRoot: o.RuntimeRoot})
	if err != nil {
		t.Fatal(err)
	}
	policy := productionExecutionPolicy{prepared: &spawn}
	preparedRouting := composeProductionRouting(productionRoutingDependencies{open: &compositionRunner{name: "memory"}, classificationDisabled: true})
	var preparedLoader *projectctx.Loader
	var preparedAgent *agent.Agent
	var preparedStore conversation.Store
	prepared, err := server.NewPreparedDurableServer(context.Background(), server.PreparedServerOptions{
		Coexistence: server.CoexistenceOptions{
			StorePath: filepath.Join(o.State, "conversations.db"), Build: "registration-test", Host: o.Host,
			Contract:           conversation.DevelopmentCoexistenceDeclaration(),
			CloseParticipation: func(context.Context) error { return nil },
		},
		Config: config.Defaults(), Secrets: secrets.NewMemory(),
		RoutingPath: filepath.Join(logs, "prepared-routing.jsonl"), FailurePath: filepath.Join(logs, "prepared-failures.jsonl"),
		Agent: func(st conversation.Store) (*agent.Agent, error) {
			preparedStore = st
			var err error
			preparedAgent, preparedLoader, err = composeProductionAgent(preparedRouting, st, config.Defaults(), productionScheduling{})
			return preparedAgent, err
		},
	}, preparedRouting.router, preparedRouting.coordinator, nil, engine.NewEngineRegistry())
	if err != nil {
		t.Fatal(err)
	}
	defer preparedStore.Close()
	defer prepared.Shutdown()
	prepared.SetOpenLLMProvider(&developmentSyntheticProvider{})
	bindProductionAgent(prepared, preparedAgent, preparedLoader, agent.NewStaticPermissionStore(agent.ModeStrict), agent.NewPendingDecisions())
	if err := composeProductionServices(prepared, preparedAgent, preparedLoader, toolstack.EngineDeps{}, policy); err != nil {
		t.Fatal(err)
	}
	if err := policy.install(prepared); err != nil {
		t.Fatal(err)
	}
	if preparedAgent.PersistentStore() != preparedStore || preparedStore == store {
		t.Fatal("shared service composition replaced or shared the prepared store")
	}
	// Both real server constructors consume the same concrete agent graph. The
	// prepared callback's store must survive binding and capability installation.
	for _, a := range []*agent.Agent{a, preparedAgent} {
		a.RecordContextUsage("same-conversation", "fixture-model", 42, 7)
		if used, _ := a.GetContextUsage(context.Background(), "same-conversation"); used != 49 {
			t.Fatalf("production context meter missing: used=%d", used)
		}
	}
	a.RecordContextUsage("same-conversation", "fixture-model", 100, 1)
	if used, _ := preparedAgent.GetContextUsage(context.Background(), "same-conversation"); used != 49 {
		t.Fatalf("meter state shared between hosts: used=%d", used)
	}
	if loader == preparedLoader {
		t.Fatal("context loader shared between hosts")
	}

	mcpOpens := 0
	cleanup, err := composeProductionMCP(prepared, o.State, productionMCPDependencies{
		newManager: func(reg *agenttools.Registry, dir string, wait time.Duration) *mcphost.Manager {
			mcpOpens++
			return mcphost.New(reg, dir, wait)
		},
	}, policy)
	if err != nil {
		t.Fatal(err)
	}
	defer cleanup()
	if mcpOpens != 1 {
		t.Fatal("prepared composition omitted its ordinary MCP manager")
	}
	names := func(s *server.Server) map[string]bool {
		listed, err := s.ListTools(context.Background(), &proto.ListToolsRequest{})
		if err != nil {
			t.Fatal(err)
		}
		result := map[string]bool{}
		for _, tool := range listed.Tools {
			result[tool.Name] = true
		}
		return result
	}
	left, right := names(ordinary), names(prepared)
	if len(left) == 0 || !reflect.DeepEqual(left, right) {
		t.Fatalf("service registrations differ: ordinary=%v prepared=%v", left, right)
	}
}

// Disabled credentials must refuse production admission before even injected
// dependency factories. Do not bypass this boundary to test graph registration.
func TestProductionCompositionDisabledAdmissionRefusal(t *testing.T) {
	t.Setenv("CERCANO_DISABLE_CREDENTIALS", "1")
	t.Setenv("HOME", t.TempDir())
	o, auth := developmentProductionFixture(t)
	secretOpens, runtimeConnects, providerOpens, mcpOpens := 0, 0, 0, 0
	srv, cleanup, err := newProductionDevelopmentHostWithDependencies(context.Background(), o, auth, developmentProductionDependencies{
		openSecrets: func() (secrets.Store, error) { secretOpens++; return secrets.NewMemory(), nil },
		connectRuntime: func(context.Context, config.Config, string, string) (localruntime.Manager, func() error, error) {
			runtimeConnects++
			return localruntime.NewManager(), func() error { return nil }, nil
		},
		newOpenProvider: func(localruntime.Manager, config.Config) (inference.Provider, error) {
			providerOpens++
			return &developmentSyntheticProvider{}, nil
		},
		mcp: productionMCPDependencies{newManager: func(*agenttools.Registry, string, time.Duration) *mcphost.Manager { mcpOpens++; return nil }},
	})
	if srv != nil {
		defer srv.Shutdown()
	}
	if cleanup != nil {
		defer cleanup.Wait(context.Background())
	}
	if !errors.Is(err, secrets.ErrDisabled) || !strings.Contains(err.Error(), "open read-only credentials") || srv != nil || cleanup != nil {
		t.Fatalf("expected disabled production admission: server=%v cleanup=%t err=%v", srv, cleanup != nil, err)
	}
	if secretOpens != 0 || runtimeConnects != 0 || providerOpens != 0 || mcpOpens != 0 {
		t.Fatalf("disabled admission entered factories: secrets=%d runtime=%d provider=%d mcp=%d", secretOpens, runtimeConnects, providerOpens, mcpOpens)
	}
}

func TestProductionCompositionPolicyFailsBeforeAssembly(t *testing.T) {
	t.Setenv("CERCANO_DISABLE_CREDENTIALS", "1")
	for _, policy := range []productionExecutionPolicy{{}, {legacy: true, prepared: &worker.SpawnPolicy{}}, {prepared: &worker.SpawnPolicy{}}, {installed: &worker.SpawnPolicy{}}, {legacy: true, installed: &worker.SpawnPolicy{}}, {prepared: &worker.SpawnPolicy{}, installed: &worker.SpawnPolicy{}}} {
		// Nil dependencies would panic if dispatch/capability assembly or worker
		// installation ran before policy validation.
		if err := composeProductionServices(nil, nil, nil, toolstack.EngineDeps{}, policy); err == nil || strings.Contains(err.Error(), "dependencies required") {
			t.Fatalf("policy must fail before service dependencies: %v", err)
		}
		if err := policy.install(nil); err == nil {
			t.Fatal("invalid worker policy accepted")
		}
	}
	o, auth := developmentProductionFixture(t)
	o.Generation = "relative-invalid-generation"
	calls := 0
	_, _, err := newProductionDevelopmentHostWithDependencies(context.Background(), o, auth, developmentProductionDependencies{
		openSecrets: func() (secrets.Store, error) { calls++; return secrets.NewMemory(), nil },
	})
	if err == nil || calls != 0 {
		t.Fatalf("worker preflight did not precede dependencies: calls=%d err=%v", calls, err)
	}
}

func TestProductionCompositionAgentRequiresExactDependencies(t *testing.T) {
	t.Setenv("CERCANO_DISABLE_CREDENTIALS", "1")
	routing := composeProductionRouting(productionRoutingDependencies{open: &compositionRunner{name: "memory"}})
	if a, loader, err := composeProductionAgent(routing, nil, config.Defaults(), productionScheduling{}); err == nil || a != nil || loader != nil {
		t.Fatal("missing persistence accepted")
	}
	store, err := conversation.Open(":memory:")
	if err != nil {
		t.Fatal(err)
	}
	defer store.Close()
	if a, loader, err := composeProductionAgent(productionRouting{}, store, config.Defaults(), productionScheduling{}); err == nil || a != nil || loader != nil {
		t.Fatal("missing routing accepted")
	}
}
