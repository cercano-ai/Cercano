package server

import (
	"cercano/source/server/internal/chatroute"
	"cercano/source/server/internal/reasoningexperiment"
	"cercano/source/server/internal/routingwire"
	"cercano/source/server/internal/runtimecontrol"
	"cercano/source/server/internal/workadmission"
	"cercano/source/server/pkg/accountidentity"
	"cercano/source/server/pkg/approvaldisclosure"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"log"
	"net/url"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"runtime/debug"
	"slices"
	"sort"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"

	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/metadata"
	grpcstatus "google.golang.org/grpc/status"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/capabilities"
	"cercano/source/server/internal/capabilities/builtins"
	"cercano/source/server/internal/catalog"
	"cercano/source/server/internal/cloudfactory"
	"cercano/source/server/internal/compaction"
	"cercano/source/server/internal/compactiongen"
	projectctx "cercano/source/server/internal/context"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
	"cercano/source/server/internal/engine"
	"cercano/source/server/internal/failurelog"
	cfgsvc "cercano/source/server/internal/hostsvc/config"
	"cercano/source/server/internal/hostsvc/permissions"
	persistsvc "cercano/source/server/internal/hostsvc/persistence"
	"cercano/source/server/internal/hostsvc/providers"
	runtimessvc "cercano/source/server/internal/hostsvc/runtimes"
	toolssvc "cercano/source/server/internal/hostsvc/tools"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/inference/profilechain"
	"cercano/source/server/internal/llamacompat"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/localruntime"
	"cercano/source/server/internal/localruntime/catalogdefaults"
	"cercano/source/server/internal/localruntime/llamaserver"
	"cercano/source/server/internal/loop"
	mcphost "cercano/source/server/internal/mcp_host"
	"cercano/source/server/internal/mistralcatalog"
	"cercano/source/server/internal/mistralrscompat"
	"cercano/source/server/internal/modelevidence"
	"cercano/source/server/internal/modelmetadata"
	"cercano/source/server/internal/modelwindow"
	"cercano/source/server/internal/ollamacatalog"
	"cercano/source/server/internal/openmodels"
	"cercano/source/server/internal/protocols"
	"cercano/source/server/internal/retention"
	"cercano/source/server/internal/routinglog"
	runnersvc "cercano/source/server/internal/runner"
	"cercano/source/server/internal/secrets"
	"cercano/source/server/internal/sysram"
	"cercano/source/server/internal/taskrun"
	"cercano/source/server/internal/toolstack"
	"cercano/source/server/internal/usage"
	"cercano/source/server/internal/visionattach"
	"cercano/source/server/internal/visioninspect"
	"cercano/source/server/internal/watchdog"
	"cercano/source/server/internal/worker"
	"cercano/source/server/pkg/config"
	"cercano/source/server/pkg/proto"
	protobuf "google.golang.org/protobuf/proto"
)

// RouterCloudUpdater is the subset of the router interface the gRPC server
// needs to propagate a runtime cloud-provider swap. Both *agent.SmartRouter
// and *agent.LazyRouter satisfy this.
type RouterCloudUpdater interface {
	SetOpenProvider(p agent.TurnRunner)
	SetCloudProvider(p agent.TurnRunner)
	Tiers() agent.Tiers
}

type requestAccountingSnapshot struct {
	MessageTokens          int
	SystemTokens           int
	ToolSchemaTokens       int
	OutputReserveTokens    int
	EstimatedRequestTokens int
	ContextWindow          int
	ContextWindowKnown     bool
}

// McpManager is the subset of *mcphost.Manager the RPC handlers use. An
// interface so tests can inject a fake.
type McpManager = runtimessvc.McpManager

// Server is the gRPC server for the Agent service.
type Server struct {
	shutdownOnce          sync.Once
	shutdownErr           error
	watchAdmission        workadmission.Gate
	configWatchers        sync.WaitGroup
	diagnosticClose       sync.Once
	coexistence           *coexistenceLifecycle // ownership and ticket authority
	ordinaryGeneration    bool                  // ordinary service policy; set only by lifecycle attachment
	inputRequests         inputRequests
	pendingPrompts        pendingPromptHub
	configApplyMu         sync.Mutex // serializes publication and runtime activation on this host
	mistralMu             sync.Mutex
	mistralCatalog        *mistralcatalog.Store
	authenticationWaiters sync.Map
	// claudeLogins maps an in-flight Claude sign-in's login id to its paste
	// inbox (*claudeLogin); see SubmitClaudeLoginCode.
	claudeLogins sync.Map
	// chatgptCatalogBase overrides the codex backend base for the ChatGPT
	// model catalog. Empty means responses.CodexBaseURL; tests point it at a
	// fixture.
	chatgptCatalogBase string
	proto.UnimplementedAgentServer
	agent       *agent.Agent
	providerSvc providers.ComposableResolver // owns cloud/open providers, router, coordinator, registry, catalogManager
	// catalogRegistry is the pluggable model-catalog registry (HuggingFace /
	// Ollama backends, one active). Held on Server directly — browse runs
	// host-side; the worker doesn't discover models.
	catalogRegistry *catalog.Registry
	// evidenceResolver answers capability questions (context capacity, image
	// support) for the model a turn will actually talk to. Built lazily over
	// catalogRegistry; see modelEvidence().
	evidenceMu       sync.Mutex
	evidenceResolver *modelevidence.Resolver
	evidenceRegistry *catalog.Registry
	cfgSvc           cfgsvc.Service       // owns configPath, currentConfig, cfgMu, secrets
	openModels       *openmodels.Resolver // single effective-open-model resolver (override ⊕ catalog)
	// visionStore is the shared per-conversation image attachment store backing
	// vision-as-tool. The SAME instance is handed to the runner (which rewrites
	// image blocks to placeholders and registers them here) and to the
	// inspect_image VisionService (which looks them up), so the rewrite and the
	// lookup agree. Built once in NewServer. Non-persistent (V1): empty on
	// restart, so a resumed conversation's image IDs resolve to a clear reattach
	// message rather than crashing.
	visionStore     *visionattach.Store
	visionService   capabilities.VisionService // caching + fallback inspector over visionStore; backs inspect_image
	toolSvc         toolssvc.Catalog           // owns toolRegistry, capRegistry, dispatchEngine
	persistSvc      persistsvc.Service         // owns retentionSweeper, compactionGen, contextLoader
	permBroker      permissions.Broker
	permissionMu    sync.Mutex
	permissionGates map[permissionGateKey]*permissionGate
	// profileBroker owns the session's active capability profile — the read-only
	// planning fence today, and future named modes (brainstorm, execute, …). It
	// is orthogonal to permBroker (which owns the confirm-aggressiveness mode):
	// one names *which tools exist at all*, the other *whether we ask the human*.
	// Seeded at NewServer; switched via SetSessionProfile.
	profileBroker *agent.ProfileBroker
	profileMu     sync.Mutex // keeps the saved and live planning mode in step
	// rollover decides when to offer an agent-initiated session rollover and
	// enforces the decline/re-arm hysteresis. nil (or a zero-threshold config)
	// means the feature is off and no offer is ever emitted. Wired via
	// SetRolloverConfig from main.go.
	rollover               *rolloverManager
	runtimesSvc            runtimessvc.Supervisors // owns meridianMgr, runtimeManager, mcpManager
	watchdogAuditMu        sync.Mutex
	watchdogAudits         []watchdog.AuditLogger
	watchdogDeps           WatchdogDependencies
	watchdog               *watchdog.Watchdog // protocol-supervision gate; nil = disabled (default)
	retainedBudgetPauses   safePauseListing   // startup-only: prepared recovery waits for exact owner registration
	budgetReviewWorkerMode atomic.Bool        // startup mode selection; launch eligibility reads atomically
	// Two runners coexist so the front door can pick per turn. inProcessRunner is
	// always built (NewServer / SetPermissions) and is the embedded runnersvc.Core
	// the test suite constructs. workerRunner is nil until SelectExecutionMode
	// picks worker mode; when non-nil, every turn runs in a child process —
	// including MCP-involving turns, whose tools are proxied back to the host
	// (SetMCPBridge) rather than duplicated in the worker.
	inProcessRunner runnersvc.TurnRunner // in-process turn execution; rebuilt when perms arrive
	workerRunner    runnersvc.TurnRunner // worker-process execution; nil unless worker mode selected

	// usageSink records per-turn token usage for telemetry. Held here (in
	// addition to providerSvc) so the server can emit an aggregate usage event
	// for WORKER turns — the worker child's provider is never wrapped by
	// resolveMainProvider, so no usage would otherwise be recorded.
	attemptSinkMu      sync.RWMutex
	accountingReceiver worker.AccountingReceiver
	attemptSink        usage.AttemptSink
	usageSink          func(usage.Usage)
	routingLog         *routinglog.Writer
	failureLog         *failurelog.Writer

	requestAccountingMu sync.Mutex
	requestAccounting   map[string]requestAccountingSnapshot

	buildVersion string // surfaced in exported trajectory metadata
	// restartAgentNotice is the mode-appropriate follow-up text the
	// restart_agent capability reports after scheduling its self-bounce:
	// who relaunches the agent in this startup mode. Empty = ordinary
	// install (CLI reconnect loop relaunches); a development generation
	// host sets the pinned-session truth (restart the CLI; the launcher
	// starts a fresh host). Set via SetRestartAgentNotice before
	// InstallCapabilities; read once at capability wiring.
	restartAgentNotice string

	events *eventHub // server->client push fan-out (SubscribeEvents)

	// turnBroker owns the per-conversation turn-exclusivity registry. A new
	// turn supersedes any prior turn on the same conversation: the prior ctx is
	// canceled and its generation retired so its persistence and event emission
	// become no-ops while it unwinds. Prevents two turns interleaving history
	// writes or sharing one upstream (Meridian) session key.
	turnBroker *broker.Broker

	// taskRunMu guards host-owned background task execution. taskManager is
	// built lazily at first use (persistSvc + dispatch engine may not be wired
	// at NewServer time) and lives for the server's lifetime, independent of
	// any turn. Closed in Shutdown, before the persistence store goes down;
	// unfinished executions are then reconciled at the next start.
	preparedScheduling      *preparedScheduling // immutable after prepared construction
	workFenced              atomic.Bool
	taskFenceTarget         atomic.Pointer[taskrun.Manager]
	shutdownControl         func(bool) *proto.ShutdownAgentResponse
	taskRunMu               sync.RWMutex
	taskManager             *taskrun.Manager
	ownedTaskWakes          map[broker.Owner][]*ownedCompletionWake
	taskManagerClosed       bool
	taskCloseOnce           sync.Once
	taskCloseDone           chan struct{}
	taskWakeCtx             context.Context
	taskWakeCancel          context.CancelFunc
	taskWakeWG              sync.WaitGroup
	backgroundWorkAdmission func(context.Context) (context.Context, func(), error)
	taskWakePending         map[string]bool
	newChats                newChatRuns
	organizerReviews        organizerReviewRegistry
}

// beginTurn delegates to the turn broker. It registers a new turn for conv,
// superseding any turn already running there. Returns a ctx canceled when this
// turn is superseded or parent is done, this turn's generation, and a release
// func the caller must defer. Kept as a thin shim so existing call sites and
// server-package tests compile without change.
func (s *Server) beginTurn(parent context.Context, conv string) (context.Context, uint64, func()) {
	parent = s.accountingContext(parent, "main", conv)
	return s.turnBroker.BeginTurn(parent, conv)
}

// turnIsCurrent reports whether gen is still the live generation for conv.
// Delegator shim — logic lives in broker.Broker.IsCurrent.
func (s *Server) turnIsCurrent(conv string, gen uint64) bool {
	return s.turnBroker.IsCurrent(conv, gen)
}

// hasActiveTurn reports whether a turn is currently registered for conv.
// Delegator shim — logic lives in broker.Broker.HasActiveTurn.
func (s *Server) hasActiveTurn(conv string) bool {
	return s.turnBroker.HasActiveTurn(conv)
}

func (s *Server) recordRequestAccounting(conv string, snap requestAccountingSnapshot) {
	if s == nil || conv == "" || snap.EstimatedRequestTokens <= 0 {
		return
	}
	s.requestAccountingMu.Lock()
	defer s.requestAccountingMu.Unlock()
	if s.requestAccounting == nil {
		s.requestAccounting = map[string]requestAccountingSnapshot{}
	}
	s.requestAccounting[conv] = snap
}

// persistTurnContextUsage durably caches a turn's request accounting via the
// persistence service (which owns model/window resolution). The cache remains
// best effort for the turn response; the service accounts for uncertain writes
// on the foreground scope before ownership can drain.
func (s *Server) persistTurnContextUsage(ctx context.Context, conv string, acct runnersvc.RequestAccounting) {
	if s == nil || conv == "" || s.persistSvc == nil || acct.EstimatedRequestTokens <= 0 {
		return
	}
	s.persistSvc.RecordTurnContextUsage(ctx, conv, persistsvc.TurnContextUsage{
		Model: acct.Model, Provider: acct.Provider, RuntimeInstanceID: acct.RuntimeInstanceID,
		MessageTokens:          acct.MessageTokens,
		SystemTokens:           acct.SystemTokens,
		ToolSchemaTokens:       acct.ToolSchemaTokens,
		OutputReserveTokens:    acct.OutputReserveTokens,
		EstimatedRequestTokens: acct.EstimatedRequestTokens,
		ContextWindow:          acct.ContextWindow,
		ContextWindowKnown:     acct.ContextWindowKnown,
	})
}

func (s *Server) latestRequestAccounting(conv string) (requestAccountingSnapshot, bool) {
	if s == nil || conv == "" {
		return requestAccountingSnapshot{}, false
	}
	s.requestAccountingMu.Lock()
	defer s.requestAccountingMu.Unlock()
	snap, ok := s.requestAccounting[conv]
	return snap, ok
}

// SetContextLoader wires the project-context loader so the native tool-loop can
// include .cercano/context.md (and the working directory) in its system prompt.
func (s *Server) SetContextLoader(l *projectctx.Loader) { s.persistSvc.SetContextLoader(l) }

// SetDispatchEngine wires the unified dispatch engine so capability Services
// can dispatch one-shot co-processor work, and installs the agentic runner
// so Agentic dispatches can call agent.RunToolLoop without creating an import
// cycle between internal/dispatch and internal/agent.
// Call before InstallCapabilities.
func (s *Server) SetDispatchEngine(e *dispatch.Engine) {
	s.toolSvc.SetEngine(e)
	if profiles, ok := s.toolSvc.(interface {
		SetDispatchProfile(func(context.Context, string) (agent.Profile, error))
	}); ok {
		profiles.SetDispatchProfile(func(ctx context.Context, parent string) (agent.Profile, error) {
			if s.profileBroker == nil {
				return agent.Profile{}, nil
			}
			// Delegated work can continue before the chat's first turn here.
			if err := s.restorePlanning(ctx, parent); err != nil {
				return agent.Profile{}, err
			}
			return s.profileBroker.Active(parent), nil
		})
	}
	s.ensureTaskManager()
}

// SetToolRegistry attaches the agent's tool registry. The CLI's /tools and
// /tool commands route through ListTools / InvokeTool RPCs to it.
func (s *Server) SetToolRegistry(r *agenttools.Registry) { s.toolSvc.SetRegistry(r) }

// ToolRegistry returns the current agent tool registry. Used by the MCP host
// to register dynamically connected tools into the same registry.
func (s *Server) ToolRegistry() *agenttools.Registry { return s.toolSvc.Registry() }

// InstallCapabilities builds the capability registry from the server's current
// providers, config, and context loader, then wires the resulting
// agenttools.Registry as the server's tool registry. Call AFTER
// SetCloudLLMProvider / SetOpenLLMProvider / SetContextLoader so that
// Services carries live runtime values.
func (s *Server) InstallCapabilities() {
	cfgSnapshot := s.cfgSvc.Get()
	toolstack.InstallCapabilities(s.toolSvc, toolstack.CapDeps{
		InputRequests: s.detachedAskUser,
		Tasks:         serverTasks{s},
		Cloud:         s.providerSvc.Cloud(),
		Open:          s.providerSvc.Open(),
		Config:        &cfgSnapshot,
		Autonomy:      s.persistSvc.Store(),
		History:       s.persistSvc.Store(),
		CtxLoader:     s.persistSvc.ContextLoader(),
		// suggest_plan enters planning mode via the profile broker once the user
		// approves the suggestion at the confirm gate.
		EnterProfile: func(convID, name string) error {
			return s.setSessionProfile(convID, name)
		},
		// restart_agent bounces the agent process via a self-SIGTERM once the
		// user approves at the confirm gate. Same drain+child-stop path as the
		// ShutdownAgent RPC. Who relaunches a fresh agent afterwards is
		// mode-specific (see s.restartAgentNotice): ordinary installs rely on
		// the CLI reconnect loop; pinned development hosts require a CLI
		// restart (the launcher starts the fresh host).
		SessionModel:   s.sessionModel,
		RestartRuntime: s.restartRuntimeTool,
		ReasoningDiagnostic: func(ctx context.Context, spec reasoningexperiment.Spec) (reasoningexperiment.Report, error) {
			svc, ok := s.providerSvc.(reasoningexperiment.Service)
			if !ok {
				return reasoningexperiment.Report{}, fmt.Errorf("reasoning diagnostic unavailable")
			}
			return svc.RunReasoningDiagnostic(ctx, spec)
		},
		RestartAgent: func(reason string) error {
			log.Printf("restart_agent capability accepted: %s", reason)
			s.scheduleSelfShutdown()
			return nil
		},
		RestartAgentNotice: s.restartAgentNotice,
		// inspect_image resolves per-conversation images from the SAME store the
		// runner registers placeholders into (see runnerDeps.VisionStore) and asks
		// the vision model a focused question. nil when vision is unconfigured, in
		// which case inspect_image reports vision unavailable.
		Vision: s.visionService,
		// deepinfra_infer binds conversation image attachments (attachment_id)
		// from the SAME store inspect_image reads, so binary content goes
		// straight into the request body without passing through context.
		// Typed-nil guard: an unwired store stays a nil seam (never a
		// non-nil interface holding a nil store that would panic on lookup).
		Attachments: func() capabilities.AttachmentLookup {
			if s.visionStore == nil {
				return nil
			}
			return s.visionStore
		}(),
		// deepinfra_infer resolves configured DeepInfra credentials from the OS
		// keychain through the live config service. Nil-safe downstream.
		Secrets: s.cfgSvc.Secrets(),
	})
}

// SetPermissions wires the permission store and pending-decisions barrier used
// by the SetPermissionMode / GetPermissionMode / Allow|DenyToolCall RPCs.
func (s *Server) SetPermissions(store *agent.PermissionStore, pending *agent.PendingDecisions) {
	s.permBroker = permissions.New(store, pending, func(mode string) {
		s.broadcastPermissionMode(mode)
	})
	// Forward the broker to the tools service so RunAgenticDispatch can use it.
	if s.toolSvc != nil {
		s.toolSvc.SetPermBroker(s.permBroker)
	}
	// Rebuild the in-process turn runner now that the permission broker is wired.
	s.inProcessRunner = runnersvc.New(s.runnerDeps())
}

// SetRolloverConfig wires the agent-offered session-rollover manager. Zero
// rawTokenThreshold AND zero reconsolidationThreshold leaves the feature off
// (ShouldOffer always false), so callers can wire it unconditionally. Values
// come straight from config.CompactionConfig's Rollover* fields.
func (s *Server) SetRolloverConfig(rawTokenThreshold int64, reconsolidationThreshold int, rearmMultiple float64, verbatimTurns int) {
	s.rollover = newRolloverManager(rolloverConfig{
		RawTokenThreshold:        rawTokenThreshold,
		ReconsolidationThreshold: reconsolidationThreshold,
		RearmMultiple:            rearmMultiple,
		VerbatimTurns:            verbatimTurns,
	})
}

// SetMcpManager wires the MCP host manager so the RPC handlers can delegate to it.
func (s *Server) SetMcpManager(m McpManager) {
	if s.runtimesSvc == nil {
		s.runtimesSvc = runtimessvc.New(nil, s.openModels)
	}
	s.runtimesSvc.SetMcpManager(m)
}

// mcpMgr returns the MCP manager from runtimesSvc, or nil when not configured.
func (s *Server) mcpMgr() McpManager {
	if s.runtimesSvc == nil {
		return nil
	}
	return s.runtimesSvc.McpManager()
}

// runtimeMgr returns the local runtime manager from runtimesSvc, or nil when not configured.
func (s *Server) runtimeMgr() localruntime.Manager {
	if s.runtimesSvc == nil {
		return nil
	}
	return s.runtimesSvc.RuntimeManager()
}

// runtimeWantedModels returns the set of model refs that SHOULD be present on
// disk for a runtime: its effective default (warm) model — the explicit pin,
// else the most-capable tier's model — resolved through the same
// runtimeDefaultModel seam the readiness and observer paths use. When tier
// models beyond the most-capable default become part of the ensured set, they
// are added here, and the engine-agnostic EnsureModelsPresent fetches them
// uniformly for every backend. Ollama manages its own model presence, so it
// wants nothing from this path.
func runtimeWantedModels(cfg config.Config, runtime string) []string {
	if m := runtimeDefaultModel(cfg, runtime); m != "" {
		return []string{m}
	}
	return nil
}

// ensureRuntimeModelsPresent is the server-side entry to the engine-agnostic
// download-on-switch: it computes the runtime's wanted set from config and
// hands it to the runtime manager, which resolves each ref against inventory
// and enqueues any missing download. It is the ONE call the switch path makes
// for EVERY runtime — no per-runtime branch. Idempotent and non-blocking (the
// manager spawns downloads in their own goroutines), so it never delays the
// UpdateConfig response; enqueue failures are logged, not fatal (the switch
// still lands and the not-ready chip stays lit until the fetch completes).

// effectiveOpenModelFor resolves a tier's effective open model against an
// explicit (possibly in-flight, not-yet-committed) config: the runtime's
// override, else the catalog default by RAM. Used where the live resolver
// (which reads committed config) would see stale state — e.g. mid-UpdateConfig,
// after mutating c.OpenRuntime but before the mutation lands.
func effectiveOpenModelFor(cfg config.Config, t config.Tier) string {
	return effectiveTierModelFor(cfg, cfg.OpenRuntime, t)
}

// effectiveTierModelFor is effectiveOpenModelFor for an explicit runtime, not
// just the active one: the runtime's tier override, else that runtime's
// catalog default for this machine's RAM. This is the resolution the
// default-model seam (runtimeDefaultModel) falls back to when no explicit
// pin is configured, so an unpinned runtime warms and reports readiness for
// the same model its most-capable tier resolves to.
func effectiveTierModelFor(cfg config.Config, runtime string, t config.Tier) string {
	if id, ok := cfg.Models.OverrideFor(runtime, t); ok {
		return id
	}
	return catalogdefaults.ForRuntime(runtime, uint64(sysram.Total()))[string(t)]
}

func (s *Server) ensureRuntimeModelsPresent(ctx context.Context, cfg config.Config, runtime string) {
	rm := s.runtimeMgr()
	if rm == nil {
		return
	}
	want := runtimeWantedModels(cfg, runtime)
	if len(want) == 0 {
		return
	}
	if err := rm.EnsureModelsPresent(ctx, runtime, want); err != nil {
		fmt.Printf("UpdateConfig: %s ensure-models-present: %v\n", runtime, err)
	}
}

// ListMcpServers implements proto.AgentServer — returns a snapshot of all hosted MCP servers.
func (s *Server) ListMcpServers(ctx context.Context, _ *proto.ListMcpServersRequest) (*proto.ListMcpServersResponse, error) {
	out := &proto.ListMcpServersResponse{}
	mgr := s.mcpMgr()
	if mgr == nil {
		return out, nil
	}
	for _, st := range mgr.List() {
		out.Servers = append(out.Servers, &proto.McpServerInfo{
			RegistrationId: st.RegistrationID, Name: st.Name, State: string(st.State), ToolCount: int32(st.ToolCount), Error: st.Err,
			Command: st.Command, Args: st.Args, Env: st.Env, Enabled: &st.Enabled, Transport: st.Transport,
		})
	}
	return out, nil
}

// AddMcpServer implements proto.AgentServer — connects a new MCP server and persists it.
func (s *Server) AddMcpServer(ctx context.Context, req *proto.AddMcpServerRequest) (*proto.AddMcpServerResponse, error) {
	return s.addMcpServer(ctx, req, false)
}

// CreateMcpServer adds a hosted server only if the name is unused.
func (s *Server) CreateMcpServer(ctx context.Context, req *proto.AddMcpServerRequest) (*proto.AddMcpServerResponse, error) {
	return s.addMcpServer(ctx, req, true)
}

func (s *Server) addMcpServer(ctx context.Context, req *proto.AddMcpServerRequest, createOnly bool) (*proto.AddMcpServerResponse, error) {
	mgr := s.mcpMgr()
	if mgr == nil {
		return &proto.AddMcpServerResponse{Ok: false, Error: "mcp host not enabled"}, nil
	}
	add := mgr.Add
	if createOnly {
		add = mgr.Create
	}
	err := add(ctx, req.GetName(), mcphost.ServerConfig{
		Command: req.GetCommand(), Args: req.GetArgs(), Env: req.GetEnv(),
	})
	if createOnly && errors.Is(err, mcphost.ErrServerExists) {
		return nil, grpcstatus.Error(codes.AlreadyExists, err.Error())
	}
	if err != nil {
		return &proto.AddMcpServerResponse{Ok: false, Error: err.Error()}, nil
	}
	return &proto.AddMcpServerResponse{Ok: true}, nil
}

func (s *Server) RemoveMcpRegistration(ctx context.Context, req *proto.McpRegistrationRequest) (*proto.RemoveMcpServerResponse, error) {
	mgr := s.mcpMgr()
	if mgr == nil {
		return &proto.RemoveMcpServerResponse{Error: "mcp host not enabled"}, nil
	}
	err := mgr.RemoveRegistration(ctx, req.GetName(), req.GetRegistrationId())
	if errors.Is(err, mcphost.ErrStaleRegistration) {
		return nil, grpcstatus.Error(codes.FailedPrecondition, err.Error())
	}
	if err != nil {
		return &proto.RemoveMcpServerResponse{Error: err.Error()}, nil
	}
	return &proto.RemoveMcpServerResponse{Ok: true}, nil
}

func (s *Server) RestartMcpRegistration(ctx context.Context, req *proto.McpRegistrationRequest) (*proto.RestartMcpServerResponse, error) {
	ctx, work, err := s.beginOrdinaryServiceWork(ctx, "")
	if err != nil {
		return nil, err
	}
	defer work.finish()
	mgr := s.mcpMgr()
	if mgr == nil {
		return &proto.RestartMcpServerResponse{Error: "mcp host not enabled"}, nil
	}
	count, err := mgr.RestartRegistration(ctx, req.GetName(), req.GetRegistrationId())
	if errors.Is(err, mcphost.ErrStaleRegistration) {
		return nil, grpcstatus.Error(codes.FailedPrecondition, err.Error())
	}
	if err != nil {
		return &proto.RestartMcpServerResponse{Error: err.Error()}, nil
	}
	return &proto.RestartMcpServerResponse{Ok: true, ToolCount: int32(count)}, nil
}

// SetMcpRegistrationEnabled saves whether a listed server may run and applies it now.
func (s *Server) SetMcpRegistrationEnabled(ctx context.Context, req *proto.SetMcpRegistrationEnabledRequest) (*proto.SetMcpRegistrationEnabledResponse, error) {
	if req.GetEnabled() { // Like restart, enabling launches a process. Disabling must stay available.
		workCtx, work, err := s.beginOrdinaryServiceWork(ctx, "")
		if err != nil {
			return nil, err
		}
		defer work.finish()
		ctx = workCtx
	}
	mgr := s.mcpMgr()
	if mgr == nil {
		return &proto.SetMcpRegistrationEnabledResponse{Error: "mcp host not enabled"}, nil
	}
	err := mgr.SetRegistrationEnabled(ctx, req.GetName(), req.GetRegistrationId(), req.GetEnabled())
	if errors.Is(err, mcphost.ErrStaleRegistration) {
		return nil, grpcstatus.Error(codes.FailedPrecondition, err.Error())
	}
	if err != nil {
		return &proto.SetMcpRegistrationEnabledResponse{Error: err.Error()}, nil
	}
	return &proto.SetMcpRegistrationEnabledResponse{Ok: true}, nil
}

// RemoveMcpServer implements proto.AgentServer — stops an MCP server and removes it from config.
func (s *Server) RemoveMcpServer(ctx context.Context, req *proto.RemoveMcpServerRequest) (*proto.RemoveMcpServerResponse, error) {
	mgr := s.mcpMgr()
	if mgr == nil {
		return &proto.RemoveMcpServerResponse{Ok: false, Error: "mcp host not enabled"}, nil
	}
	if err := mgr.Remove(ctx, req.GetName()); err != nil {
		return &proto.RemoveMcpServerResponse{Ok: false, Error: err.Error()}, nil
	}
	return &proto.RemoveMcpServerResponse{Ok: true}, nil
}

// RestartMcpServer implements proto.AgentServer — tears down and reconnects a hosted MCP server.
func (s *Server) RestartMcpServer(ctx context.Context, req *proto.RestartMcpServerRequest) (*proto.RestartMcpServerResponse, error) {
	ctx, work, err := s.beginOrdinaryServiceWork(ctx, "")
	if err != nil {
		return nil, err
	}
	defer work.finish()
	mgr := s.mcpMgr()
	if mgr == nil {
		return &proto.RestartMcpServerResponse{Ok: false, Error: "mcp host not enabled"}, nil
	}
	if err := mgr.Restart(ctx, req.GetName()); err != nil {
		return &proto.RestartMcpServerResponse{Ok: false, Error: err.Error()}, nil
	}
	// Restart re-lists synchronously, so the post-restart tool count is
	// available immediately from the manager's status snapshot.
	var toolCount int32
	for _, st := range mgr.List() {
		if st.Name == req.GetName() {
			toolCount = int32(st.ToolCount)
			break
		}
	}
	return &proto.RestartMcpServerResponse{Ok: true, ToolCount: toolCount}, nil
}

// SetCloudLLMProvider attaches the native-tool-calling cloud provider used by
// GetProviderCapabilities. Optional — when nil, GetProviderCapabilities falls
// back to a hardcoded Anthropic-shaped capability snapshot.
func (s *Server) SetCloudLLMProvider(p inference.Provider) { s.providerSvc.SetCloudLLMProvider(p) }

// SetOpenLLMProvider attaches the native-tool-calling local provider (Ollama
// or the llama-server adapter, per open_runtime).
func (s *Server) SetOpenLLMProvider(p inference.Provider) { s.providerSvc.SetOpenLLMProvider(p) }

// SetOpenProviderFactory installs the constructor used to rebuild the native
// open provider when the local runtime selection changes at runtime (see the
// open_runtime branch in UpdateConfig).
func (s *Server) SetOpenProviderFactory(fn func(config.Config) inference.Provider) {
	s.providerSvc.SetOpenProviderFactory(fn)
}

// CloudLLMProvider / OpenLLMProvider return the RAW (unwrapped) providers. The
// dispatch engine reads these per-dispatch so a runtime cloud swap is honored,
// and wraps them itself for usage recording — so these must stay unwrapped.
func (s *Server) CloudLLMProvider() inference.Provider { return s.providerSvc.CloudLLMProvider() }
func (s *Server) OpenLLMProvider() inference.Provider  { return s.providerSvc.OpenLLMProvider() }

// SetUsageSink installs the sink that resolveMainProvider uses to wrap the
// main tool-loop's provider for token-usage recording. The server's stored
// providers stay raw; wrapping happens at hand-off so the dispatch engine can
// read raw providers without double-counting.
// FailureLog returns the general failure diagnostics writer owned by the server.
// It may be nil when the log could not be opened; callers must treat nil as
// logging disabled.
func (s *Server) FailureLog() *failurelog.Writer { return s.failureLog }

// ConfigSnapshot returns the current persisted configuration snapshot.
func (s *Server) ConfigSnapshot() config.Config { return s.cfgSvc.Get() }

func (s *Server) SetUsageSink(fn func(usage.Usage)) {
	s.providerSvc.SetUsageSink(fn)
	// Keep a reference so worker turns (whose child provider is unwrapped) can
	// still emit an aggregate usage event — see the worker post-turn bookkeeping
	// in streamProcessRequestWithToolLoop.
	s.usageSink = fn
}

// SetSecrets attaches the secrets store used to retrieve profile API keys.
func (s *Server) SetSecrets(st secrets.Store) error { return s.cfgSvc.SetSecrets(st) }

// Shutdown tears down long-lived subprocess managers the server owns. Safe to
// call once at process exit; cheap when nothing was started. Does NOT stop the
// gRPC server itself — that's the caller's job (cmd/cercano/main.go uses
// GracefulStop).
func (s *Server) Shutdown() error {
	s.shutdownOnce.Do(func() {
		defer s.diagnosticClose.Do(func() {
			s.shutdownErr = errors.Join(s.shutdownErr, s.routingLog.Close())
			s.shutdownErr = errors.Join(s.shutdownErr, s.failureLog.Close())
			s.watchdogAuditMu.Lock()
			defer s.watchdogAuditMu.Unlock()
			for _, audit := range s.watchdogAudits {
				s.shutdownErr = errors.Join(s.shutdownErr, audit.Close())
			}
			s.watchdogAudits = nil
		})
		// Cancel background execution before tearing down its runtime dependencies.
		s.preparedScheduling.close()
		s.closeTaskManager()
		// Drain the per-conversation worker pool (kill warm workers + stop the
		// idle-reaper) when worker mode is armed. The in-process runner has nothing
		// to drain; the type assertion no-ops for it.
		if sd, ok := s.workerRunner.(interface{ Shutdown() }); ok {
			sd.Shutdown()
		}
		s.stopRuntimeInstances()
		if s.visionStore != nil {
			s.shutdownErr = errors.Join(s.shutdownErr, s.visionStore.Close())
		}
	})
	return s.shutdownErr
}

// ensureTaskManager constructs the host-owned task manager exactly once per
// server lifetime. The store is the host's durable conversation store (the
// delegating_tasks tables live there) and the executor is the existing
// synchronous dispatch engine — host-owned, engine-executed. Completion
// notifications use a host-owned wake context, independent of any main turn.
//
// Idempotent under concurrent calls; no-op after Shutdown closed the manager.
// Returns false when no wiring was possible (store unavailable or previous
// manager closed), signaling Launch to reject.
func (s *Server) ensureTaskManager() bool {
	s.taskRunMu.Lock()
	defer s.taskRunMu.Unlock()
	if s.workFenced.Load() || s.taskManagerClosed {
		return false
	}
	if s.taskManager != nil {
		return true
	}
	store := s.persistSvc.Store()
	if store == nil {
		return false
	}
	tasks, ok := store.(conversation.TaskStore)
	if !ok {
		log.Printf("[taskrun] persistent store lacks TaskStore extension")
		return false
	}
	engine := s.toolSvc.Engine()
	if engine == nil {
		return false
	}
	var m *taskrun.Manager
	var err error
	if s.coexistence != nil {
		m, err = taskrun.NewPreparedOwnedCompletion(tasks, engine.Dispatch, s.notifyOwnedTaskChange, s.coexistence.admission, s.resolvePreparedTaskOwner)
	} else {
		m, err = taskrun.New(tasks, engine.Dispatch, s.notifyTaskChange)
	}
	if err != nil {
		log.Printf("[taskrun] manager unavailable: %v", err)
		return false
	}
	if s.coexistence != nil {
		m.SetSuiteScope(s.beginPreparedDispatch)
	}
	// Publish the manager and its wake lifetime together under taskRunMu. A
	// completion must never observe a live manager without a wake context.
	s.taskWakeCtx, s.taskWakeCancel = context.WithCancel(context.Background())
	s.taskManager = m
	s.taskFenceTarget.Store(m)
	if s.workFenced.Load() {
		m.Fence()
		return false
	}
	return true
}

// closeTaskManager stops host-owned task execution before persistence goes
// down. Interrupted tasks are reconciled at the next start.
func (s *Server) closeTaskManager() {
	_ = s.closeTaskManagerContext(context.Background())
}

// The retained join is shared by all callers, including a caller whose wait
// expired. A deadline never grants permission to dispose task dependencies.
func (s *Server) closeTaskManagerContext(ctx context.Context) error {
	s.taskCloseOnce.Do(func() {
		s.taskRunMu.Lock()
		m := s.taskManager
		s.taskManager = nil
		s.taskManagerClosed = true
		s.taskCloseDone = make(chan struct{})
		s.newChats.close()
		if s.taskWakeCancel != nil {
			s.taskWakeCancel()
		}
		if m != nil {
			m.Fence()
		}
		s.taskRunMu.Unlock()
		go func() {
			if m != nil {
				_ = m.Close(context.Background())
			}
			s.newChats.wg.Wait()
			s.taskWakeWG.Wait()
			close(s.taskCloseDone)
		}()
	})
	select {
	case <-s.taskCloseDone:
		return nil
	case <-ctx.Done():
		return ctx.Err()
	}
}

// taskRunManager returns the live manager under lock, or nil after shutdown.
func (s *Server) taskRunManager() *taskrun.Manager {
	s.taskRunMu.RLock()
	defer s.taskRunMu.RUnlock()
	return s.taskManager
}

// notifyTaskChange coalesces completion wake requests per parent. The host-owned
// callback attempts an idle-only turn; a busy parent consumes pending results at
// a safe boundary or schedules another attempt when its current turn releases.
func (s *Server) notifyTaskChange(parent string) {
	s.taskRunMu.Lock()
	if s.workFenced.Load() || parent == "" || s.taskManagerClosed || s.taskManager == nil || s.taskWakeCtx == nil {
		s.taskRunMu.Unlock()
		return
	}
	if s.taskWakePending == nil {
		s.taskWakePending = make(map[string]bool)
	}
	_, running := s.taskWakePending[parent]
	s.taskWakePending[parent] = true
	if running {
		s.taskRunMu.Unlock()
		return
	}
	ctx := s.taskWakeCtx
	s.taskWakeWG.Add(1)
	s.taskRunMu.Unlock()
	go func() {
		defer s.taskWakeWG.Done()
		for {
			s.taskRunMu.Lock()
			if s.workFenced.Load() || s.taskManagerClosed || !s.taskWakePending[parent] || ctx.Err() != nil {
				delete(s.taskWakePending, parent)
				s.taskRunMu.Unlock()
				return
			}
			s.taskWakePending[parent] = false
			s.taskRunMu.Unlock()
			s.tryTaskCompletionWake(ctx, parent)
		}
	}()
}

func (s *Server) stopRuntimeInstances() {
	rm := s.runtimeMgr()
	if rm == nil {
		return
	}
	// Instances of a shared manager may be in use by other agents. Closing
	// the manager (after Shutdown) releases exactly this agent's holds, and
	// the model host stops whatever is left unheld.
	if _, shared := rm.(localruntime.SharedManager); shared {
		return
	}
	ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()
	instances, err := rm.Instances(ctx)
	if err != nil {
		rm.WriteLog(localruntime.LogEntry{
			Source:  "cercano.runtime",
			Level:   "error",
			Message: "failed to list runtime instances during shutdown: " + err.Error(),
		})
		return
	}
	for _, inst := range instances {
		if inst.ID == "" || inst.State == localruntime.InstanceStopped {
			continue
		}
		if err := rm.Stop(ctx, localruntime.StopRequest{InstanceID: inst.ID}); err != nil {
			rm.WriteLog(localruntime.LogEntry{
				Source:    "cercano.runtime." + inst.Runtime,
				Level:     "error",
				RuntimeID: inst.ID,
				ModelID:   inst.ModelID,
				Message:   "failed to stop runtime instance during shutdown: " + err.Error(),
			})
		}
	}
}

// activeCloudModel returns the cloud model from the active profile — the
// authoritative request-time value. Falls back to the legacy CloudModel
// field only when no active profile exists (e.g. local-only configs). All
// code that asks "what cloud model are we using right now?" should go
// through cfgSvc.ActiveProfile(), not currentConfig.CloudModel directly.
func (s *Server) activeCloudModel() string {
	return s.providerSvc.ActiveCloudModel()
}

// cloudEvidenceTimeout bounds an evidence lookup made from a synchronous
// caller (an image routing decision, a context budget). The resolver caches,
// so this bound is paid at most once per identity per TTL; exceeding it yields
// "unknown", which is safe in both directions.
const cloudEvidenceTimeout = 5 * time.Second

// modelEvidence lazily builds the shared capability resolver over the catalog
// registry. It is built on first use because the registry is installed after
// NewServer (SetCatalogRegistry), and rebuilt if the registry changes.
func (s *Server) modelEvidence() *modelevidence.Resolver {
	s.evidenceMu.Lock()
	defer s.evidenceMu.Unlock()
	if s.evidenceResolver == nil || s.evidenceRegistry != s.catalogRegistry {
		s.evidenceRegistry = s.catalogRegistry
		if s.catalogRegistry == nil {
			// Shipped evidence only. Vendors we ship knowledge about still
			// work; everything else stays unknown.
			s.evidenceResolver = modelevidence.New(nil, modelevidence.WithAccountLookup(s.mistralEvidence))
		} else {
			s.evidenceResolver = modelevidence.New(s.catalogRegistry, modelevidence.WithAccountLookup(s.mistralEvidence))
		}
	}
	return s.evidenceResolver
}

// cloudVisionEvidence resolves capability evidence for a cloud model.
//
// It searches the active profile first, then the backup: a failover attempt
// asks about a model that belongs to the backup's endpoint, and answering
// "unknown" for it would silently shrink that leg's budget to the default.
func (s *Server) cloudVisionEvidence(model string) modelmetadata.Evidence {
	if model == "" {
		return modelmetadata.Evidence{}
	}
	cfg := s.cfgSvc.Get()
	ctx, cancel := context.WithTimeout(context.Background(), cloudEvidenceTimeout)
	defer cancel()
	res := s.modelEvidence()
	for _, name := range []string{cfg.ActiveCloudProfile, cfg.BackupCloudProfile} {
		if name == "" {
			continue
		}
		prof, ok := profileByName(cfg.CloudProfiles, name)
		if !ok {
			continue
		}
		ev := res.Resolve(ctx, modelevidence.IdentityFor(prof, model))
		if ev.ContextWindow > 0 || ev.Vision != modelmetadata.VisionUnknown {
			return ev
		}
	}
	return modelmetadata.Evidence{}
}

// cloudModelSupportsVision reports confirmed image-input capability for a
// cloud model. Unknown is not permission: only an affirmative answer opens the
// cloud image lane.
func (s *Server) cloudModelSupportsVision(model string) bool {
	return s.cloudVisionEvidence(model).Vision == modelmetadata.VisionSupported
}

// turnModelEvidence resolves evidence for every cloud model a worker turn
// could address: the active profile's model for each capability tier, and the
// same for the backup profile.
//
// The backup entries are the point. A turn that fails over changes model
// mid-flight, and the worker cannot discover the replacement's capabilities on
// its own; without its evidence in the snapshot the failover destination would
// be unknown, which correctly blocks images but would also lose its true
// context window. Resolving both profiles up front keeps the worker's view
// identical to the host's on either leg.
func (s *Server) turnModelEvidence(ctx context.Context, cfg config.Config) modelmetadata.Snapshot {
	tiers := []config.Tier{
		config.TierMostCapable,
		config.TierEveryday,
		config.TierFastLight,
		config.TierFastLightText,
		config.TierVision,
	}
	var ids []modelmetadata.Identity
	addProfile := func(name string) {
		if name == "" {
			return
		}
		prof, ok := profileByName(cfg.CloudProfiles, name)
		if !ok {
			return
		}
		if prof.Model != "" {
			ids = append(ids, modelevidence.IdentityFor(prof, prof.Model))
		}
		for _, t := range tiers {
			if model := cfg.ModelProfiles.ResolveCloudModelForTier(prof, t); model != "" {
				ids = append(ids, modelevidence.IdentityFor(prof, model))
			}
		}
		// Workers resolve inherited image models using the same account-scoped
		// evidence as the host, including recommendations hidden by text overrides.
		for _, task := range []config.Task{config.TaskChat, config.TaskDispatch} {
			for _, model := range cfg.ModelProfiles.CloudImageCandidates(prof, cfg.TaskAssignment(task).Quality.CapabilityTier()) {
				ids = append(ids, modelevidence.IdentityFor(prof, model))
			}
		}
	}
	for _, p := range cfg.ReferencedProfiles() {
		addProfile(p.Name)
	}
	return s.modelEvidence().Snapshot(ctx, ids)
}

// cloudContextWindow returns the discovered context capacity for a cloud model
// and whether it is known. A zero/false result means callers keep their
// existing conventional fallback.
func (s *Server) cloudContextWindow(model string) (int, bool) {
	ev := s.cloudVisionEvidence(model)
	return ev.ContextWindow, ev.ContextWindow > 0
}

// activeProfile returns the configured active cloud profile, or false if none.
func (s *Server) activeProfile() (config.CloudProfile, bool) {
	return s.cfgSvc.ActiveProfile()
}

// CloudModelForTier resolves a capability tier's cloud model against the LIVE
// active profile and its vendor cost table — e.g. the compaction summarizer's
// cloud fallback rides fast_light_text, which maps to the vendor's economy
// model rather than the (premium) chat model. Empty when no profile is active;
// the caller then omits the override and the provider uses its default.
func (s *Server) CloudModelForTier(t config.Tier) string {
	prof, ok := s.activeProfile()
	if !ok {
		return ""
	}
	return s.cfgSvc.Get().ModelProfiles.ResolveCloudModelForTier(prof, t)
}

// profileByName looks up a profile by name.
func profileByName(profiles []config.CloudProfile, name string) (config.CloudProfile, bool) {
	for _, p := range profiles {
		if p.Name == name {
			return p, true
		}
	}
	return config.CloudProfile{}, false
}

// installAbsentCloud clears the native cloud provider and points both the
// router and the coordinator's CloudModel at the absent sentinel, so a failed
// rebuild never leaves a half-wired cloud.
func (s *Server) installAbsentCloud(reason string) {
	s.providerSvc.InstallAbsentCloud(reason)
}

// rebuildCloud resolves the active profile + its key and rewires BOTH the native
// tool-loop cloud provider and the router/coordinator CloudModel. On any failure
// (no active profile, no key, unsupported flavor, keychain down) it clears the
// native cloud provider and installs the absent-cloud sentinel — the agent keeps
// running with cloud absent. Delegates to providerSvc.Rebuild().
func (s *Server) rebuildCloud() error {
	return s.providerSvc.Rebuild()
}

// rebuildCloudLocked is an alias for rebuildCloud retained for call-site
// compatibility. Lock-free: the providers service reads config via cfgSvc
// snapshots.
func (s *Server) rebuildCloudLocked() error {
	return s.providerSvc.Rebuild()
}

// RebuildCloud exports rebuildCloud for use by cmd/cercano/main.go at startup.
func (s *Server) RebuildCloud() error { return s.providerSvc.Rebuild() }

// GetCloudProfiles implements proto.AgentServer — returns the list of configured cloud profiles.
func (s *Server) GetCloudProfiles(ctx context.Context, req *proto.GetCloudProfilesRequest) (*proto.GetCloudProfilesResponse, error) {
	// Stored-key presence comes from the keychain key NAMES (a prompt-free
	// list) instead of reading each secret, which on macOS raises a Keychain
	// authorization prompt. Browsing the Cloud settings tab must never prompt.
	keyNamesForPresence := map[string]bool{}
	if st := s.cfgSvc.Secrets(); st != nil {
		if names, err := st.List(); err == nil {
			for _, n := range names {
				keyNamesForPresence[n] = true
			}
		}
	}
	cfg := s.cfgSvc.Get()
	active := cfg.ActiveCloudProfile
	profiles := cfg.CloudProfiles

	out := &proto.GetCloudProfilesResponse{Active: active}
	for _, p := range profiles {
		hasKey := keyNamesForPresence[p.Name]
		info := routingwire.Profile(p, cfg.ModelProfiles)
		info.HasKey = hasKey
		out.Profiles = append(out.Profiles, info)
	}
	return out, nil
}

// SetActiveCloudProfile implements proto.AgentServer — switches the active cloud profile.
func (s *Server) SetActiveCloudProfile(ctx context.Context, req *proto.SetActiveCloudProfileRequest) (*proto.SetActiveCloudProfileResponse, error) {
	s.configApplyMu.Lock()
	defer s.configApplyMu.Unlock()
	ctx, work, err := s.beginOrdinaryServiceWork(ctx, "")
	if err != nil {
		return nil, err
	}
	defer work.finish()
	// The client may have given up while this RPC sat in a queue (agent
	// restart, lock contention). Applying it anyway split-brains client and
	// server: the CLI reports failure while the switch silently lands. Bail
	// before mutating; a client that still wants the switch will re-send.
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	start := time.Now()
	defer func() {
		log.Printf("[cloud] SetActiveCloudProfile(%q) took %v", req.GetName(), time.Since(start).Round(time.Millisecond))
	}()
	if slices.Contains(s.cfgSvc.Get().PrimaryBackups(), req.GetName()) {
		return &proto.SetActiveCloudProfileResponse{Error: "profile is already Primary backup; edit routing assignments to change both"}, nil
	}
	candidate := s.cfgSvc.Get()
	if _, ok := candidate.Profile(req.GetName()); !ok {
		return &proto.SetActiveCloudProfileResponse{Ok: false, Error: fmt.Sprintf("no profile %q", req.GetName())}, nil
	}
	candidate.ActiveCloudProfile = req.GetName()
	if err := s.cfgSvc.SaveAndSet(candidate); err != nil {
		return &proto.SetActiveCloudProfileResponse{Error: err.Error()}, nil
	}
	if s.turnBroker != nil {
		s.turnBroker.CancelAllTurns()
	}
	if s.routingLog != nil {
		s.routingLog.Log("profile.switch", routinglog.Event{
			"active_cloud_profile":  s.cfgSvc.Get().ActiveCloudProfile,
			"backup_cloud_profile":  s.cfgSvc.Get().BackupCloudProfile,
			"reason":                "set_active_cloud_profile",
			"canceled_active_turns": true,
		})
	}
	if err := s.rebuildCloud(); err != nil {
		// active is set, but the provider couldn't be built — report it, keep going.
		return &proto.SetActiveCloudProfileResponse{Ok: false, Error: "configuration saved but not applied: " + err.Error()}, nil
	}
	if prof, ok := s.activeProfile(); ok {
		s.broadcastConfigChanged("active_cloud_profile", prof.Name)
		s.broadcastConfigChanged("cloud_model", s.activeCloudModel())
	}
	return &proto.SetActiveCloudProfileResponse{Ok: true}, nil
}

// SetCloudProfileKey implements proto.AgentServer — stores an API key for a profile.
func (s *Server) SetCloudProfileKey(ctx context.Context, req *proto.SetCloudProfileKeyRequest) (*proto.SetCloudProfileKeyResponse, error) {
	s.configApplyMu.Lock()
	defer s.configApplyMu.Unlock()
	ctx, work, err := s.beginOrdinaryServiceWork(ctx, "")
	if err != nil {
		return nil, err
	}
	defer work.finish()
	releaseCatalog := s.lockMistralConfiguration()
	defer releaseCatalog()
	st := s.cfgSvc.Secrets()
	if st == nil {
		return &proto.SetCloudProfileKeyResponse{Ok: false, Error: "keychain unavailable"}, nil
	}
	exists, _ := s.cfgSvc.ProfileInfo(req.GetName())
	if !exists {
		return &proto.SetCloudProfileKeyResponse{Ok: false, Error: fmt.Sprintf("no profile %q", req.GetName())}, nil
	}
	if err := st.Set(req.GetName(), req.GetApiKey()); err != nil {
		return &proto.SetCloudProfileKeyResponse{Ok: false, Error: err.Error()}, nil
	}
	releaseCatalog()
	// Setup is optional: saving the first account's key also establishes
	// Primary when no valid selection exists yet.
	c := s.cfgSvc.Get()
	if _, ok := c.Profile(c.ActiveCloudProfile); !ok {
		c.ActiveCloudProfile = req.GetName()
		if err := s.cfgSvc.SaveAndSet(c); err != nil {
			return &proto.SetCloudProfileKeyResponse{Error: "credential saved; configuration not applied: " + err.Error()}, nil
		}
	}
	// If the key belongs to the active profile, rebuild so it takes effect now.
	if s.cfgSvc.Get().ReferencesProfile(req.GetName()) {
		if err := s.rebuildCloud(); err != nil {
			return &proto.SetCloudProfileKeyResponse{Error: "credential saved but not applied: " + err.Error()}, nil
		}
	}
	return &proto.SetCloudProfileKeyResponse{Ok: true}, nil
}

// knownFlavor reports whether the flavor is a recognized enum value (whether or
// not it is implemented yet — coming-soon flavors are storable but won't activate).
func knownFlavor(f string) bool {
	switch f {
	case cloudfactory.FlavorMessages, cloudfactory.FlavorChatCompletions,
		cloudfactory.FlavorResponses, cloudfactory.FlavorBedrock:
		return true
	}
	return false
}

// profileLabel validates a display name. Labels must not be mistaken for another
// account, and a label equal to the profile name is stored as no label.
func profileLabel(c config.Config, name, label string) (string, error) {
	label = accountidentity.Clean(label)
	if label == "" || label == name {
		return "", nil
	}
	if strings.EqualFold(label, config.ProfileNameLocal) {
		return "", fmt.Errorf("%q is reserved for the local runtime", label)
	}
	for _, p := range c.CloudProfiles {
		if p.Name != name && (strings.EqualFold(p.Name, label) || strings.EqualFold(p.Label, label)) {
			return "", fmt.Errorf("account name %q is already in use", label)
		}
	}
	return label, nil
}

// UpsertCloudProfile implements proto.AgentServer — creates or updates a profile's
// metadata (the API key is managed separately via SetCloudProfileKey).
func (s *Server) UpsertCloudProfile(ctx context.Context, req *proto.UpsertCloudProfileRequest) (*proto.UpsertCloudProfileResponse, error) {
	s.configApplyMu.Lock()
	defer s.configApplyMu.Unlock()
	releaseCatalog := s.lockMistralConfiguration()
	defer releaseCatalog()
	name := strings.TrimSpace(req.GetName())
	if name == "" {
		return &proto.UpsertCloudProfileResponse{Ok: false, Error: "profile name is required"}, nil
	}
	if name == config.ProfileNameLocal {
		return &proto.UpsertCloudProfileResponse{Ok: false, Error: config.ValidCloudProfileName(name).Error()}, nil
	}
	c := s.cfgSvc.Get()
	np, _ := c.Profile(name)
	np.Name = name
	previous := np.Clone()
	if structure := req.GetStructure(); structure != nil {
		np.Flavor = structure.Flavor
		np.Backend = structure.Backend
		np.BaseURL = structure.BaseUrl
		np.Route = structure.Route
		np.Provider = structure.Provider
		np.Region = structure.Region
		np.AWSProfile = structure.AwsProfile
	} else {
		if req.GetFlavor() != "" {
			np.Flavor = req.GetFlavor()
		}
		if req.GetBackend() != "" {
			np.Backend = req.GetBackend()
		}
		if req.GetBaseUrl() != "" {
			np.BaseURL = req.GetBaseUrl()
		}
		if req.GetRoute() != "" {
			np.Route = req.GetRoute()
		}
		if req.Provider != nil {
			np.Provider = req.GetProvider()
		}
		if req.Region != nil {
			np.Region = req.GetRegion()
		}
		if req.AwsProfile != nil {
			np.AWSProfile = req.GetAwsProfile()
		}
	}
	// A different connection/auth path must not inherit the old sign-in label.
	if np.Flavor != previous.Flavor || np.Route != previous.Route || np.BaseURL != previous.BaseURL || np.Backend != previous.Backend || np.Provider != previous.Provider {
		np.AccountIdentity.Email = ""
		np.AccountIdentity.Name = ""
	}
	if !knownFlavor(np.Flavor) {
		return &proto.UpsertCloudProfileResponse{Error: fmt.Sprintf("unknown flavor %q", np.Flavor)}, nil
	}
	if np.Flavor == cloudfactory.FlavorChatCompletions && strings.TrimSpace(np.BaseURL) == "" {
		return &proto.UpsertCloudProfileResponse{Error: "base_url is required for chat_completions"}, nil
	}
	if req.ProfileLabel != nil {
		label, err := profileLabel(c, name, req.GetProfileLabel())
		if err != nil {
			return &proto.UpsertCloudProfileResponse{Error: err.Error()}, nil
		}
		np.Label = label
	}
	np.Model = ""
	np.ModelPinned = false
	if err := routingwire.ApplyChoices(&np, req.ModelChoices); err != nil {
		return &proto.UpsertCloudProfileResponse{Error: err.Error()}, nil
	}
	if err := s.validateMistralChoiceEdits(ctx, previous, np); err != nil {
		return &proto.UpsertCloudProfileResponse{Error: err.Error()}, nil
	}
	if _, exists := c.Profile(name); exists && req.GetCreateOnly() {
		return &proto.UpsertCloudProfileResponse{Error: fmt.Sprintf("account %q already exists", name)}, nil
	}
	replaced := false
	for i, p := range c.CloudProfiles {
		if p.Name == name {
			c.CloudProfiles[i] = np.Clone()
			replaced = true
			break
		}
	}
	if !replaced {
		c.CloudProfiles = append(c.CloudProfiles, np.Clone())
	}
	if err := s.cfgSvc.SaveAndSet(c); err != nil {
		return &proto.UpsertCloudProfileResponse{Error: err.Error()}, nil
	}

	s.invalidateMistralLocked(name)
	releaseCatalog()
	unlabeled := np.Clone()
	unlabeled.Label = previous.Label
	// A rename changes no provider state, so running providers stay as they are.
	if c.ReferencesProfile(name) && !(np.Label != previous.Label && unlabeled.Equal(previous)) {
		if err := s.rebuildCloud(); err != nil {
			// active is set, but the provider couldn't be built — report it, keep going.
			return &proto.UpsertCloudProfileResponse{Ok: true, Warning: "configuration saved but not applied: " + err.Error()}, nil
		}
		s.broadcastConfigChanged("cloud_model", s.activeCloudModel())
	}
	return &proto.UpsertCloudProfileResponse{Ok: true}, nil
}

// RemoveCloudProfile implements proto.AgentServer — deletes a profile and its
// keychain key. Clears the active profile (→ absent cloud) if it was active.
func (s *Server) RemoveCloudProfile(ctx context.Context, req *proto.RemoveCloudProfileRequest) (*proto.RemoveCloudProfileResponse, error) {
	s.configApplyMu.Lock()
	defer s.configApplyMu.Unlock()
	releaseCatalog := s.lockMistralConfiguration()
	defer releaseCatalog()
	name := req.GetName()
	referenced := s.cfgSvc.Get().ReferencesProfile(name)
	candidate := s.cfgSvc.Get()
	_, existed := candidate.Profile(name)
	if !existed {
		return &proto.RemoveCloudProfileResponse{Ok: false, Error: fmt.Sprintf("no profile %q", name)}, nil
	}

	kept := candidate.CloudProfiles[:0]
	for _, p := range candidate.CloudProfiles {
		if p.Name != name {
			kept = append(kept, p)
		}
	}
	candidate.CloudProfiles = kept
	if candidate.ActiveCloudProfile == name {
		candidate.ActiveCloudProfile = ""
	}
	backups := candidate.PrimaryBackups()
	keptBackups := backups[:0]
	for _, backup := range backups {
		if backup != name {
			keptBackups = append(keptBackups, backup)
		}
	}
	candidate.SetPrimaryBackups(keptBackups)
	if candidate.SecondaryCloudProfile == name {
		candidate.SecondaryCloudProfile = ""
	}
	secondaryBackups := candidate.SecondaryBackups()
	keptSecondary := secondaryBackups[:0]
	for _, backup := range secondaryBackups {
		if backup != name {
			keptSecondary = append(keptSecondary, backup)
		}
	}
	candidate.SetSecondaryBackups(keptSecondary)
	if err := candidate.ValidateRouting(); err != nil {
		return &proto.RemoveCloudProfileResponse{Error: err.Error()}, nil
	}
	if err := s.cfgSvc.SaveAndSet(candidate); err != nil {
		return &proto.RemoveCloudProfileResponse{Error: err.Error()}, nil
	}

	credentialFailed := false
	if st := s.cfgSvc.Secrets(); st != nil {
		credentialFailed = st.Delete(name) != nil
	}
	s.invalidateMistralLocked(name)
	releaseCatalog()
	if referenced {
		if err := s.rebuildCloud(); err != nil {
			// An unbound Primary is valid routing configuration. Rebuild has
			// published the new graph and installed the documented absent-cloud
			// fallback; only this typed outcome is expected after removal.
			if candidate.ActiveCloudProfile != "" || !errors.Is(err, profilechain.ErrPrimaryAbsent) {
				return &proto.RemoveCloudProfileResponse{Error: "configuration saved but not applied: " + err.Error()}, nil
			}
		}
	}
	if credentialFailed {
		return &proto.RemoveCloudProfileResponse{Error: "configuration saved; credential removal failed"}, nil
	}
	return &proto.RemoveCloudProfileResponse{Ok: true}, nil
}

// resolveMainProvider picks the inference.Provider for the main tool-loop per the
// configured provider set. Returns the provider, whether it's the cloud tier, whether
// this is a fallback (the configured primary chain was unavailable and the next
// entry of the set served the request), or an error when the set offers no
// usable provider.
// Delegates to providerSvc.Main().
func (s *Server) resolveMainProvider() (inference.Provider, bool, bool, error) {
	return s.providerSvc.Main()
}

// SetRuntimeManager attaches the local runtime/dashboard state manager.
func (s *Server) SetRuntimeManager(m localruntime.Manager) {
	if s.runtimesSvc == nil {
		s.runtimesSvc = runtimessvc.New(s.cfgSvc, s.openModels)
	}
	s.runtimesSvc.SetRuntimeManager(m)
	// The Server observes lifecycle transitions so a completed download of the
	// active runtime's default model clears the not-ready chip and warms the
	// sidecar (see runtime_observer.go).
	if m != nil {
		m.RegisterObserver(s)
	}
}

// SetCatalogManager attaches the online-catalog manager so
// ListRuntimeModels can surface Ollama's public library alongside the
// hardcoded catalog + downloaded files, and RefreshOnlineCatalog is
// wired to the manager's Refresh method.
func (s *Server) SetCatalogManager(cm *ollamacatalog.Manager) {
	s.providerSvc.SetCatalogManager(cm)
}

// SetCatalogRegistry wires the pluggable model-catalog registry — the source
// browse and search use once an active backend (HuggingFace / Ollama) is
// selected. Held on Server directly (browse runs host-side); the worker never
// browses.
func (s *Server) SetCatalogRegistry(r *catalog.Registry) {
	s.catalogRegistry = r
}

// SetRetentionSweeper attaches the background retention sweeper so that
// /config and settings-page changes to retention horizons take effect on the
// next sweep without a restart.
func (s *Server) SetRetentionSweeper(sw *retention.Sweeper) {
	if s.coexistence != nil {
		return
	}
	s.persistSvc.SetRetentionSweeper(sw)
}

// SetBuildVersion records the binary version for generated metadata such as
// trajectory exports. Empty versions fall back to "dev" at point of use.
func (s *Server) SetBuildVersion(v string) { s.buildVersion = strings.TrimSpace(v) }

// SetRestartAgentNotice sets the mode-appropriate follow-up text the
// restart_agent capability reports after scheduling its self-bounce (who
// relaunches the agent in this startup mode). Empty keeps the ordinary-install
// default. Must be called before InstallCapabilities; the notice is read once
// at capability wiring.
func (s *Server) SetRestartAgentNotice(notice string) { s.restartAgentNotice = notice }

// SetLoopCompactorFactory attaches the per-dispatch synchronous compactor
// factory used by sub-agent tool loops. Main turns compact asynchronously via
// the store-backed generator (SetCompactionGenerator); sub-agent history lives
// only in memory and is never read back, so it needs an inline pass running
// the same algorithm. The front door supplies the factory because it owns the
// summarizer and compaction config.
func (s *Server) SetLoopCompactorFactory(fn func() agent.LoopCompactor) {
	if s.toolSvc != nil {
		s.toolSvc.SetLoopCompactorFactory(fn)
	}
}

// SetCompactionGenerator attaches the background compaction scheduler so that
// /config compaction-enabled true|false flips it at runtime without a restart.
func (s *Server) SetCompactionGenerator(g *compactiongen.Generator) {
	if s.coexistence != nil {
		return
	} // ID-only timers cannot retain exact authority.
	s.persistSvc.SetCompactionGenerator(g)
}

// NewServer creates a new Agent gRPC server.
func NewServer(a *agent.Agent, router RouterCloudUpdater, coordinator *loop.ADKCoordinator, cloudFactory agent.CloudFactory, registry *engine.EngineRegistry) *Server {
	return newServerWithLogs(a, router, coordinator, cloudFactory, registry, "", "")
}

// NewServerWithLogs uses invocation-owned diagnostic paths; empty paths retain legacy defaults.
func NewServerWithLogs(a *agent.Agent, router RouterCloudUpdater, coordinator *loop.ADKCoordinator, cloudFactory agent.CloudFactory, registry *engine.EngineRegistry, routingPath, failurePath string) *Server {
	return newServerWithLogs(a, router, coordinator, cloudFactory, registry, routingPath, failurePath)
}

// Explicit paths let embedded hosts and integration tests isolate diagnostic
// output without changing the user's home directory or normal server defaults.
func newServerWithLogs(a *agent.Agent, router RouterCloudUpdater, coordinator *loop.ADKCoordinator, cloudFactory agent.CloudFactory, registry *engine.EngineRegistry, routingPath, failurePath string) *Server {
	return newServerWithConfig(a, router, coordinator, cloudFactory, registry, routingPath, failurePath, cfgsvc.New("", config.Config{}, nil))
}

func newServerWithConfig(a *agent.Agent, router RouterCloudUpdater, coordinator *loop.ADKCoordinator, cloudFactory agent.CloudFactory, registry *engine.EngineRegistry, routingPath, failurePath string, cfgService cfgsvc.Service) *Server {
	// The single effective-open-model resolver: overrides from config, defaults
	// from the per-runtime catalog by RAM. Every collaborator that needs the
	// effective open model receives this.
	openModelsResolver := openmodels.New(cfgService, catalogdefaults.ForRuntime,
		func() uint64 { return uint64(sysram.Total()) })
	rtSvc := runtimessvc.New(cfgService, openModelsResolver)
	routeLog, err := routinglog.NewWriter(routingPath)
	if err != nil {
		log.Printf("[routing] open log: %v", err)
	}
	failureLog, err := failurelog.NewWriter(failurePath)
	if err != nil {
		log.Printf("[failures] open log: %v", err)
	}
	s := &Server{
		agent:             a,
		events:            newEventHub(),
		cfgSvc:            cfgService,
		openModels:        openModelsResolver,
		runtimesSvc:       rtSvc,
		routingLog:        routeLog,
		failureLog:        failureLog,
		requestAccounting: map[string]requestAccountingSnapshot{},
		turnBroker:        broker.New(),
		profileBroker:     agent.NewProfileBroker(),
	}
	s.providerSvc = providers.New(cfgService, openModelsResolver, router, coordinator, cloudFactory, registry, nil)
	s.providerSvc.SetRoutingLog(routeLog)
	// OpenAI-compatible cloud clients serve arbitrary models over one wire
	// protocol, so their vision capability must come from the model, not the
	// transport. Anthropic/Bedrock clients keep their fixed answer.
	s.providerSvc.SetModelSupportsVision(s.cloudModelSupportsVision)
	s.providerSvc.SetProfileModelEvidence(s.profileModelEvidence)
	// The live meter denominator must track the same capacity the turn used.
	s.agent.SetContextWindowResolver(s.cloudContextWindow)
	s.agent.SetManagedCandidates(s.DispatchCandidates)
	// Build the shared vision-as-tool store and service. Cloud vision is the
	// preferred lane when a cloud provider is configured; the local/open vision
	// lane remains wired as fallback so images can still work when the cloud
	// lane is unavailable once a local model is validated. The
	// store is threaded into the runner (rewrite) and the service into
	// InstallCapabilities (lookup).
	s.visionStore, s.visionService = toolstack.BuildVision(toolstack.VisionDeps{
		OpenProvider:    func() inference.Provider { return s.providerSvc.Open() },
		OpenVisionModel: openModelsResolver.VisionModel,
		CloudProvider:   func() inference.Provider { return s.providerSvc.Cloud() },
		CloudTarget:     func() (visioninspect.Resolved, bool) { return toolstack.ResolveCloudVision(s.providerSvc.Cloud()) },
	})
	// Construct the persistence service. It wraps the agent for store access;
	// the agent itself is NOT owned by this service. The func-value collaborators
	// read live state from providerSvc at call time.
	s.persistSvc = persistsvc.New(
		a, // ConvAgent — wraps *agent.Agent; nil-safe in all service methods
		cfgService,
		func() string { return s.providerSvc.PrimaryModel() },
		func() string { return s.activeCloudModel() },
		func() *dispatch.Engine { return s.toolSvc.Engine() },
		func() agent.TurnRunner {
			if r := s.providerSvc.Router(); r != nil {
				return r.Tiers().Open
			}
			return nil
		},
		func() inference.Provider { return s.providerSvc.Cloud() },
		func() string { return s.activeCloudModel() },
	)
	// The meter denominator must be the same capacity the runner budgeted
	// against, or the UI reports a percentage of a window that was never used.
	s.persistSvc.SetLocalRuntimeContext(func(model string) (llm.RuntimeContext, error) {
		return llm.ResolveRuntimeContext(context.Background(), s.providerSvc.Open(), model, false)
	})
	s.persistSvc.SetCloudContextWindow(s.cloudContextWindow)
	// Construct the tool catalog service. permBroker is not yet wired here
	// (SetPermissions is called by the caller after construction), so it is
	// passed nil and updated via toolSvc.SetPermBroker in SetPermissions.
	// The store and persistTurn func-values are now sourced from persistSvc.
	s.toolSvc = toolssvc.New(
		nil, // permBroker — wired in SetPermissions
		s.buildSystemPrompt,
		func() conversation.Store { return s.persistSvc.Store() },
		s.persistSvc.PersistTurn,
	)
	s.toolSvc.SetFailureLog(failureLog)
	// Read at wiring time: dispatch reasoning capture is a debugging opt-in, not
	// a hot-reloaded setting, so a config edit takes effect on the next start.
	s.toolSvc.SetCaptureReasoning(s.cfgSvc.Get().CaptureDispatchReasoning)
	// Wire the dispatch pre-flight context-window resolver. Local sub-agents run
	// on the managed llama-server; a cloud sub-agent's window we don't track, so
	// return 0 to disable the guard (the provider's own overflow error remains
	// the backstop).
	//
	// Config edits do not alter an already-serving runtime window.
	s.toolSvc.SetContextWindowResolver(func(model string, isCloud bool) int {
		if isCloud {
			// A cloud sub-agent's window is knowable when the provider
			// publishes it; use that. Zero still means "no guard" for models
			// we have no evidence for, so this only ever adds a ceiling we can
			// justify — it never invents one.
			if window, ok := s.cloudContextWindow(model); ok {
				return window
			}
			return 0
		}
		cfg := s.cfgSvc.Get()
		if cfg.OpenRuntime == "llama_server" {
			capacity, err := llm.ResolveRuntimeContext(context.Background(), s.providerSvc.Open(), model, false)
			if err != nil {
				return 0
			}
			return capacity.Window
		}
		return modelwindow.LocalRuntimeWindow(cfg, model)
	})
	// Wire the in-process turn runner with nil Perms (permBroker not yet set).
	// Rebuilt in SetPermissions once the broker is wired. workerRunner stays nil
	// until SelectExecutionMode picks worker mode, so a Server built directly (the
	// test suite) always runs turns in-process and never spawns a worker.
	s.inProcessRunner = runnersvc.New(s.runnerDeps())
	return s
}

// runnerDeps builds the runner.Deps snapshot from current server state.
// Called at NewServer time and again when SetPermissions wires the broker.
func (s *Server) runnerDeps() runnersvc.Deps {
	var autonomy agent.AutonomyContextReader
	if s.persistSvc != nil {
		autonomy = s.persistSvc.Store()
	}
	return runnersvc.Deps{
		Providers: s.providerSvc,
		Tools:     s.toolSvc,
		Persist:   s.persistSvc,
		Autonomy:  autonomy,
		Config:    s.cfgSvc,
		Perms:     s.permBroker,
		Agent:     s.agent,
		// Shared with the inspect_image VisionService (below): the runner
		// registers image blocks here as placeholders; the tool looks them up.
		VisionStore: s.visionStore,
		// Live accessor: s.watchdog is wired by InitWatchdog and mutated by
		// UpdateConfig AFTER this runner is built, so the runner reads it at
		// turn time rather than capturing the (often still-nil) current value.
		Watchdog: func() *watchdog.Watchdog { return s.watchdog },
		// Live accessor for the active capability profile (planning fence /
		// future modes). Read at turn time so a mid-session /mode switch takes
		// effect on the next turn.
		Profiles: func(convID string) agent.Profile {
			if s.profileBroker == nil {
				return agent.Profile{}
			}
			return s.profileBroker.Active(convID)
		},
		// Per-attempt destination capacity. Consulted with the model the
		// attempt actually targets, so a failover to a different model budgets
		// against that model's window instead of the primary's.
		CloudContextWindow: s.cloudContextWindow,
		RoutingLog:         s.routingLog,
		FailureLog:         s.failureLog,
	}
}

// SelectExecutionMode chooses which turn runners are available based on the
// live config's ExecutionMode. It is the seam that arms crash isolation:
//
//   - "in_process" → leave workerRunner nil, so every turn runs on the embedded
//     in-process runnersvc.Core (fast, what the test suite constructs). A Server
//     that never calls this method (the hermetic suite) stays in-process and
//     never spawns a worker process.
//   - anything else, including the production default "worker" and empty →
//     build the worker.NewWorkerRunner (child-process execution) and hold it
//     ALONGSIDE the in-process runner. The front door then picks per turn:
//     turns that touch no host-side MCP tool run in the worker (a crash takes
//     down only that turn's process; the host survives — see
//     TestWorker_CrashMidTurnIsIsolated). MCP-involving turns run there too:
//     host MCP tools are advertised into the worker and invoked back on the
//     host over the turn stream.
//
// MCP advertisement happens per turn (not as a startup snapshot) for the same
// reason the runner pick did: MCP servers connect in the BACKGROUND after this
// method runs, and AddMcpServer can register tools at runtime — so a one-time
// snapshot would advertise nothing even when servers are configured.
//
// Called from cmd/cercano/main.go's server wiring AFTER the real config,
// permissions, and secrets are injected — so production arms worker mode while
// the hermetic test suite keeps the in-process default untouched.
func (s *Server) SelectExecutionMode() error {
	s.selectExecutionMode(worker.SpawnPolicy{})
	return s.ConfigureBudgetReviews()
}

// ConfigureInstalledWorker preserves ordinary host services and execution-mode
// behavior, but never uses discovery for a selected installed keg.
func (s *Server) ConfigureInstalledWorker(policy worker.SpawnPolicy) error {
	if err := policy.ValidateInstalled(); err != nil {
		return err
	}
	s.selectExecutionMode(policy)
	return s.ConfigureBudgetReviews()
}

func (s *Server) selectExecutionMode(policy worker.SpawnPolicy) {
	mode := s.cfgSvc.Get().ExecutionMode
	s.budgetReviewWorkerMode.Store(mode != "in_process")
	if mode == "in_process" {
		// Explicit embedded/test mode: no worker runner; all turns in-process.
		s.workerRunner = nil
		return
	}
	// Production default ("worker" or empty): arm worker-process execution. The
	// in-process runner stays as the fallback for MCP-involving turns.
	s.workerRunner = worker.NewWorkerRunnerWithPolicy(
		policy,
		s.persistSvc, // pre-assembles history + project context
		s.cfgSvc,     // builds the ConfigSnapshot
		s.permBroker, // permission mode + decisions
		func(ctx context.Context, id, parentID, projectDir, model string, grantedTools []string) error {
			st := s.persistSvc.Store()
			if st == nil {
				return nil
			}
			return st.EnsureSubagentConversation(ctx, id, parentID, projectDir, model, grantedTools)
		}, // worker-side dispatch: create the sub-agent conversation row on the host
		func(ctx context.Context, convID, name string) error {
			return s.setSessionProfile(convID, name)
		}, // worker-side session-control capabilities: switch the host profile broker
		func() inference.Provider { return s.OpenLLMProvider() }, // answers the worker's OpenInferenceRequests
		s.openModels.Model,  // resolves effective active-runtime open tier models for the snapshot
		s.turnModelEvidence, // host-resolved capability evidence for every model the turn might address
		s.restartRuntimeTool,
	)
	if reader, ok := s.workerRunner.(worker.ProfileReaderSetter); ok {
		reader.SetProfileReader(func(convID string) agent.Profile {
			if s.profileBroker == nil {
				return agent.Profile{}
			}
			return s.profileBroker.Active(convID)
		})
	}
	// Bridge host MCP tools into the worker. The host keeps sole ownership of
	// every MCP subprocess, its ready-state machine and its restart semantics;
	// the worker gets proxy tools that call back over the turn stream. Both
	// closures read the LIVE registry per call, so servers that connect in the
	// background or are added at runtime are picked up without a restart.
	if bridge, ok := s.workerRunner.(worker.McpBridgeSetter); ok {
		bridge.SetMCPBridge(s.advertiseMCPTools, s.callMCPTool)
	}

	// Wire the host conversation store as the autonomy ledger the worker's
	// autonomous-mode capabilities proxy to over the turn stream. The ledger is
	// durable, user-visible state, so it stays host-owned; the worker never
	// opens SQLite.
	if history, ok := s.workerRunner.(worker.HistorySetter); ok {
		history.SetHistory(s.persistSvc.Store())
	}
	if ledger, ok := s.workerRunner.(worker.AutonomyLedgerSetter); ok {
		ledger.SetAutonomyLedger(worker.HostAutonomyLedger(s.persistSvc.Store()))
	}

	if recorder, ok := s.workerRunner.(worker.DispatchEventSinkSetter); ok {
		if store, ok := s.persistSvc.Store().(conversation.DispatchEventStore); ok {
			recorder.SetDispatchEventSink(worker.HostDispatchEventSink(store))
		}
	}

	if control, ok := s.workerRunner.(worker.TasksSetter); ok {
		control.SetTasks(serverTasks{s})
	}
	if control, ok := s.workerRunner.(worker.SessionModelSetter); ok {
		control.SetSessionModel(s.sessionModel)
	}

	s.configureWorkerAccounting()
	log.Printf("[server] execution mode: worker (turns run in isolated child processes; " +
		"host MCP tools are proxied into the worker)")
}

// advertiseMCPTools snapshots the live MCP-origin tools for a worker turn.
func (s *Server) advertiseMCPTools() []worker.McpToolAdvert {
	if s.toolSvc == nil || s.toolSvc.Registry() == nil {
		return nil
	}
	var out []worker.McpToolAdvert
	for _, t := range s.toolSvc.Registry().All() {
		if agenttools.OriginOf(t) != agenttools.OriginMCP {
			continue
		}
		out = append(out, worker.McpToolAdvert{
			Name:        t.Name(),
			Description: t.Description(),
			Schema:      t.Schema(),
			Destructive: agenttools.IsDestructive(t),
		})
	}
	return out
}

// callMCPTool invokes one MCP tool on behalf of a worker and returns the
// marshalled agenttools.Result. Resolution happens against the live registry at
// call time, so a server restarted mid-turn is picked up and a removed one
// yields a clean error the model can act on.
func (s *Server) callMCPTool(ctx context.Context, name string, args json.RawMessage) (json.RawMessage, error) {
	if s.toolSvc == nil || s.toolSvc.Registry() == nil {
		return nil, fmt.Errorf("mcp tool %q unavailable: no tool registry", name)
	}
	t, ok := s.toolSvc.Registry().Get(name)
	if !ok {
		return nil, fmt.Errorf("mcp tool %q is no longer registered", name)
	}
	if agenttools.OriginOf(t) != agenttools.OriginMCP {
		// Refuse to run a non-MCP tool through the MCP path: the worker has its
		// own built-ins, and honoring this would let a stale advertisement reach
		// a first-party tool under MCP naming.
		return nil, fmt.Errorf("tool %q is not an MCP tool", name)
	}
	res, err := t.Execute(ctx, args)
	if err != nil {
		return nil, err
	}
	return json.Marshal(res)
}

// pickTurnRunner chooses the runner for THIS turn. Default: the in-process
// runner. Use the worker only when worker mode is armed (workerRunner != nil)
// AND the turn touches no host-side MCP tool — the worker excludes host-side
// MCP tools, so an MCP-involving turn must run in-process to keep them. One
// if-check on the hot path; no logging (the mode was logged once at selection).
func (s *Server) pickTurnRunner() runnersvc.TurnRunner {
	if s.workerRunner != nil {
		return s.workerRunner
	}
	return s.inProcessRunner
}

// hasMCPTools reports whether the host tool registry currently holds any
// MCP-origin tool. It no longer influences runner selection — host MCP tools are
// proxied into the worker, so MCP-involving turns keep their process isolation.
// Retained as the canonical live-registry query (advertiseMCPTools applies the
// same origin filter). The registry read is cheap and concurrency-safe
// (agenttools.Registry guards All() with an RWMutex), so a concurrent
// AddMcpServer at worst yields a momentarily stale answer.
func (s *Server) hasMCPTools() bool {
	if s.toolSvc == nil || s.toolSvc.Registry() == nil {
		return false
	}
	for _, t := range s.toolSvc.Registry().All() {
		if agenttools.OriginOf(t) == agenttools.OriginMCP {
			return true
		}
	}
	return false
}

// SetConfigPersistence enables config persistence by storing the config path and current state.
func (s *Server) SetConfigPersistence(path string, cfg config.Config) error {
	if err := s.cfgSvc.SetPath(path); err != nil {
		return err
	}
	if err := s.cfgSvc.Set(cfg); err != nil {
		return err
	}
	if s.runtimesSvc != nil {
		s.runtimesSvc.RefreshRuntimeEndpoints()
	}
	return nil
}

// UpdateConfig implements proto.AgentServer — updates runtime config without restart.
//
// Split: the config service owns parse→validate→mutate→persist; the
// provider/runtime-facing block (health-monitor restart, open inference
// provider rebuild + open TurnRunner reset) stays on the front door and runs AFTER cfgSvc is
// updated. Config mutation and provider reconfiguration are now sequential
// (previously atomic under one cfgMu span) — a concurrent reader can momentarily
// observe new config with old provider wiring (documented trade-off).
func (s *Server) UpdateConfig(ctx context.Context, req *proto.UpdateConfigRequest) (*proto.UpdateConfigResponse, error) {
	ctx, work, err := s.beginSettingsWork(ctx)
	if err != nil {
		return nil, err
	}
	defer work.finish()
	s.configApplyMu.Lock()
	defer s.configApplyMu.Unlock()
	return s.updateConfigLocked(ctx, req, nil)
}

func (s *Server) updateConfigLocked(ctx context.Context, req *proto.UpdateConfigRequest, authoritative *config.Config) (*proto.UpdateConfigResponse, error) {
	if s.coexistence != nil {
		if err := s.validateSharedSettings(req, authoritative); err != nil {
			return nil, err
		}
	}
	if req.CloudApiKey != "" {
		if err := secrets.CheckAllowed(); err != nil {
			return nil, err
		}
	}
	if req.GetCloudModel() != "" {
		return &proto.UpdateConfigResponse{Success: false, Message: "cloud_model is retired; edit profile quality choices"}, nil
	}
	// Take a snapshot to work from. Mutations accumulate into this local copy,
	// then cfgSvc.Set(c) commits everything atomically at the end. This keeps
	// each individual step free of cfgMu (cfgSvc's internal lock is fine-grained).
	c := s.cfgSvc.Get()
	// File adoption has semantic presence independent of protobuf's nonempty
	// patch fields. In particular, removing an override must rebuild the open
	// runner using the newly resolved model, not retain the old explicit pick.
	fileModelChanged := false
	if authoritative != nil {
		before, _ := c.Models.OverrideFor(c.OpenRuntime, config.TierEveryday)
		after, _ := authoritative.Models.OverrideFor(authoritative.OpenRuntime, config.TierEveryday)
		fileModelChanged = before != after
	}

	var changes []string
	var effects []func()
	var cloudEffect func() error

	// Persist llama-server launch settings without starting or restarting it.
	if req.LlamaContextSize != "" {
		v := strings.ToLower(strings.TrimSpace(req.LlamaContextSize))
		if v == "auto" {
			c.LlamaServer.ContextSize = nil
		} else {
			n, err := strconv.ParseUint(v, 10, strconv.IntSize-1)
			if err != nil || n == 0 {
				return &proto.UpdateConfigResponse{
					Success: false,
					Message: fmt.Sprintf("invalid llama_context_size %q: expected auto or a positive decimal integer", req.LlamaContextSize),
				}, nil
			}
			size := int(n)
			c.LlamaServer.ContextSize = &size
			v = strconv.Itoa(size)
		}
		changes = append(changes, "llama_server.context_size="+v+" (takes effect on runtime restart)")
	}
	if req.LlamaGpuLayers != "" {
		v := strings.ToLower(strings.TrimSpace(req.LlamaGpuLayers))
		if v != "auto" && v != "all" {
			n, err := strconv.ParseUint(v, 10, strconv.IntSize-1)
			if err != nil {
				return &proto.UpdateConfigResponse{
					Success: false,
					Message: fmt.Sprintf("invalid llama_gpu_layers %q: expected auto, all, or a non-negative decimal integer", req.LlamaGpuLayers),
				}, nil
			}
			v = strconv.FormatUint(n, 10)
		}
		c.LlamaServer.GPULayers = v
		changes = append(changes, "llama_server.gpu_layers="+v+" (takes effect on runtime restart)")
	}

	if req.OllamaUrl != "" {
		u, err := url.ParseRequestURI(req.OllamaUrl)
		if err != nil || (u.Scheme != "http" && u.Scheme != "https") {
			return &proto.UpdateConfigResponse{
				Success: false,
				Message: fmt.Sprintf("invalid ollama_url %q: must be a valid http:// or https:// URL", req.OllamaUrl),
			}, nil
		}
		// Provider block handled by providerSvc.Reconfigure (called below after
		// all mutations are assembled).
		changes = append(changes, fmt.Sprintf("ollama_url=%s", req.OllamaUrl))
		fmt.Printf("UpdateConfig: Ollama URL set to %s (health monitor started)\n", req.OllamaUrl)
	}

	if req.OpenModel != "" {
		// Provider block handled by providerSvc.Reconfigure (called below after
		// all mutations are assembled).
		changes = append(changes, fmt.Sprintf("local_model=%s", req.OpenModel))
		fmt.Printf("UpdateConfig: Local model set to %s\n", req.OpenModel)
	}

	if req.OpenDefaultModel != "" {
		// Applied before the open_runtime switch below so a request carrying
		// both resolves an ambiguous-model detection in one round trip —
		// detection and the engine-model pick both read LlamaServer.DefaultModel.
		c.LlamaServer.DefaultModel = req.OpenDefaultModel
		changes = append(changes, fmt.Sprintf("open_default_model=%s", req.OpenDefaultModel))
		fmt.Printf("UpdateConfig: llama-server default model set to %s\n", req.OpenDefaultModel)
	}

	if req.OpenRuntime != "" {
		if req.OpenRuntime != "ollama" && req.OpenRuntime != "llama_server" && req.OpenRuntime != "mistralrs" {
			return &proto.UpdateConfigResponse{
				Success: false,
				Message: fmt.Sprintf("invalid local_runtime %q: expected ollama, llama_server, or mistralrs", req.OpenRuntime),
			}, nil
		}
		if s.providerSvc.Registry() == nil {
			return &proto.UpdateConfigResponse{
				Success: false,
				Message: "engine registry is not configured",
			}, nil
		}
		if _, err := s.providerSvc.Registry().GetEngine(req.OpenRuntime); err != nil {
			return &proto.UpdateConfigResponse{
				Success: false,
				Message: fmt.Sprintf("local runtime %q is not available: %v", req.OpenRuntime, err),
			}, nil
		}
		// Runtime-swap auto-configure: for llama_server, run headless detection
		// so an edit like `local_runtime: llama_server` in config.yaml
		// populates Binary from the environment (PATH lookup) instead of
		// silently landing a swap that fails on the next inference call.
		// DefaultModel is deliberately NOT persisted from detection: the pin
		// is an explicit user override of the warm model, and an unset pin now
		// falls back to the most-capable tier, so a transient auto-pick must
		// not freeze into config.yaml. The swap itself proceeds either way —
		// a failed detection lands as a OpenRuntimeStatusChanged{ok=false}
		// event so the CLI can offer the install/model-picker flow.
		if req.OpenRuntime == "llama_server" {
			// Detect populates c.LlamaServer.Binary (and, when it can
			// auto-pick, DefaultModel) in place from the environment (PATH +
			// GGUF scan). We no longer capture the error here — the fresh chip
			// is emitted by the runtime-agnostic openRuntimeStatus broadcast
			// below, which re-derives readiness.
			pin := c.LlamaServer.DefaultModel
			if err := llamaserver.Detect(ctx, &c.LlamaServer); err != nil {
				fmt.Printf("UpdateConfig: llama-server detection: %v\n", err)
			} else {
				fmt.Printf("UpdateConfig: llama-server auto-configured — binary=%s default_model=%s\n",
					c.LlamaServer.Binary, c.LlamaServer.DefaultModel)
			}
			c.LlamaServer.DefaultModel = pin
		}
		// Provider block handled by providerSvc.Reconfigure (called below after
		// all mutations are assembled). The resolved model is computed here and
		// passed via ReconfigureArgs so Reconfigure doesn't re-detect.
		changes = append(changes, fmt.Sprintf("local_runtime=%s", req.OpenRuntime))
		fmt.Printf("UpdateConfig: Local runtime set to %s\n", req.OpenRuntime)
		// Ensure the runtime's wanted model set is on disk — engine-agnostic
		// download-on-switch. One call for EVERY runtime: the manager resolves
		// each wanted ref against inventory and enqueues any missing download.
		// Idempotent and non-blocking, so a runtime whose models are already
		// present is a cheap no-op, and one that needs a fetch kicks it in the
		// background. Then emit the fresh open-runtime status through the
		// runtime-agnostic readiness path so the CLI's chip reflects the
		// runtime being switched to — ready / downloading / missing.
		effects = append(effects, func() { s.ensureRuntimeModelsPresent(ctx, c, req.OpenRuntime) })
		effects = append(effects, func() { s.broadcastOpenRuntimeStatus(s.openRuntimeStatus(ctx, c, req.OpenRuntime)) })
	}

	if req.ElideToolResults != "" {
		v := strings.ToLower(strings.TrimSpace(req.ElideToolResults))
		if v != "true" && v != "false" {
			return &proto.UpdateConfigResponse{
				Success: false,
				Message: fmt.Sprintf("invalid elide_tool_results %q: expected \"true\" or \"false\"", req.ElideToolResults),
			}, nil
		}
		c.Compaction.ElideToolResults = v == "true"
		changes = append(changes, fmt.Sprintf("elide_tool_results=%s", v))
		effects = append(effects, func() { s.broadcastConfigChanged("elide_tool_results", v) })
		fmt.Printf("UpdateConfig: elide_tool_results set to %s\n", v)
	}

	if req.LossyToolElision != "" {
		v := strings.ToLower(strings.TrimSpace(req.LossyToolElision))
		if v != "true" && v != "false" {
			return &proto.UpdateConfigResponse{
				Success: false,
				Message: fmt.Sprintf("invalid lossy_tool_elision %q: expected \"true\" or \"false\"", req.LossyToolElision),
			}, nil
		}
		c.Compaction.LossyToolElision = v == "true"
		changes = append(changes, fmt.Sprintf("lossy_tool_elision=%s", v))
		effects = append(effects, func() { s.broadcastConfigChanged("lossy_tool_elision", v) })
		fmt.Printf("UpdateConfig: lossy_tool_elision set to %s\n", v)
	}

	if req.ToolLoopMaxIterations != "" {
		n, err := strconv.Atoi(strings.TrimSpace(req.ToolLoopMaxIterations))
		if err != nil || !config.ValidateToolLoopMaxIterations(n) {
			return &proto.UpdateConfigResponse{
				Success: false,
				Message: fmt.Sprintf("invalid tool_loop_max_iterations %q: expected -1 or a non-negative integer", req.ToolLoopMaxIterations),
			}, nil
		}
		c.ToolLoop.MaxIterations = n
		changes = append(changes, fmt.Sprintf("tool_loop.max_iterations=%d", n))
		effects = append(effects, func() { s.broadcastConfigChanged("tool_loop.max_iterations", strconv.Itoa(n)) })
		fmt.Printf("UpdateConfig: tool_loop.max_iterations set to %d\n", n)
	}

	if req.AgentShutdownOnLastClient != "" {
		v := strings.ToLower(strings.TrimSpace(req.AgentShutdownOnLastClient))
		if v != "true" && v != "false" {
			return &proto.UpdateConfigResponse{
				Success: false,
				Message: fmt.Sprintf("invalid agent_shutdown_on_last_client %q: expected \"true\" or \"false\"", req.AgentShutdownOnLastClient),
			}, nil
		}
		c.Agent.ShutdownOnLastClient = v == "true"
		changes = append(changes, fmt.Sprintf("agent.shutdown_on_last_client=%s", v))
		effects = append(effects, func() { s.broadcastConfigChanged("agent.shutdown_on_last_client", v) })
		fmt.Printf("UpdateConfig: agent.shutdown_on_last_client set to %s\n", v)
	}

	// mistral.rs runtime settings (Runtime tab). Sparse-patch: "" = unchanged,
	// "-" clears. Take effect on the next runtime start.
	if req.MistralrsIsq != "" {
		if req.MistralrsIsq == "-" {
			c.MistralRS.ISQ = ""
		} else {
			c.MistralRS.ISQ = strings.TrimSpace(req.MistralrsIsq)
		}
		changes = append(changes, fmt.Sprintf("mistralrs.isq=%s", c.MistralRS.ISQ))
		fmt.Printf("UpdateConfig: mistralrs.isq set to %q\n", c.MistralRS.ISQ)
	}
	if req.MistralrsPagedAttn != "" {
		v := strings.ToLower(strings.TrimSpace(req.MistralrsPagedAttn))
		if v != "auto" && v != "on" && v != "off" {
			return &proto.UpdateConfigResponse{
				Success: false,
				Message: fmt.Sprintf("invalid mistralrs_paged_attn %q: expected auto, on, or off", req.MistralrsPagedAttn),
			}, nil
		}
		c.MistralRS.PagedAttn = v
		changes = append(changes, fmt.Sprintf("mistralrs.paged_attn=%s", v))
		fmt.Printf("UpdateConfig: mistralrs.paged_attn set to %s\n", v)
	}
	if req.MistralrsPaMemoryFraction != "" {
		if req.MistralrsPaMemoryFraction == "-" {
			c.MistralRS.PAMemoryFraction = ""
		} else {
			f, err := strconv.ParseFloat(strings.TrimSpace(req.MistralrsPaMemoryFraction), 64)
			if err != nil || f <= 0 || f > 1 {
				return &proto.UpdateConfigResponse{
					Success: false,
					Message: fmt.Sprintf("invalid mistralrs_pa_memory_fraction %q: expected a number in (0, 1]", req.MistralrsPaMemoryFraction),
				}, nil
			}
			c.MistralRS.PAMemoryFraction = strings.TrimSpace(req.MistralrsPaMemoryFraction)
		}
		changes = append(changes, fmt.Sprintf("mistralrs.pa_memory_fraction=%s", c.MistralRS.PAMemoryFraction))
		fmt.Printf("UpdateConfig: mistralrs.pa_memory_fraction set to %q\n", c.MistralRS.PAMemoryFraction)
	}
	if req.MistralrsPaMemoryMb != "" {
		if req.MistralrsPaMemoryMb == "-" {
			c.MistralRS.PAMemoryMB = 0
		} else {
			mb, err := strconv.Atoi(strings.TrimSpace(req.MistralrsPaMemoryMb))
			if err != nil || mb <= 0 {
				return &proto.UpdateConfigResponse{
					Success: false,
					Message: fmt.Sprintf("invalid mistralrs_pa_memory_mb %q: expected a positive integer (MB)", req.MistralrsPaMemoryMb),
				}, nil
			}
			c.MistralRS.PAMemoryMB = mb
		}
		changes = append(changes, fmt.Sprintf("mistralrs.pa_memory_mb=%d", c.MistralRS.PAMemoryMB))
		fmt.Printf("UpdateConfig: mistralrs.pa_memory_mb set to %d\n", c.MistralRS.PAMemoryMB)
	}

	if req.CompactionEnabled != "" {
		v := strings.ToLower(strings.TrimSpace(req.CompactionEnabled))
		if v != "true" && v != "false" {
			return &proto.UpdateConfigResponse{
				Success: false,
				Message: fmt.Sprintf("invalid compaction_enabled %q: expected \"true\" or \"false\"", req.CompactionEnabled),
			}, nil
		}
		enabled := v == "true"
		c.Compaction.Enabled = enabled
		// Flip the runtime kill switch. In-flight passes finish; new Schedule
		// calls noop when disabled. Nil-guarded because the server may run
		// without a persistent store (no compGen wired).
		effects = append(effects, func() { s.persistSvc.SetCompactionEnabled(enabled) })
		changes = append(changes, fmt.Sprintf("compaction_enabled=%s", v))
		effects = append(effects, func() { s.broadcastConfigChanged("compaction_enabled", v) })
		fmt.Printf("UpdateConfig: compaction_enabled set to %s\n", v)
	}

	if req.ToolElisionOnly != "" {
		v := strings.ToLower(strings.TrimSpace(req.ToolElisionOnly))
		if v != "true" && v != "false" {
			return &proto.UpdateConfigResponse{
				Success: false,
				Message: fmt.Sprintf("invalid tool_elision_only %q: expected \"true\" or \"false\"", req.ToolElisionOnly),
			}, nil
		}
		on := v == "true"
		c.Compaction.ToolElisionOnly = on
		// Hot-swap the pass mode on the running generator; nil-guarded like
		// SetCompactionEnabled.
		effects = append(effects, func() { s.persistSvc.SetToolElisionOnly(on) })
		changes = append(changes, fmt.Sprintf("tool_elision_only=%s", v))
		effects = append(effects, func() { s.broadcastConfigChanged("tool_elision_only", v) })
		fmt.Printf("UpdateConfig: tool_elision_only set to %s\n", v)
	}

	retentionChanged := false
	if req.RawRetentionDays != "" {
		n, err := strconv.Atoi(strings.TrimSpace(req.RawRetentionDays))
		if err != nil || n < 0 {
			return &proto.UpdateConfigResponse{
				Success: false,
				Message: fmt.Sprintf("invalid raw_retention_days %q: expected a non-negative integer", req.RawRetentionDays),
			}, nil
		}
		c.Compaction.Retention.RawRetentionDays = n
		changes = append(changes, fmt.Sprintf("raw_retention_days=%d", n))
		effects = append(effects, func() { s.broadcastConfigChanged("raw_retention_days", strconv.Itoa(n)) })
		fmt.Printf("UpdateConfig: raw_retention_days set to %d\n", n)
		retentionChanged = true
	}
	if req.CompactedRetentionDays != "" {
		n, err := strconv.Atoi(strings.TrimSpace(req.CompactedRetentionDays))
		if err != nil || n < 0 {
			return &proto.UpdateConfigResponse{
				Success: false,
				Message: fmt.Sprintf("invalid compacted_retention_days %q: expected a non-negative integer", req.CompactedRetentionDays),
			}, nil
		}
		c.Compaction.Retention.CompactedRetentionDays = n
		changes = append(changes, fmt.Sprintf("compacted_retention_days=%d", n))
		effects = append(effects, func() { s.broadcastConfigChanged("compacted_retention_days", strconv.Itoa(n)) })
		fmt.Printf("UpdateConfig: compacted_retention_days set to %d\n", n)
		retentionChanged = true
	}
	if req.KeepForever != "" {
		v := strings.ToLower(strings.TrimSpace(req.KeepForever))
		if v != "true" && v != "false" {
			return &proto.UpdateConfigResponse{
				Success: false,
				Message: fmt.Sprintf("invalid keep_forever %q: expected \"true\" or \"false\"", req.KeepForever),
			}, nil
		}
		c.Compaction.Retention.KeepForever = v == "true"
		changes = append(changes, fmt.Sprintf("keep_forever=%s", v))
		effects = append(effects, func() { s.broadcastConfigChanged("keep_forever", v) })
		fmt.Printf("UpdateConfig: keep_forever set to %s\n", v)
		retentionChanged = true
	}
	// Push the reconciled retention block to the background sweeper so the
	// next sweep uses the new horizons without waiting for a restart.
	if retentionChanged {
		r := c.Compaction.Retention
		effects = append(effects, func() {
			s.persistSvc.UpdateRetentionConfig(retention.Config{
				RawRetentionDays:       r.RawRetentionDays,
				CompactedRetentionDays: r.CompactedRetentionDays,
				KeepForever:            r.KeepForever,
			})
		})
	}

	// Cloud changes go through the active profile + rebuildCloud(). The
	// profile is the single source of truth (see activeCloudModel); writing
	// req.CloudModel anywhere else just creates the kind of split-state bug
	// where the displayed/persisted model and the actually-used model
	// disagree. cloud_provider is treated as a legacy display field with no
	// effect on routing (flavor on the profile is what matters at request
	// time).
	wantCloudRebuild := req.CloudProvider != "" || req.CloudModel != "" || req.CloudApiKey != "" || req.CloudBaseUrl != ""
	if wantCloudRebuild {
		// Mutate the active profile in the local snapshot, commit it to cfgSvc,
		// then drive rebuildCloudLocked (which reads a fresh snapshot from cfgSvc).
		activeName := c.ActiveCloudProfile
		idx := -1
		for i, p := range c.CloudProfiles {
			if p.Name == activeName {
				idx = i
				break
			}
		}
		if idx < 0 {
			return &proto.UpdateConfigResponse{
				Success: false,
				Message: "no active cloud profile — create one via SetCloudProfile / SetActiveCloudProfile before /config can update cloud fields",
			}, nil
		}
		if req.CloudModel != "" {
			c.CloudProfiles[idx].Model = req.CloudModel
			c.CloudProfiles[idx].ModelPinned = true
		}
		if req.CloudBaseUrl != "" {
			c.CloudProfiles[idx].BaseURL = req.CloudBaseUrl
		}
		profileName := c.CloudProfiles[idx].Name

		// Credential and provider effects are admitted only after publication.
		cloudEffect = func() error {
			if req.CloudApiKey != "" {
				if st := s.cfgSvc.Secrets(); st != nil {
					if err := st.Set(profileName, req.CloudApiKey); err != nil {
						return err
					}
				}
			}
			return s.rebuildCloudLocked()
		}
		summary := profileName
		if req.CloudModel != "" {
			summary += "/" + req.CloudModel
		}
		changes = append(changes, "cloud="+summary)
		fmt.Printf("UpdateConfig: Cloud profile %q rebuilt\n", profileName)
	}

	watchdogChanged := false
	if req.WatchdogEnabled != "" {
		c.Watchdog.Enabled = req.WatchdogEnabled == "true"
		changes = append(changes, fmt.Sprintf("watchdog_enabled=%s", req.WatchdogEnabled))
		watchdogChanged = true
	}
	if req.WatchdogEcho != "" {
		c.Watchdog.Echo = req.WatchdogEcho == "true"
		changes = append(changes, fmt.Sprintf("watchdog_echo=%s", req.WatchdogEcho))
		watchdogChanged = true
	}
	if req.WatchdogMode == "challenge-and-justify" || req.WatchdogMode == "strict" {
		c.Watchdog.Mode = req.WatchdogMode
		changes = append(changes, "watchdog_mode="+req.WatchdogMode)
		watchdogChanged = true
	}
	if req.WatchdogEscalateAfter != "" {
		if n, err := strconv.Atoi(req.WatchdogEscalateAfter); err == nil && n >= 1 {
			c.Watchdog.EscalateAfter = n
			changes = append(changes, fmt.Sprintf("watchdog_escalate_after=%d", n))
			watchdogChanged = true
		}
	}
	if req.WatchdogChecks != "" {
		if req.WatchdogChecks == "-" {
			c.Watchdog.Checks = []string{}
		} else {
			parts := strings.Split(req.WatchdogChecks, ",")
			checks := make([]string, 0, len(parts))
			for _, p := range parts {
				if trimmed := strings.TrimSpace(p); trimmed != "" {
					checks = append(checks, trimmed)
				}
			}
			c.Watchdog.Checks = checks
		}
		changes = append(changes, "watchdog_checks="+req.WatchdogChecks)
		watchdogChanged = true
	}
	if req.ModelTierKey == "embedding.open" {
		// The embedding slot is tier UI over the real embedding_model
		// config field — NOT a Models-taxonomy entry — so there's a
		// single source of truth. The embedding engine is built at
		// startup, so the change persists now and applies on restart.
		val := strings.TrimSpace(req.ModelTierValue)
		if val == "-" {
			val = ""
		}
		c.Models.SetOverride(c.OpenRuntime, config.TierEmbedding, val)
		desc := "embedding_model=" + val
		if val == "" {
			desc = "embedding_model unset"
		}
		changes = append(changes, desc+" (takes effect on restart)")
		effects = append(effects, func() { s.broadcastConfigChanged("embedding_model", val) })
	} else if req.ModelTierKey != "" {
		desc, err := config.ApplyModelTierPatch(&c.Models, req.ModelTierKey, req.ModelTierValue)
		if err != nil {
			return &proto.UpdateConfigResponse{Success: false, Message: err.Error()}, nil
		}
		changes = append(changes, desc)
		effects = append(effects, func() { s.broadcastConfigChanged("models."+req.ModelTierKey, req.ModelTierValue) })
		// The watchdog resolves its one-shot model from the taxonomy at build
		// time, so a tier change must rebuild it to take effect.
		watchdogChanged = true
	}
	if watchdogChanged {
		// Rebuild the supervisor from the just-mutated local config snapshot.
		effects = append(effects, func() { s.watchdog = s.buildWatchdogFrom(c.Watchdog, c.Models) })
	}

	if len(changes) == 0 && authoritative == nil {
		return &proto.UpdateConfigResponse{
			Success: true,
			Message: "no changes requested",
		}, nil
	}

	if req.OllamaUrl != "" {
		c.OllamaURL = req.OllamaUrl
		effects = append(effects, func() { s.broadcastConfigChanged("ollama_url", req.OllamaUrl) })
	}
	// Runtime first, so an accompanying OpenModel override keys onto the new
	// active runtime. Switching runtime writes NOTHING to the tiers — the
	// everyday model simply re-resolves (override-else-catalog-default) under
	// the new runtime, so there is never a stale cross-runtime model id.
	if req.OpenRuntime != "" {
		c.OpenRuntime = req.OpenRuntime
		effects = append(effects, func() { s.broadcastConfigChanged("local_runtime", req.OpenRuntime) })
		if req.OpenModel == "" {
			// Reflect the newly-resolved everyday model for the UI. Resolve
			// against the in-flight c (its OpenRuntime is already updated), not
			// the live resolver, which still sees the pre-switch committed config.
			if m := effectiveOpenModelFor(c, config.TierEveryday); m != "" {
				effects = append(effects, func() { s.broadcastConfigChanged("local_model", m) })
			}
		}
	}
	if req.OpenModel != "" {
		// Explicit user pick → an override for the (now-)active runtime.
		c.Models.SetOverride(c.OpenRuntime, config.TierEveryday, req.OpenModel)
		effects = append(effects, func() { s.broadcastConfigChanged("local_model", req.OpenModel) })
	}
	if req.OpenDefaultModel != "" {
		// c.LlamaServer.DefaultModel was already set up top (before the runtime
		// switch) — only the broadcast belongs here.
		effects = append(effects, func() { s.broadcastConfigChanged("open_default_model", req.OpenDefaultModel) })
	}
	if req.CloudProvider != "" {
		c.CloudProvider = req.CloudProvider
		effects = append(effects, func() { s.broadcastConfigChanged("cloud_provider", req.CloudProvider) })
	}
	if req.CloudModel != "" {
		c.CloudModel = req.CloudModel
		effects = append(effects, func() { s.broadcastConfigChanged("cloud_model", req.CloudModel) })
	}
	if req.CloudApiKey != "" {
		c.CloudAPIKey = req.CloudApiKey
		// Presence marker only — never broadcast a raw secret.
		effects = append(effects, func() { s.broadcastConfigChanged("cloud_api_key", "set") })
	}
	if req.CloudBaseUrl != "" {
		c.CloudBaseURL = req.CloudBaseUrl
		effects = append(effects, func() { s.broadcastConfigChanged("cloud_base_url", req.CloudBaseUrl) })
	}

	// Commit all config mutations to the service and persist.
	if authoritative != nil {
		coordinator, err := config.NewConfigCoordinator(s.cfgSvc.Path())
		if err != nil {
			return nil, err
		}
		latest, err := coordinator.Read(ctx)
		if err != nil {
			return nil, err
		}
		if latest.Revision != authoritative.Snapshot().Revision {
			return nil, fmt.Errorf("configuration changed during reload; not applied")
		}
		c = authoritative.Clone()
		if err := s.cfgSvc.Set(c); err != nil {
			return nil, err
		}
	} else {
		if err := s.cfgSvc.SaveAndSet(c); err != nil {
			return nil, grpcstatus.Error(codes.InvalidArgument, err.Error())
		}
		c = s.cfgSvc.Get()
	}
	s.applyRuntimeEndpoints(c)
	if cloudEffect != nil {
		if err := cloudEffect(); err != nil {
			return &proto.UpdateConfigResponse{Success: false, Message: fmt.Sprintf("configuration saved; live cloud application failed: %v", err)}, nil
		}
	}

	// Apply provider/runtime mutations. This runs after cfgSvc.Set so
	// Reconfigure reads the fully-committed config when rebuilding providers.
	// The resolved open model for a runtime swap is computed above; we pass the
	// fully-mutated snapshot so the factory can rebuild with the new runtime.
	mistralLaunchFlagsChanged := req.MistralrsIsq != "" ||
		req.MistralrsPagedAttn != "" || req.MistralrsPaMemoryFraction != ""
	if req.OllamaUrl != "" || req.OpenModel != "" || req.OpenRuntime != "" || fileModelChanged {
		resolvedModel := req.OpenModel
		applyRuntime := req.OpenRuntime
		if fileModelChanged {
			// Use the existing full-runtime rebuild signal even when the new
			// override is empty. Do not mutate RPC fields or run runtime-switch
			// detection/download side effects for an override-only file edit.
			applyRuntime = c.OpenRuntime
			resolvedModel = effectiveOpenModelFor(c, config.TierEveryday)
			effects = append(effects, func() { s.broadcastConfigChanged("local_model", resolvedModel) })
		}
		if resolvedModel == "" && req.OpenRuntime == "llama_server" {
			resolvedModel = runtimeDefaultModel(c, "llama_server")
		}
		if resolvedModel == "" && req.OpenRuntime == "mistralrs" {
			resolvedModel = runtimeDefaultModel(c, "mistralrs")
		}
		if resolvedModel == "" && req.OpenRuntime != "" {
			resolvedModel = effectiveOpenModelFor(c, config.TierEveryday)
		}
		s.providerSvc.Reconfigure(providers.ReconfigureArgs{
			OllamaURL:         req.OllamaUrl,
			OpenModel:         req.OpenModel,
			OpenRuntime:       applyRuntime,
			ResolvedOpenModel: resolvedModel,
			MutatedConfig:     c,
		})
	}

	// mistral.rs launch flags (paged_attn / isq / pa_memory_fraction) are baked
	// into the process command line at Start (argsFor), so a running sidecar
	// won't pick them up until it is restarted. Reconfigure above only re-points
	// in-process routing. Restart the active mistral.rs sidecar so the new
	// flags take effect, naming the resolved model so a simultaneous model
	// change comes up on it rather than the instance's pinned old one. Restart
	// (not Stop+Start) because on the shared model host Stop only releases this
	// agent's hold and Start would re-take it on the unchanged process; Restart
	// relaunches it for every holder.
	// Option (a): if no sidecar is running, do nothing — the flags apply
	// whenever the runtime is next started; we don't eagerly spin one up.
	if mistralLaunchFlagsChanged && strings.EqualFold(c.OpenRuntime, "mistralrs") {
		if rm := s.runtimeMgr(); rm != nil {
			if inst, ok := activeRuntimeInstance(ctx, rm, "mistralrs"); ok {
				model := inst.ModelID
				if m := strings.TrimSpace(c.MistralRS.DefaultModel); m != "" {
					model = m
				}
				if _, err := rm.Restart(ctx, localruntime.RestartRequest{
					InstanceID: inst.ID,
					Runtime:    "mistralrs",
					ModelID:    model,
				}); err != nil {
					fmt.Printf("UpdateConfig: mistralrs sidecar restart failed: %v\n", err)
				} else {
					fmt.Printf("UpdateConfig: mistralrs sidecar restarted to apply launch flags (model=%s)\n", model)
				}
			}
		}
	}

	// Dispatch prefers the mode captured in the immutable provider graph over
	// the live config. Publish a fresh graph after authoritative updates,
	// rather than mixing new policy with old bindings.
	// Rebuild also publishes the new policy when cloud is unavailable, so
	// cloud-only fails closed instead of retaining a stale local-only route.
	if authoritative != nil {
		if err := s.rebuildCloud(); err != nil {
			var unavailable *providers.CloudUnavailableError
			if !errors.As(err, &unavailable) {
				return &proto.UpdateConfigResponse{Success: false, Message: "configuration saved but not applied: " + err.Error()}, nil
			}
			changes = append(changes, "routing refreshed; cloud unavailable: "+err.Error())
		}
	}

	// Publish application notifications only after fallible provider application.
	// The config snapshot above records durability, not admission freshness.
	for _, effect := range effects {
		effect()
	}

	return &proto.UpdateConfigResponse{
		Success: true,
		Message: fmt.Sprintf("updated: [%s]", strings.Join(changes, ", ")),
	}, nil
}

// ShutdownAgent implements proto.AgentServer. It returns before beginning
// shutdown so the requesting client can receive the acknowledgement and let its
// reconnect loop/auto-launch path bring up a fresh agent.
//
// Without a shutdown control, the bounce is driven by RequestSelfShutdown (a
// self-SIGTERM), not a bare BeginShutdown(): only the signal path runs the
// full cleanup() cascade (DrainThenStop → mcpMgr.Stop →
// srv.Shutdown → stopRuntimeInstances), which drains in-flight turns AND stops
// every llama-server child before the process exits. Calling BeginShutdown()
// alone would only close the event streams — kicking clients off while the
// process (and its runtime children) kept running.

func (s *Server) ShutdownAgent(ctx context.Context, req *proto.ShutdownAgentRequest) (*proto.ShutdownAgentResponse, error) {
	if s.shutdownControl != nil {
		return s.shutdownControl(req.GetStatusOnly()), nil
	}
	if req.GetStatusOnly() {
		return &proto.ShutdownAgentResponse{Phase: "unsupported", IncompleteReason: "lifecycle status unavailable"}, nil
	}
	reason := strings.TrimSpace(req.GetReason())
	if reason == "" {
		reason = "client-requested restart"
	}
	log.Printf("ShutdownAgent accepted: %s", reason)
	s.scheduleSelfShutdown()
	return &proto.ShutdownAgentResponse{Accepted: true, Message: "agent shutdown scheduled"}, nil
}

// scheduleSelfShutdown ends the standing event streams (so attached clients see
// the disconnect and begin reconnecting immediately) and then requests process
// shutdown after a short delay. The delay lets the accepting RPC's response
// flush to the caller before the listener closes. RequestSelfShutdown routes
// through the shutdown control's cleanup (or, without one, a self-SIGTERM to
// the main signal handler), the path that drains turns and stops runtime
// children. Shared by ShutdownAgent and the restart_agent capability.
func (s *Server) scheduleSelfShutdown() {
	go func() {
		time.Sleep(150 * time.Millisecond)
		s.BeginShutdown()
		s.RequestSelfShutdown()
	}()
}

// ListConversations implements proto.AgentServer — delegates to persistSvc.
func (s *Server) ListConversations(ctx context.Context, req *proto.ListConversationsRequest) (*proto.ListConversationsResponse, error) {
	started := time.Now()
	if s.resumePersistenceUnavailable() {
		err := resumePersistenceUnavailableError()
		s.logResumeRPCFailure("list_conversations", req, nil, started, err, "persistence_unavailable")
		return nil, err
	}
	resp, err := s.persistSvc.ListConversations(ctx, req)
	if err != nil {
		s.logResumeRPCFailure("list_conversations", req, nil, started, err, "db_failure")
	}
	s.overlayLiveProfiles(resp.GetConversations())
	s.hideListedRecaps(ctx, resp.GetConversations())
	return resp, err
}

// GetConversation implements proto.AgentServer — delegates to persistSvc.
func (s *Server) GetConversation(ctx context.Context, req *proto.GetConversationRequest) (*proto.Conversation, error) {
	started := time.Now()
	if s.resumePersistenceUnavailable() {
		err := resumePersistenceUnavailableError()
		s.logResumeRPCFailure("get_conversation", nil, req, started, err, "persistence_unavailable")
		return nil, err
	}
	resp, err := s.persistSvc.GetConversation(ctx, req)
	if err != nil {
		s.logResumeRPCFailure("get_conversation", nil, req, started, err, "db_failure")
	}
	s.hideRecap(ctx, resp)
	return resp, err
}

// ResumeConversation implements proto.AgentServer — delegates to persistSvc.
func (s *Server) ResumeConversation(ctx context.Context, req *proto.ResumeConversationRequest) (*proto.ResumeConversationResponse, error) {
	started := time.Now()
	if s.resumePersistenceUnavailable() {
		err := resumePersistenceUnavailableError()
		s.logResumeRPCFailure("resume_conversation", nil, req, started, err, "persistence_unavailable")
		return nil, err
	}
	resp, err := s.readSavedHistory(ctx, req)
	if err != nil {
		s.logResumeRPCFailure("resume_conversation", nil, req, started, err, "db_failure")
	}
	return resp, err
}

// StreamResumeConversation implements proto.AgentServer — delegates to persistSvc.
func (s *Server) StreamResumeConversation(req *proto.ResumeConversationRequest, stream proto.Agent_StreamResumeConversationServer) error {
	started := time.Now()
	if s.resumePersistenceUnavailable() {
		err := resumePersistenceUnavailableError()
		s.logResumeRPCFailure("stream_resume_conversation", nil, req, started, err, "persistence_unavailable")
		return err
	}
	err := s.streamSavedHistory(req, stream)
	if err != nil {
		s.logResumeRPCFailure("stream_resume_conversation", nil, req, started, err, "db_failure")
	}
	return err
}

// StreamResumeConversationViewportFirst implements proto.AgentServer — delegates to persistSvc.
func (s *Server) StreamResumeConversationViewportFirst(req *proto.ResumeConversationViewportFirstRequest, stream proto.Agent_StreamResumeConversationViewportFirstServer) error {
	started := time.Now()
	if s.resumePersistenceUnavailable() {
		err := resumePersistenceUnavailableError()
		s.logResumeRPCFailure("stream_resume_conversation_viewport_first", nil, req, started, err, "persistence_unavailable")
		return err
	}
	err := s.streamSavedHistoryPages(req, stream)
	if err != nil {
		s.logResumeRPCFailure("stream_resume_conversation_viewport_first", nil, req, started, err, "db_failure")
	}
	return err
}

func (s *Server) resumePersistenceUnavailable() bool {
	return s == nil || s.persistSvc == nil || s.persistSvc.Store() == nil
}

func resumePersistenceUnavailableError() error {
	return grpcstatus.Error(codes.Unavailable, "conversation persistence unavailable; restart the agent")
}

func (s *Server) logResumeRPCFailure(operation string, listReq *proto.ListConversationsRequest, convReq interface{ GetConversationId() string }, started time.Time, err error, reason string) {
	if s == nil || s.failureLog == nil {
		return
	}
	fields := failurelog.Event{
		"scope":               "resume_page",
		"operation":           operation,
		"reason":              reason,
		"duration_ms":         time.Since(started).Milliseconds(),
		"pid":                 os.Getpid(),
		"persistence_enabled": s.persistSvc != nil && s.persistSvc.Store() != nil,
	}
	if listReq != nil {
		fields["project_dir"] = listReq.GetProjectDir()
		fields["limit"] = listReq.GetLimit()
	}
	if convReq != nil {
		fields["conversation_id"] = convReq.GetConversationId()
	}
	if err != nil {
		fields["message"] = failurelog.SanitizeMessage(err.Error())
		fields["error_kind"] = classifyResumeRPCError(err)
		if code := grpcstatus.Code(err); code != codes.OK {
			if code == codes.PermissionDenied || code == codes.InvalidArgument || code == codes.NotFound {
				fields["reason"] = "access_refused"
			}
			fields["grpc_code"] = code.String()
		}
	}
	s.failureLog.Log("resume.rpc_failure", fields)
}

func classifyResumeRPCError(err error) string {
	if err == nil {
		return "none"
	}
	msg := strings.ToLower(err.Error())
	switch {
	case strings.Contains(msg, "conversation persistence unavailable"), strings.Contains(msg, "no persistent store configured"):
		return "persistence_unavailable"
	case strings.Contains(msg, "database is locked"), strings.Contains(msg, "database table is locked"), strings.Contains(msg, "sqlite_locked"), strings.Contains(msg, "sqlite_busy"):
		return "sqlite_locked"
	case strings.Contains(msg, "no such table"), strings.Contains(msg, "migration"), strings.Contains(msg, "schema"):
		return "sqlite_schema"
	case errors.Is(err, context.Canceled), strings.Contains(msg, "context canceled"):
		return "canceled"
	case errors.Is(err, context.DeadlineExceeded), strings.Contains(msg, "deadline exceeded"):
		return "deadline_exceeded"
	case strings.Contains(msg, "not found"):
		return "not_found"
	default:
		return "unknown"
	}
}

// DeleteConversation implements proto.AgentServer — delegates to persistSvc.
func (s *Server) DeleteConversation(ctx context.Context, req *proto.DeleteConversationRequest) (*proto.DeleteConversationResponse, error) {
	ctx, work, err := s.beginOrdinaryServiceWork(ctx, req.GetConversationId())
	if err != nil {
		return nil, err
	}
	defer work.finish()
	resp, err := s.persistSvc.DeleteConversation(ctx, req)
	persistsvc.ReportWriteFailure(ctx, err)
	return resp, err
}

// RenameConversation implements proto.AgentServer — delegates to persistSvc.
func (s *Server) RenameConversation(ctx context.Context, req *proto.RenameConversationRequest) (*proto.RenameConversationResponse, error) {
	ctx, work, err := s.beginForeground(ctx, req.GetConversationId())
	if err != nil {
		return nil, err
	}
	defer work.finish()
	resp, err := s.persistSvc.RenameConversation(ctx, req)
	persistsvc.ReportWriteFailure(ctx, err)
	if err != nil {
		return nil, err
	}
	if err := work.check(); err != nil {
		return nil, err
	}
	return resp, nil
}

// SetConversationArchived updates the target conversation under foreground admission.
func (s *Server) SetConversationArchived(ctx context.Context, req *proto.SetConversationArchivedRequest) (*proto.SetConversationArchivedResponse, error) {
	ctx, work, err := s.beginForeground(ctx, req.GetConversationId())
	if err != nil {
		return nil, err
	}
	defer work.finish()
	resp, err := s.persistSvc.SetConversationArchived(ctx, req)
	persistsvc.ReportWriteFailure(ctx, err)
	if err != nil {
		return nil, err
	}
	if err := work.check(); err != nil {
		return nil, err
	}
	return resp, nil
}

// ListSubAgents implements proto.AgentServer — delegates to persistSvc. It
// returns the persisted sub-agent (dispatch) conversations spawned under a
// parent conversation so a resumed CLI can reopen each sub-agent tab.
func (s *Server) ListSubAgents(ctx context.Context, req *proto.ListSubAgentsRequest) (*proto.ListSubAgentsResponse, error) {
	return s.persistSvc.ListSubAgents(ctx, req)
}

// DismissSubAgent implements proto.AgentServer — marks a sub-agent conversation
// dismissed so a resumed CLI does not reopen its tab (delegates to the
// persistence service).
func (s *Server) DismissSubAgent(ctx context.Context, req *proto.DismissSubAgentRequest) (*proto.DismissSubAgentResponse, error) {
	ctx, work, err := s.beginChildVisibility(ctx, req.GetConversationId())
	if err != nil {
		return nil, err
	}
	defer work.finish()
	resp, err := s.persistSvc.DismissSubAgent(ctx, req)
	persistsvc.ReportWriteFailure(ctx, err)
	if err != nil {
		return nil, err
	}
	if err := work.check(); err != nil {
		return nil, err
	}
	return resp, nil
}

func (s *Server) ReopenSubAgent(ctx context.Context, req *proto.ReopenSubAgentRequest) (*proto.ReopenSubAgentResponse, error) {
	ctx, work, err := s.beginChildVisibility(ctx, req.GetConversationId())
	if err != nil {
		return nil, err
	}
	defer work.finish()
	resp, err := s.persistSvc.ReopenSubAgent(ctx, req)
	persistsvc.ReportWriteFailure(ctx, err)
	if err != nil {
		return nil, err
	}
	if err := work.check(); err != nil {
		return nil, err
	}
	return resp, nil
}

// ListTools implements proto.AgentServer — enumerates the agent's tool
// registry for the CLI's /tools listing. Returns an empty list when no
// registry was wired (e.g. tests that don't need tools).
func (s *Server) ListTools(ctx context.Context, req *proto.ListToolsRequest) (*proto.ListToolsResponse, error) {
	reg := s.toolSvc.Registry()
	if reg == nil {
		return &proto.ListToolsResponse{}, nil
	}
	tools := reg.All()
	out := &proto.ListToolsResponse{Tools: make([]*proto.BuiltinTool, 0, len(tools))}
	for _, t := range tools {
		out.Tools = append(out.Tools, &proto.BuiltinTool{
			Name:        t.Name(),
			Description: t.Description(),
			Permission:  string(t.Permission()),
			Schema:      string(t.Schema()),
			Destructive: agenttools.IsDestructive(t),
		})
	}
	return out, nil
}

// InvokeTool implements proto.AgentServer — runs the named tool with JSON
// args. Tool errors are surfaced as InvokeToolResponse.error rather than gRPC
// errors so the CLI can render them inline.
func (s *Server) InvokeTool(ctx context.Context, req *proto.InvokeToolRequest) (*proto.InvokeToolResponse, error) {
	if s.coexistence != nil {
		return nil, grpcstatus.Error(codes.FailedPrecondition, "InvokeTool is unsupported in coexistence mode; use an admitted conversation turn")
	}
	resp := &proto.InvokeToolResponse{}
	reg := s.toolSvc.Registry()
	if reg == nil {
		resp.Error = "no tool registry configured"
		return resp, nil
	}
	tool, ok := reg.Get(req.GetName())
	if !ok {
		resp.Error = fmt.Sprintf("unknown tool %q", req.GetName())
		return resp, nil
	}
	argsJSON := req.GetArgsJson()
	if argsJSON == "" {
		argsJSON = "{}"
	}
	result, err := tool.Execute(ctx, []byte(argsJSON))
	if err != nil {
		resp.Error = err.Error()
		return resp, nil
	}
	resp.ResultType = string(result.Type)
	resp.Truncated = result.Truncated
	resp.Note = result.Note
	switch result.Type {
	case agenttools.ResultText:
		resp.Text = result.Text
	case agenttools.ResultRows:
		b, err := json.Marshal(result.Rows)
		if err != nil {
			resp.Error = "marshal rows: " + err.Error()
			return resp, nil
		}
		resp.RowsJson = string(b)
	case agenttools.ResultJSON:
		resp.Json = string(result.JSON)
	}
	return resp, nil
}

// GetContextUsage implements proto.AgentServer. Durable request accounting is
// authoritative across restarts and workers. Live accounting is a fallback when
// no request snapshot has been persisted.
func (s *Server) GetContextUsage(ctx context.Context, req *proto.GetContextUsageRequest) (*proto.GetContextUsageResponse, error) {
	// Durable request accounting is shared with workers and survives resume.
	// An in-process entry must not mask a newer request recorded by a worker.
	durable, err := s.persistSvc.GetContextUsage(ctx, req)
	if err == nil && durable.GetUsageSource() == "snapshot" {
		return durable, nil
	}
	// Fall back to live request accounting when available. It is already the
	// provider-bound, post-compaction/post-elision view and avoids re-walking giant
	// persisted tool-result transcripts on every footer poll.
	if snap, ok := s.latestRequestAccounting(req.GetConversationId()); ok && snap.EstimatedRequestTokens > 0 {
		resp := &proto.GetContextUsageResponse{
			TokensUsed:             int32(snap.EstimatedRequestTokens),
			RawTokens:              int32(snap.MessageTokens),
			MessageTokens:          int32(snap.MessageTokens),
			SystemTokens:           int32(snap.SystemTokens),
			ToolSchemaTokens:       int32(snap.ToolSchemaTokens),
			OutputReserveTokens:    int32(snap.OutputReserveTokens),
			EstimatedRequestTokens: int32(snap.EstimatedRequestTokens),
			ContextWindowKnown:     snap.ContextWindowKnown,
			UsageSource:            "live",
			UsageComputedAt:        time.Now().Unix(),
		}
		if snap.ContextWindow > 0 {
			resp.ModelMax = int32(snap.ContextWindow)
			pct := float64(snap.EstimatedRequestTokens) / float64(snap.ContextWindow)
			if pct > 1 {
				pct = 1
			}
			resp.Percent = pct
		}
		return resp, nil
	}

	return durable, err
}

// SuggestNextPrompt implements proto.AgentServer.
func (s *Server) SuggestNextPrompt(ctx context.Context, req *proto.SuggestNextPromptRequest) (*proto.SuggestNextPromptResponse, error) {
	return s.suggestSavedPrompt(ctx, req)
}

// sanitizeSuggestion is a test shim — the canonical implementation lives in
// hostsvc/persistence as SanitizeSuggestion. Tests in this package call
// sanitizeSuggestion (unexported); this delegates so they keep compiling.
func sanitizeSuggestion(s string) string { return persistsvc.SanitizeSuggestion(s) }

// GetCompactionState implements proto.AgentServer — delegates to persistSvc.
func (s *Server) GetCompactionState(ctx context.Context, req *proto.GetCompactionStateRequest) (*proto.GetCompactionStateResponse, error) {
	return s.readSavedCompaction(ctx, req)
}

// ExportContext implements proto.AgentServer — delegates to persistSvc.
func (s *Server) ExportContext(ctx context.Context, req *proto.ExportContextRequest) (*proto.ExportContextResponse, error) {
	return s.exportSavedContext(ctx, req)
}

// ElideContext implements proto.AgentServer — delegates to persistSvc.
func (s *Server) ElideContext(ctx context.Context, req *proto.ElideContextRequest) (*proto.ElideContextResponse, error) {
	ctx, work, err := s.beginForeground(ctx, req.GetConversationId())
	if err != nil {
		return nil, err
	}
	defer work.finish()
	resp, err := s.persistSvc.ElideContext(ctx, req)
	persistsvc.ReportWriteFailure(ctx, err)
	if err != nil {
		return nil, err
	}
	if err := work.check(); err != nil {
		return nil, err
	}
	return resp, nil
}

// GetConfig implements proto.AgentServer — reports the current runtime config
// without exposing the literal API key. cloud_state is derived from the active
// cloud provider's Name() ("NONE" → "absent", everything else → "ok").
func (s *Server) effectiveOpenTierSlots() map[string]string {
	cfg := s.cfgSvc.Get()
	runtime := cfg.OpenRuntime
	if runtime == "" {
		runtime = "llama_server"
	}
	cfgForResolve := cfg
	cfgForResolve.OpenRuntime = runtime
	out := map[string]string{}
	for _, t := range []config.Tier{
		config.TierMostCapable,
		config.TierEveryday,
		config.TierFastLight,
		config.TierFastLightText,
		config.TierVision,
		config.TierEmbedding,
	} {
		if id := effectiveOpenModelFor(cfgForResolve, t); id != "" {
			out[runtime+"."+string(t)] = id
		}
	}
	return out
}

func (s *Server) GetConfig(ctx context.Context, req *proto.GetConfigRequest) (*proto.GetConfigResponse, error) {
	state := "absent"
	if r := s.providerSvc.Router(); r != nil {
		if cp := r.Tiers().Cloud; cp != nil {
			if cp.Name() != "NONE" {
				state = "ok"
			}
		}
	}
	cfg := s.cfgSvc.Get()
	// Cloud fields fall back to the active profile when the legacy top-level
	// slots are empty — profiles are the single source of truth (see
	// activeCloudModel), and the legacy fields are only populated for
	// backwards compat. Without the fallback, GetConfig responds with an
	// empty CloudModel for any config that migrated to profile-only auth,
	// which drops "c:model" from the header.
	cloudModel := cfg.CloudModel
	if cloudModel == "" {
		cloudModel = s.activeCloudModel()
	}
	cloudProvider := cfg.CloudProvider
	cloudBaseURL := cfg.CloudBaseURL
	if p, ok := s.activeProfile(); ok {
		if cloudProvider == "" {
			cloudProvider = p.Flavor
		}
		if cloudBaseURL == "" {
			cloudBaseURL = p.BaseURL
		}
	}
	llamaContextSize := "auto"
	if size := cfg.LlamaServer.ContextSize; size != nil {
		llamaContextSize = strconv.Itoa(*size)
	}
	llamaGPULayers := cfg.LlamaServer.GPULayers
	if llamaGPULayers == "" {
		llamaGPULayers = "auto"
	}
	return &proto.GetConfigResponse{
		LlamaContextSize:          llamaContextSize,
		LlamaGpuLayers:            llamaGPULayers,
		SupportsLlamaSettings:     true,
		EditPermissions:           s.configEditPermissions(),
		OllamaUrl:                 cfg.OllamaURL,
		OpenModel:                 s.openModels.Model(config.TierEveryday),
		EmbeddingModel:            s.openModels.Model(config.TierEmbedding),
		CloudProvider:             cloudProvider,
		CloudModel:                cloudModel,
		CloudBaseUrl:              cloudBaseURL,
		CloudApiKeySet:            cfg.CloudAPIKey != "",
		CloudState:                state,
		Port:                      cfg.Port,
		OpenRuntime:               cfg.OpenRuntime,
		WatchdogEnabled:           cfg.Watchdog.Enabled,
		WatchdogEcho:              cfg.Watchdog.Echo,
		WatchdogMode:              cfg.Watchdog.Mode,
		WatchdogChecks:            strings.Join(cfg.Watchdog.Checks, ","),
		WatchdogEscalateAfter:     strconv.Itoa(cfg.Watchdog.EscalateAfter),
		ElideToolResults:          cfg.Compaction.ElideToolResults,
		LossyToolElision:          cfg.Compaction.LossyToolElision,
		RawRetentionDays:          int32(cfg.Compaction.Retention.RawRetentionDays),
		CompactedRetentionDays:    int32(cfg.Compaction.Retention.CompactedRetentionDays),
		KeepForever:               cfg.Compaction.Retention.KeepForever,
		CompactionEnabled:         cfg.Compaction.Enabled,
		ToolElisionOnly:           cfg.Compaction.ToolElisionOnly,
		ToolLoopMaxIterations:     int32(cfg.ToolLoop.MaxIterations),
		ModelTiers:                s.effectiveOpenTierSlots(),
		AgentShutdownOnLastClient: cfg.Agent.ShutdownOnLastClient,
		MistralrsIsq:              cfg.MistralRS.ISQ,
		MistralrsPagedAttn:        cfg.MistralRS.PagedAttn,
		MistralrsPaMemoryFraction: cfg.MistralRS.PAMemoryFraction,
		MistralrsPaMemoryMb:       mbToString(cfg.MistralRS.PAMemoryMB),
	}, nil
}

// mbToString renders an absolute MB cap for the wire: 0 (unset) becomes "" so
// the client shows a placeholder rather than a literal "0".
func mbToString(mb int) string {
	if mb <= 0 {
		return ""
	}
	return strconv.Itoa(mb)
}

// ListModels implements proto.AgentServer — returns available models from the active local runtime.
func (s *Server) ListModels(ctx context.Context, req *proto.ListModelsRequest) (*proto.ListModelsResponse, error) {
	if s.providerSvc.Registry() == nil {
		return nil, fmt.Errorf("registry not configured")
	}
	runtimeName := s.cfgSvc.Get().OpenRuntime
	if runtimeName == "" {
		runtimeName = "ollama"
	}
	eng, err := s.providerSvc.Registry().GetEngine(runtimeName)
	if err != nil {
		return nil, fmt.Errorf("failed to get %s engine: %v", runtimeName, err)
	}

	models, err := eng.ListModels(ctx)
	if err != nil {
		return nil, fmt.Errorf("failed to list models: %w", err)
	}

	protoModels := make([]*proto.ModelInfo, len(models))
	for i, m := range models {
		protoModels[i] = &proto.ModelInfo{
			Name:       m.Name,
			Size:       m.Size,
			ModifiedAt: m.ModifiedAt,
		}
	}

	return &proto.ListModelsResponse{Models: protoModels}, nil
}

// GetRuntimeStatus implements proto.AgentServer — returns the dashboard's
// provider-neutral runtime snapshot.
func (s *Server) GetRuntimeStatus(ctx context.Context, req *proto.GetRuntimeStatusRequest) (*proto.GetRuntimeStatusResponse, error) {
	rm := s.runtimeMgr()
	if rm == nil {
		return &proto.GetRuntimeStatusResponse{}, nil
	}
	status, err := rm.Status(ctx)
	if err != nil {
		return nil, err
	}
	return &proto.GetRuntimeStatusResponse{
		Models:    mapRuntimeModels(status.Models),
		Instances: mapRuntimeInstances(status.Instances),
		Endpoints: mapRuntimeEndpoints(status.Endpoints),
		Logs:      mapRuntimeLogs(status.Logs),
	}, nil
}

// ListRuntimeModels implements proto.AgentServer.
//
// Returns three merged lists: (1) downloaded files on disk, (2) the
// hardcoded llama-server catalog, (3) the online Ollama library catalog
// (if the catalog manager is attached). Online catalog entries are
// deduped against the hardcoded catalog by family name — hardcoded
// wins because it has richer metadata (family, quantization) baked in.
//
// The response also carries catalog_updated_at (RFC3339) so the CLI
// dashboard can render "Catalog updated Nh ago" and color the label
// based on staleness.
func (s *Server) ListRuntimeModels(ctx context.Context, req *proto.ListRuntimeModelsRequest) (*proto.ListRuntimeModelsResponse, error) {
	rm := s.runtimeMgr()
	if rm == nil {
		out := &proto.ListRuntimeModelsResponse{}
		s.appendMistralModels(ctx, req.GetProfileName(), out)
		return out, nil
	}
	models, err := rm.Inventory(ctx)
	if err != nil {
		return nil, err
	}
	resp := &proto.ListRuntimeModelsResponse{Models: mapRuntimeModels(models)}
	// Online catalog: browse every registered source, not one selected by
	// config — sources are categories (a download host, a hosted provider),
	// not alternatives, so browsing one would hide the others.
	// ListRuntimeModels is called on demand — when the models page opens or is
	// refreshed, not on a tick — so a live fetch is acceptable; a failing
	// source drops out of the list rather than failing the whole page.
	// (Source-specific freshness and eager warmed RAM estimates, which were
	// tied to the Ollama cache, return generically once the catalog cache and
	// RAM-estimate generalization land; per-selection GetModelRAMEstimate
	// still works meanwhile.)
	if reg := s.catalogRegistry; reg != nil {
		// Dedupe against inventory (hardcoded catalog OR downloaded on disk
		// keeps its richer entry), then across sources: the first source to
		// offer an id wins, in the registry's stable name order.
		seen := make(map[string]bool, len(resp.Models))
		for _, m := range resp.Models {
			if m.GetFamily() != "" {
				seen[m.GetFamily()] = true
			}
		}
		opts := catalog.ListOptions{Format: s.activeCatalogFormat()}
		for _, src := range reg.All() {
			online, err := src.List(ctx, opts)
			if err != nil {
				log.Printf("[catalog] source %q list failed: %v (omitted from browse)", src.Name(), err)
				continue
			}
			// Whether a source's models are downloaded or served is a
			// property of the source, so it is asked once per source rather
			// than guessed per model. A source that cannot produce a download
			// plan is one whose models are served.
			_, downloadable := src.(catalog.Downloadable)
			for _, m := range online {
				if seen[m.ID] {
					continue
				}
				seen[m.ID] = true
				resp.Models = append(resp.Models, catalogModelToProto(m, !downloadable))
			}
		}
	}
	s.appendMistralModels(ctx, req.GetProfileName(), resp)
	resp.SystemRamBytes = sysram.Total()
	applyHardwareProbes(resp, sysram.Total(), sysram.Topology())
	// RAM-tiered open recommendations: the wizard autofills its open tier picks
	// from these, so every suggestion is a gate-verified curated model that
	// cannot be incompatible. Keyed the same as SystemRamBytes above so the
	// verdict and the recommendation agree on the machine's memory.
	resp.RecommendedOpenModels = s.recommendedOpenModels(uint64(resp.SystemRamBytes))
	return resp, nil
}

// applyHardwareProbes writes the RAM and memory-topology probe results
// onto a ListRuntimeModels wire response. Pure and seam-testable: the
// production path passes the live sysram probes; tests pass fake probe
// results, so probe-to-wire mapping is exercised without live hardware.
func applyHardwareProbes(resp *proto.ListRuntimeModelsResponse, total int64, topo sysram.MemoryTopology) {
	resp.SystemRamBytes = total
	// Memory topology: how the machine organizes compute memory — unified
	// (system RAM really is the GPU budget), discrete (per-device pools,
	// never summed, never conflated with system RAM) or unknown (failed
	// or unavailable probe; older clients see kind "unknown" and must
	// disclose it rather than guess). Unified reuses the SystemRamBytes
	// probe so the two numbers can never disagree on the same pool.
	switch topo.Kind {
	case sysram.TopologyUnified:
		resp.MemoryTopology = sysram.TopologyUnified
		resp.UnifiedMemoryBytes = topo.UnifiedMemoryBytes
	case sysram.TopologyDiscrete:
		resp.MemoryTopology = sysram.TopologyDiscrete
		for _, g := range topo.GPUs {
			resp.Gpus = append(resp.Gpus, &proto.GPUMemory{Name: g.Name, GpuMemoryBytes: g.MemoryBytes})
		}
	default:
		resp.MemoryTopology = sysram.TopologyUnknown
	}
	// Hardware disclosure: the RAM-band recommendations above are honest
	// only when both probes (RAM + topology) succeeded. Unknown hardware
	// must not receive them as confident support.
	resp.HardwareOk = resp.SystemRamBytes > 0 && resp.MemoryTopology != sysram.TopologyUnknown
}

// Acquisition values for RuntimeModel.acquisition — how a model is obtained.
// This is the distinction a picker must not get wrong: offering a download
// affordance on a served model promises something that cannot happen.
const (
	// acquisitionDownload: bytes are fetched to local disk and run by a local
	// runtime.
	acquisitionDownload = "download"
	// acquisitionServe: the model runs on a provider's hardware and is
	// reached over the network. Nothing to download, priced per token.
	acquisitionServe = "serve"
)

// catalogMetadataToProto converts catalog.Metadata to proto.CatalogMetadata
func catalogMetadataToProto(m catalog.Metadata) *proto.CatalogMetadata {
	out := &proto.CatalogMetadata{
		DisplayName:   m.DisplayName,
		ContextLength: int64(m.ContextLength),
		Aliases:       m.Aliases,
		Deprecated:    m.Deprecated,
		ReplacedBy:    m.ReplacedBy,
	}

	if !m.RetirementAt.IsZero() {
		out.RetirementAt = m.RetirementAt.UTC().Format(time.RFC3339)
	}

	// Convert capabilities
	switch m.Chat {
	case catalog.CapabilitySupported:
		out.Chat = proto.CatalogCapability_SUPPORTED
	case catalog.CapabilityUnsupported:
		out.Chat = proto.CatalogCapability_UNSUPPORTED
	default:
		out.Chat = proto.CatalogCapability_UNKNOWN
	}
	switch m.Tools {
	case catalog.CapabilitySupported:
		out.Tools = proto.CatalogCapability_SUPPORTED
	case catalog.CapabilityUnsupported:
		out.Tools = proto.CatalogCapability_UNSUPPORTED
	default:
		out.Tools = proto.CatalogCapability_UNKNOWN
	}
	switch m.Vision {
	case catalog.CapabilitySupported:
		out.Vision = proto.CatalogCapability_SUPPORTED
	case catalog.CapabilityUnsupported:
		out.Vision = proto.CatalogCapability_UNSUPPORTED
	default:
		out.Vision = proto.CatalogCapability_UNKNOWN
	}
	switch m.Reasoning {
	case catalog.CapabilitySupported:
		out.Reasoning = proto.CatalogCapability_SUPPORTED
	case catalog.CapabilityUnsupported:
		out.Reasoning = proto.CatalogCapability_UNSUPPORTED
	default:
		out.Reasoning = proto.CatalogCapability_UNKNOWN
	}

	// Convert prices (preserve nil/0 distinction)
	if m.PriceIn != nil {
		out.PriceIn = m.PriceIn
	}
	if m.PriceOut != nil {
		out.PriceOut = m.PriceOut
	}

	return out
}

// catalogAccountObservationToProto converts catalog.AccountObservation to proto.CatalogAccountObservation
func catalogAccountObservationToProto(obs catalog.AccountObservation) *proto.CatalogAccountObservation {
	return &proto.CatalogAccountObservation{
		Profile:  obs.Profile,
		BaseUrl:  obs.BaseURL,
		Metadata: catalogMetadataToProto(obs.Metadata),
	}
}

// catalogModelToProto maps a browse result onto the wire. Sparse — the list
// view carries identity plus the attributes a user picks on; the CLI fetches
// variants and sizes on drill-in (Detail). CatalogId carries the
// source-scoped id, and CatalogSource names the source that issued it, so the
// pair round-trips back on download / RAM-estimate.
//
// The runtime/format/download fields are populated only for a downloadable
// model. They used to be hardcoded to llama_server/gguf, which was true while
// every source shipped GGUF files to disk and became false the moment a
// hosted source joined browse: a DeepInfra model has no local format, is not
// run by a local runtime, and has no download to be in a state of. Claiming
// otherwise would render a download affordance on a model that cannot be
// downloaded.
func catalogModelToProto(m catalog.Model, servable bool) *proto.RuntimeModel {
	out := &proto.RuntimeModel{
		DisplayName: m.ID,
		Family:      m.ID,
		CatalogId:   m.ID,
		// CatalogSource travels with CatalogId so the client can echo the
		// qualified ref back on download / RAM-estimate instead of the server
		// having to guess which source issued the id.
		CatalogSource: m.Source,
		SupportsChat:  true,
		SupportsTools: m.SupportsTools,
		Publisher:     m.Publisher,
		Kind:          string(m.Kind),
		Deprecated:    m.Deprecated,
		ReplacedBy:    m.ReplacedBy,
		ContextLength: int64(m.ContextLength),
	}

	// Add catalog metadata if available
	if m.Metadata.Present() {
		out.Metadata = catalogMetadataToProto(m.Metadata)
	}

	// Add account observations if available
	for _, obs := range m.Observations {
		out.AccountObservations = append(out.AccountObservations, catalogAccountObservationToProto(obs))
	}
	if servable {
		// Served by a provider: no local runtime, no on-disk format, no
		// download. Priced per token instead.
		out.Id = m.Source + ":served:" + m.ID
		out.Source = "catalog-served"
		out.Acquisition = acquisitionServe
		out.PriceIn = m.PriceIn
		out.PriceOut = m.PriceOut
		return out
	}
	out.Id = "llama_server:online:" + m.ID
	out.Runtime = "llama_server"
	out.Source = "catalog-online"
	out.Format = "gguf"
	out.DownloadState = localruntime.DownloadNotStarted.String()
	out.Acquisition = acquisitionDownload
	return out
}

// RefreshOnlineCatalog implements proto.AgentServer — forces a fresh
// fetch of the online catalog, bypassing the 24h TTL. Used by the
// CLI dashboard's "R" refresh key.
func (s *Server) RefreshOnlineCatalog(ctx context.Context, req *proto.RefreshOnlineCatalogRequest) (*proto.RefreshOnlineCatalogResponse, error) {
	ctx, work, err := s.beginOrdinaryServiceWork(ctx, "")
	if err != nil {
		return nil, err
	}
	defer work.finish()
	cm := s.providerSvc.CatalogManager()
	if cm == nil {
		return &proto.RefreshOnlineCatalogResponse{Error: "online catalog not configured"}, nil
	}
	if err := cm.Refresh(ctx); err != nil {
		// Refresh failure leaves the previous cache in place — surface
		// the error so the CLI can render it, but keep the timestamp
		// pointing at the most-recent SUCCESSFUL fetch so users can
		// still tell how stale the current view is.
		resp := &proto.RefreshOnlineCatalogResponse{Error: err.Error()}
		if fa := cm.FetchedAt(); !fa.IsZero() {
			resp.CatalogUpdatedAt = fa.UTC().Format(time.RFC3339)
		}
		return resp, nil
	}
	return &proto.RefreshOnlineCatalogResponse{
		CatalogUpdatedAt: cm.FetchedAt().UTC().Format(time.RFC3339),
		ModelCount:       int32(len(cm.Models())),
	}, nil
}

// ListRuntimeEndpoints implements proto.AgentServer.
func (s *Server) ListRuntimeEndpoints(ctx context.Context, req *proto.ListRuntimeEndpointsRequest) (*proto.ListRuntimeEndpointsResponse, error) {
	rm := s.runtimeMgr()
	if rm == nil {
		return &proto.ListRuntimeEndpointsResponse{}, nil
	}
	endpoints, err := rm.Endpoints(ctx)
	if err != nil {
		return nil, err
	}
	return &proto.ListRuntimeEndpointsResponse{Endpoints: mapRuntimeEndpoints(endpoints)}, nil
}

// StartRuntimeModel implements proto.AgentServer.
func (s *Server) StartRuntimeModel(ctx context.Context, req *proto.StartRuntimeModelRequest) (*proto.StartRuntimeModelResponse, error) {
	ctx, work, err := s.beginOrdinaryServiceWork(ctx, "")
	if err != nil {
		return nil, err
	}
	defer work.finish()
	rm := s.runtimeMgr()
	if rm == nil {
		return &proto.StartRuntimeModelResponse{Ok: false, Error: "runtime manager not configured"}, nil
	}
	instance, err := rm.Start(ctx, localruntime.StartRequest{
		Runtime: req.GetRuntime(),
		ModelID: req.GetModelId(),
	})
	if err != nil {
		return &proto.StartRuntimeModelResponse{Ok: false, Error: err.Error()}, nil
	}
	return &proto.StartRuntimeModelResponse{Ok: true, Instance: mapRuntimeInstance(*instance)}, nil
}

// StopRuntimeModel implements proto.AgentServer.
func (s *Server) StopRuntimeModel(ctx context.Context, req *proto.StopRuntimeModelRequest) (*proto.StopRuntimeModelResponse, error) {
	ctx, work, err := s.beginOrdinaryServiceWork(ctx, "")
	if err != nil {
		return nil, err
	}
	defer work.finish()
	rm := s.runtimeMgr()
	if rm == nil {
		return &proto.StopRuntimeModelResponse{Ok: false, Error: "runtime manager not configured"}, nil
	}
	if err := rm.Stop(ctx, localruntime.StopRequest{InstanceID: req.GetInstanceId()}); err != nil {
		return &proto.StopRuntimeModelResponse{Ok: false, Error: err.Error()}, nil
	}
	return &proto.StopRuntimeModelResponse{Ok: true}, nil
}

// RestartRuntime implements proto.AgentServer.
func (s *Server) RestartRuntime(ctx context.Context, req *proto.RestartRuntimeRequest) (*proto.RestartRuntimeResponse, error) {
	ctx, work, err := s.beginOrdinaryServiceWork(ctx, "")
	if err != nil {
		return nil, err
	}
	defer work.finish()
	rm := s.runtimeMgr()
	if rm == nil {
		return &proto.RestartRuntimeResponse{Ok: false, Error: "runtime manager not configured"}, nil
	}
	instance, err := rm.Restart(ctx, localruntime.RestartRequest{
		InstanceID: req.GetInstanceId(),
		Runtime:    req.GetRuntime(),
		ModelID:    req.GetModelId(),
	})
	if err != nil {
		return &proto.RestartRuntimeResponse{Ok: false, Error: err.Error()}, nil
	}
	return &proto.RestartRuntimeResponse{Ok: true, Instance: mapRuntimeInstance(*instance)}, nil
}

// DownloadRuntimeModel implements proto.AgentServer.
func (s *Server) DownloadRuntimeModel(ctx context.Context, req *proto.DownloadRuntimeModelRequest) (*proto.DownloadRuntimeModelResponse, error) {
	ctx, work, err := s.beginOrdinaryServiceWork(ctx, "")
	if err != nil {
		return nil, err
	}
	defer work.finish()
	rm := s.runtimeMgr()
	if rm == nil {
		return &proto.DownloadRuntimeModelResponse{Ok: false, Error: "runtime manager not configured"}, nil
	}
	// Online-catalog download: resolve the (source, id) ref the client echoed
	// back from the browse entry, then enroll a concrete, gate-checked,
	// multi-shard-aware record before the manager runs. A curated or on-disk
	// model carries no catalog_id and falls straight through to the provider
	// lookup in DownloadModel.
	//
	// ResolveDownloadable rejects a servable-only source (a hosted inference
	// provider has no bytes to fetch) rather than failing deeper in the
	// manager, and an unqualified ref from an older client is resolved by
	// probing the registered sources instead of assuming one.
	if id := req.GetCatalogId(); id != "" && s.catalogRegistry != nil {
		ref := catalog.Ref{Source: req.GetCatalogSource(), ID: id}
		dl, got, err := s.catalogRegistry.ResolveDownloadable(ctx, ref)
		if err != nil {
			return &proto.DownloadRuntimeModelResponse{Ok: false, Error: err.Error()}, nil
		}
		rec, err := buildCatalogDownloadRecord(ctx, dl, got.ID, req.GetFile(), req.GetModelId(), req.GetRuntime(), defaultModelDir(s.cfgSvc.Get()))
		if err != nil {
			return &proto.DownloadRuntimeModelResponse{Ok: false, Error: err.Error()}, nil
		}
		// Managers that accept catalog entries (the in-process manager, and
		// the model-host client, which forwards it) implement
		// DownloadEnroller; any other makes this a no-op and DownloadModel
		// fails cleanly with "not found".
		if enroller, ok := rm.(localruntime.DownloadEnroller); ok {
			enroller.EnrollDownload(rec)
		}
	}
	model, err := rm.DownloadModel(ctx, localruntime.DownloadRequest{
		Runtime: req.GetRuntime(),
		ModelID: req.GetModelId(),
	})
	if err != nil {
		return &proto.DownloadRuntimeModelResponse{Ok: false, Error: err.Error()}, nil
	}
	return &proto.DownloadRuntimeModelResponse{Ok: true, Model: mapRuntimeModel(*model)}, nil
}

// buildCatalogDownloadRecord turns an online-catalog id into an enrollable
// download record via the active backend: fetch Detail (for the arch gate),
// refuse an architecture llama.cpp can't load, pick the requested quant file
// (or the default quant when the request names none), resolve
// its URL(s), and place the file(s) under modelDir. Multi-shard aware —
// DownloadURLs may hold several shard URLs (the manager fetches them all).
// activeCatalogFormat returns the model format the active open runtime browses
// — its primary declared CatalogFormat — for the catalog List query. Empty
// falls back to the backend default (gguf). Selecting by the active runtime is
// what makes browse surface safetensors when mistral.rs is active and GGUF
// when llama-server is, with no user-facing format switch.
// activeRuntimeInstance returns the running (or starting) instance for the
// given runtime, if one exists. Used to locate the sidecar to bounce when a
// launch-flag config change needs to take effect. A stopped instance is
// ignored — option (a) is to not restart what isn't running.
func activeRuntimeInstance(ctx context.Context, rm localruntime.Manager, runtime string) (localruntime.InstanceRecord, bool) {
	instances, err := rm.Instances(ctx)
	if err != nil {
		return localruntime.InstanceRecord{}, false
	}
	for _, inst := range instances {
		if !strings.EqualFold(inst.Runtime, runtime) {
			continue
		}
		if inst.State == localruntime.InstanceStopped {
			continue
		}
		return inst, true
	}
	return localruntime.InstanceRecord{}, false
}

// ResolveOpenModel returns the EFFECTIVE open model id for a tier on the active
// runtime (override-else-catalog-default). It delegates to the single resolver
// (internal/openmodels) so there is exactly one implementation of the merge.
func (s *Server) ResolveOpenModel(t config.Tier) string {
	return s.openModels.Model(t)
}

// recommendedOpenModels is the active-runtime convenience wrapper (over the
// shared catalogdefaults.ForRuntime) retained for the RAM-status RPC caller.
func (s *Server) recommendedOpenModels(ram uint64) map[string]string {
	return catalogdefaults.ForRuntime(s.cfgSvc.Get().OpenRuntime, ram)
}

func (s *Server) activeCatalogFormat() string {
	rm := s.runtimeMgr()
	if rm == nil {
		return ""
	}
	runtime := s.cfgSvc.Get().OpenRuntime
	for _, p := range rm.Providers() {
		if strings.EqualFold(p.Name, runtime) && len(p.Capabilities.CatalogFormats) > 0 {
			return p.Capabilities.CatalogFormats[0]
		}
	}
	return ""
}

// runtimeArchSupported reports whether the target runtime's build can load a
// model of this architecture. The compatibility gate is runtime-specific:
// llama-server and mistral.rs compile in different loader sets and use
// different architecture-name spaces (llama.cpp gates on the 1.2.0
// llama-arch.cpp table; mistral.rs on its own model_type registry), so the
// gate is chosen by the download's target runtime rather than hardcoded to
// llama-server.
func runtimeArchSupported(runtime, arch string) bool {
	if strings.EqualFold(runtime, "mistralrs") {
		return mistralrscompat.Supported(arch)
	}
	return llamacompat.Supported(arch)
}

// buildCatalogDownloadRecord takes a catalog.Downloadable, not a Source: only
// a source that yields local files can produce a download record, and taking
// the narrower interface makes handing it a servable-only source a
// compile-time error.
//
// wantFile names a specific quant variant file; empty falls back to the
// default-quant pick.
func buildCatalogDownloadRecord(ctx context.Context, backend catalog.Downloadable, id, wantFile, modelID, runtime, modelDir string) (localruntime.ModelRecord, error) {
	detail, err := backend.Detail(ctx, id)
	if err != nil {
		return localruntime.ModelRecord{}, fmt.Errorf("catalog detail for %q: %w", id, err)
	}
	if !runtimeArchSupported(runtime, detail.Architecture) {
		return localruntime.ModelRecord{}, fmt.Errorf("%s can't run %q: unsupported architecture %q (switch the runtime or pick a compatible model)", runtime, id, detail.Architecture)
	}
	// An explicit file overrides the default-quant pick; it must name a
	// variant the catalog actually offers. Any shard of a sharded quant
	// names the group — ResolveDownload expands it to the whole set.
	file, ok := catalog.Variant{}, false
	if wantFile != "" {
		for _, v := range detail.Variants {
			if v.Name == wantFile {
				file, ok = v, true
				break
			}
		}
		if !ok {
			return localruntime.ModelRecord{}, fmt.Errorf("model %q offers no file %q (pick a variant from its catalog listing)", id, wantFile)
		}
	} else {
		file, ok = pickDefaultQuant(detail.Variants)
		if !ok {
			return localruntime.ModelRecord{}, fmt.Errorf("no downloadable quant files for %q", id)
		}
	}
	plan, err := backend.ResolveDownload(ctx, id, file.Name)
	if err != nil {
		return localruntime.ModelRecord{}, fmt.Errorf("resolve download for %q: %w", id, err)
	}
	if len(plan.URLs) == 0 {
		return localruntime.ModelRecord{}, fmt.Errorf("no download URLs for %q", id)
	}
	rec := localruntime.ModelRecord{
		ID:                 modelID,
		Runtime:            runtime,
		DisplayName:        id,
		Family:             id,
		Path:               filepath.Join(modelDir, localruntime.ModelDirName(id), filepath.Base(plan.PrimaryFile)),
		DownloadURLs:       plan.URLs,
		DownloadTotalBytes: plan.TotalBytes,
		DownloadState:      localruntime.DownloadNotStarted,
		Format:             detail.Format,
		SupportsChat:       true,
		SupportsTools:      detail.SupportsTools,
	}
	if rec.Format == "" {
		rec.Format = "gguf"
	}
	// A directory-loaded format (safetensors/UQFF) points the runtime at the
	// model's directory; Path anchors the download on a file inside it.
	if rec.Format == "safetensors" || rec.Format == "uqff" {
		rec.LoadTarget = filepath.Dir(rec.Path)
	}
	return rec, nil
}

// pickDefaultQuant chooses the file to download when the request names no
// specific quant: prefer a Q4_K_M variant (the quality/size sweet spot), else
// the first file. For a sharded quant this returns the first shard; the
// backend's ResolveDownload expands it to the whole shard group.
func pickDefaultQuant(files []catalog.Variant) (catalog.Variant, bool) {
	if len(files) == 0 {
		return catalog.Variant{}, false
	}
	for _, f := range files {
		if strings.Contains(strings.ToUpper(f.Name), "Q4_K_M") {
			return f, true
		}
	}
	return files[0], true
}

// defaultModelDir resolves the directory downloaded GGUFs land in: the first
// configured llama_server model dir (with a leading ~ expanded), or
// ~/.cercano/models by default.
func defaultModelDir(cfg config.Config) string {
	dir := "~/.cercano/models"
	if len(cfg.LlamaServer.ModelDirs) > 0 && strings.TrimSpace(cfg.LlamaServer.ModelDirs[0]) != "" {
		dir = cfg.LlamaServer.ModelDirs[0]
	}
	if strings.HasPrefix(dir, "~/") {
		if home, herr := os.UserHomeDir(); herr == nil {
			return filepath.Join(home, dir[2:])
		}
	}
	return dir
}

// CancelRuntimeModelDownload implements proto.AgentServer.
func (s *Server) CancelRuntimeModelDownload(ctx context.Context, req *proto.CancelRuntimeModelDownloadRequest) (*proto.CancelRuntimeModelDownloadResponse, error) {
	ctx, work, err := s.beginOrdinaryServiceWork(ctx, "")
	if err != nil {
		return nil, err
	}
	defer work.finish()
	rm := s.runtimeMgr()
	if rm == nil {
		return &proto.CancelRuntimeModelDownloadResponse{Ok: false, Error: "runtime manager not configured"}, nil
	}
	model, err := rm.CancelDownload(ctx, localruntime.DownloadRequest{
		Runtime: req.GetRuntime(),
		ModelID: req.GetModelId(),
	})
	if err != nil {
		return &proto.CancelRuntimeModelDownloadResponse{Ok: false, Error: err.Error()}, nil
	}
	return &proto.CancelRuntimeModelDownloadResponse{Ok: true, Model: mapRuntimeModel(*model)}, nil
}

// DeleteRuntimeModel implements proto.AgentServer.
func (s *Server) DeleteRuntimeModel(ctx context.Context, req *proto.DeleteRuntimeModelRequest) (*proto.DeleteRuntimeModelResponse, error) {
	ctx, work, err := s.beginOrdinaryServiceWork(ctx, "")
	if err != nil {
		return nil, err
	}
	defer work.finish()
	rm := s.runtimeMgr()
	if rm == nil {
		return &proto.DeleteRuntimeModelResponse{Ok: false, Error: "runtime manager not configured"}, nil
	}
	if err := rm.DeleteModel(ctx, localruntime.DeleteModelRequest{
		Runtime: req.GetRuntime(),
		ModelID: req.GetModelId(),
	}); err != nil {
		return &proto.DeleteRuntimeModelResponse{Ok: false, Error: err.Error()}, nil
	}
	return &proto.DeleteRuntimeModelResponse{Ok: true}, nil
}

// StreamRuntimeLogs implements proto.AgentServer. The first version streams the
// current server-side buffer; live follow can build on the same RPC later.
func (s *Server) StreamRuntimeLogs(req *proto.StreamRuntimeLogsRequest, stream proto.Agent_StreamRuntimeLogsServer) error {
	rm := s.runtimeMgr()
	if rm == nil {
		return nil
	}
	logs, err := rm.Logs(stream.Context(), localruntime.LogRequest{
		Tail:   int(req.GetTail()),
		Source: req.GetSource(),
	})
	if err != nil {
		return err
	}
	for _, entry := range logs {
		if err := stream.Send(mapRuntimeLog(entry)); err != nil {
			return err
		}
	}
	return nil
}

// refreshRuntimeEndpoints snapshots the current config via cfgSvc and pushes
// the derived endpoints. UpdateConfig calls applyRuntimeEndpoints directly
// with its already-mutated local snapshot instead.
func (s *Server) refreshRuntimeEndpoints() {
	if s.runtimesSvc != nil {
		s.runtimesSvc.RefreshRuntimeEndpoints()
	}
}

// applyRuntimeEndpoints derives and pushes runtime endpoints from the given
// config snapshot. Lock-free: the caller owns lock discipline.
func (s *Server) applyRuntimeEndpoints(cfg config.Config) {
	if s.runtimesSvc != nil {
		s.runtimesSvc.ApplyRuntimeEndpoints(cfg)
	}
}

func mapRuntimeModels(models []localruntime.ModelRecord) []*proto.RuntimeModel {
	out := make([]*proto.RuntimeModel, 0, len(models))
	for _, model := range models {
		out = append(out, mapRuntimeModel(model))
	}
	return out
}

func mapRuntimeModel(model localruntime.ModelRecord) *proto.RuntimeModel {
	return &proto.RuntimeModel{
		Id:                 model.ID,
		DisplayName:        model.DisplayName,
		Runtime:            model.Runtime,
		Source:             model.Source,
		Path:               model.Path,
		Format:             model.Format,
		Family:             model.Family,
		Quantization:       model.Quantization,
		SizeBytes:          model.SizeBytes,
		ModifiedAt:         formatRuntimeTime(model.ModifiedAt),
		DownloadState:      model.DownloadState.String(),
		DownloadUrl:        model.DownloadURL,
		DownloadedBytes:    model.DownloadedBytes,
		DownloadTotalBytes: model.DownloadTotalBytes,
		DownloadError:      model.DownloadError,
		RuntimeState:       model.RuntimeState.String(),
		SupportsChat:       model.SupportsChat,
		SupportsEmbed:      model.SupportsEmbed,
		SupportsTools:      model.SupportsTools,
		Active:             model.Active,
	}
}

func mapRuntimeInstances(instances []localruntime.InstanceRecord) []*proto.RuntimeInstance {
	out := make([]*proto.RuntimeInstance, 0, len(instances))
	for _, instance := range instances {
		out = append(out, mapRuntimeInstance(instance))
	}
	return out
}

func mapRuntimeInstance(instance localruntime.InstanceRecord) *proto.RuntimeInstance {
	return &proto.RuntimeInstance{
		PlannedContextTokens:   int64(instance.Context.PlannedTokens),
		PlannedContextSource:   instance.Context.PlannedSource,
		ConfirmedContextTokens: int64(instance.Context.ConfirmedTokens),
		ContextConfirmedAt:     formatRuntimeTime(instance.Context.ConfirmedAt),
		Id:                     instance.ID,
		Runtime:                instance.Runtime,
		ModelId:                instance.ModelID,
		State:                  instance.State.String(),
		Pid:                    int32(instance.PID),
		Address:                instance.Address,
		Port:                   int32(instance.Port),
		Endpoint:               instance.Endpoint,
		StartedAt:              formatRuntimeTime(instance.StartedAt),
		ReadyAt:                formatRuntimeTime(instance.ReadyAt),
		RestartCount:           int32(instance.RestartCount),
		LastExitCode:           int32(instance.LastExitCode),
		LastError:              instance.LastError,
		LogPath:                instance.LogPath,
	}
}

func mapRuntimeEndpoints(endpoints []localruntime.EndpointRecord) []*proto.RuntimeEndpoint {
	out := make([]*proto.RuntimeEndpoint, 0, len(endpoints))
	for _, endpoint := range endpoints {
		out = append(out, &proto.RuntimeEndpoint{
			Id:            endpoint.ID,
			Kind:          endpoint.Kind,
			DisplayName:   endpoint.DisplayName,
			BaseUrl:       endpoint.BaseURL,
			Scope:         endpoint.Scope,
			State:         endpoint.State,
			ActiveRoles:   append([]string(nil), endpoint.ActiveRoles...),
			Models:        append([]string(nil), endpoint.Models...),
			LastCheckedAt: formatRuntimeTime(endpoint.LastCheckedAt),
			LatencyMs:     endpoint.LatencyMS,
			LastError:     endpoint.LastError,
			AuthState:     endpoint.AuthState,
		})
	}
	return out
}

func mapRuntimeLogs(logs []localruntime.LogEntry) []*proto.RuntimeLogEntry {
	out := make([]*proto.RuntimeLogEntry, 0, len(logs))
	for _, entry := range logs {
		out = append(out, mapRuntimeLog(entry))
	}
	return out
}

func mapRuntimeLog(entry localruntime.LogEntry) *proto.RuntimeLogEntry {
	return &proto.RuntimeLogEntry{
		Timestamp: formatRuntimeTime(entry.Timestamp),
		Source:    entry.Source,
		Level:     entry.Level,
		RuntimeId: entry.RuntimeID,
		ModelId:   entry.ModelID,
		Message:   entry.Message,
	}
}

func formatRuntimeTime(t time.Time) string {
	if t.IsZero() {
		return ""
	}
	return t.UTC().Format(time.RFC3339)
}

// ProcessRequest implements proto.AgentServer (Unary).
func (s *Server) ProcessRequest(ctx context.Context, req *proto.ProcessRequestRequest) (reply *proto.ProcessRequestResponse, retErr error) {
	ctx, work, err := s.beginForegroundTurn(ctx, req.GetConversationId())
	if err != nil {
		return nil, err
	}
	defer func() { work.finishResult(retErr) }()
	ctx, release := s.foregroundAgentTurn(ctx, req.GetConversationId(), work)
	defer release()
	if err := s.persistDevMode(ctx, req); err != nil {
		persistsvc.ReportAccountedFailure(ctx, err)
		return nil, err
	}
	ctx = s.accountingContext(ctx, "local_tool", req.GetConversationId())
	fmt.Printf("Received request (Unary): %s\n", req.Input)

	agentReq := s.mapRequest(req)
	response, err := s.agent.ProcessRequest(ctx, agentReq)
	if err != nil {
		fmt.Printf("ProcessRequest error: %v\n", err)
		return nil, fmt.Errorf("agent error: %w", err)
	}

	if err := work.check(); err != nil {
		return nil, err
	}
	fmt.Printf("ProcessRequest completed successfully\n")
	return s.mapResponse(response), nil
}

// StreamProcessRequest implements proto.AgentServer (Streaming).
func (s *Server) StreamProcessRequest(req *proto.ProcessRequestRequest, stream proto.Agent_StreamProcessRequestServer) (retErr error) {
	ctx, work, err := s.beginForegroundTurn(stream.Context(), req.GetConversationId())
	if err != nil {
		return err
	}
	defer func() { work.finishResult(retErr) }()
	stream = &foregroundStream{Agent_StreamProcessRequestServer: stream, ctx: ctx, work: work}
	fmt.Printf("Received request (Stream): %s\n", req.Input)

	if (s.providerSvc.Cloud() != nil || s.providerSvc.Open() != nil) && s.toolSvc.Registry() != nil {
		return s.streamProcessRequestWithToolLoop(req, stream)
	}
	ctx, release := s.foregroundAgentTurn(ctx, req.GetConversationId(), work)
	defer release()
	stream = &foregroundStream{Agent_StreamProcessRequestServer: stream, ctx: ctx, work: work}
	if err := s.persistDevMode(stream.Context(), req); err != nil {
		persistsvc.ReportAccountedFailure(stream.Context(), err)
		return err
	}

	agentReq := s.mapRequest(req)
	// Announce the routed engine so the client can show a live engine badge.
	agentReq.OnRoute = func(model string, isCloud bool) {
		stream.Send(&proto.StreamProcessResponse{
			Payload: &proto.StreamProcessResponse_RouteSelected{
				RouteSelected: &proto.RouteSelected{Model: model, IsCloud: isCloud},
			},
		})
	}

	response, err := s.agent.ProcessRequestStream(stream.Context(), agentReq,
		func(msg string) {
			stream.Send(&proto.StreamProcessResponse{
				Payload: &proto.StreamProcessResponse_Progress{
					Progress: &proto.ProgressUpdate{Message: msg},
				},
			})
		},
		func(token string) {
			stream.Send(&proto.StreamProcessResponse{
				Payload: &proto.StreamProcessResponse_TokenDelta{
					TokenDelta: &proto.TokenDelta{Content: token},
				},
			})
		},
	)

	if err != nil {
		return fmt.Errorf("agent error: %w", err)
	}

	// Send final response
	return stream.Send(&proto.StreamProcessResponse{
		Payload: &proto.StreamProcessResponse_FinalResponse{
			FinalResponse: s.mapResponse(response),
		},
	})
}

// loopEnv is the environment grounding rendered into the tool-loop system
// prompt's <env> block.
type loopEnv struct {
	WorkDir   string
	Platform  string
	Date      string
	GitRepo   bool
	GitBranch string
}

// buildToolLoopSystem assembles the tool-loop system prompt: an <env> block
// (cwd, platform, date, git), a <directory> snapshot of the cwd's immediate
// children, and the project's .cercano/context.md when present. The cwd + the
// snapshot are what stop the cloud model from hunting the filesystem to locate
// the project before it can do any real work.
func buildToolLoopSystem(env loopEnv, steering, dirSnapshot, projectContext string) string {
	var b strings.Builder
	b.WriteString("You are Cercano, an agentic coding assistant available in the desktop app and terminal.\n\n")
	b.WriteString("A note on tool naming: depending on your cloud route, some tools in your schema may appear under a host prefix like `mcp__oc__Read` instead of plain `Read`. That prefix is a wire-level routing artifact from the provider (e.g. an OpenCode/Meridian adapter) — it does not mean you are running inside a different host. You are Cercano either way. Call tools using whatever name is in your schema. But when you pass tool names as data — for example, in the `tools` argument of `dispatch` or `workflow` — always use the plain registered names (Read, Write, Edit, RunCommand, Glob, Grep, LS, git_info, git_status, etc.) without any host prefix.\n\n")
	b.WriteString("Never end your turn on a promise. Your turn ends the moment you send a reply with no tool calls — anything you say you are \"about to\" do (\"let me check…\", \"running it now…\") will never happen unless you do it in this same turn, with tool calls, before replying. Either do the work now, or state plainly that you are not doing it and why. Never claim you checked, ran, or verified something unless a tool call in this turn actually did it.\n\n")
	if strings.TrimSpace(steering) != "" {
		b.WriteString(steering)
		b.WriteString("\n\n")
	}
	b.WriteString("<env>\n")
	if env.WorkDir != "" {
		fmt.Fprintf(&b, "Working directory: %s\n", env.WorkDir)
	}
	if env.Platform != "" {
		fmt.Fprintf(&b, "Platform: %s\n", env.Platform)
	}
	if env.Date != "" {
		fmt.Fprintf(&b, "Today's date: %s\n", env.Date)
	}
	if env.GitRepo {
		if env.GitBranch != "" {
			fmt.Fprintf(&b, "Is a git repository: yes (branch %s)\n", env.GitBranch)
		} else {
			b.WriteString("Is a git repository: yes\n")
		}
	} else {
		b.WriteString("Is a git repository: no\n")
	}
	b.WriteString("</env>\n\n")
	b.WriteString("Resolve relative file paths against the working directory; don't search the filesystem to locate the project.\n")
	if strings.TrimSpace(dirSnapshot) != "" {
		b.WriteString("\n<directory>\n")
		b.WriteString(strings.TrimRight(dirSnapshot, "\n"))
		b.WriteString("\n</directory>\n")
	}
	if strings.TrimSpace(projectContext) != "" {
		b.WriteString("\n<project-context>\n")
		b.WriteString(strings.TrimRight(projectContext, "\n"))
		b.WriteString("\n</project-context>\n")
	}
	return b.String()
}

// buildSystemPrompt gathers live environment grounding for workDir and renders
// the tool-loop system prompt.
func (s *Server) buildSystemPrompt(workDir string) string {
	env := loopEnv{
		WorkDir:  workDir,
		Platform: runtime.GOOS,
		Date:     time.Now().Format("2006-01-02"),
	}
	if workDir != "" {
		env.GitRepo, env.GitBranch = gitInfo(workDir)
	}
	steering := protocols.SteeringBlock(protocols.ForDomain(protocols.DomainCore))
	projectCtx := ""
	if s.persistSvc != nil {
		projectCtx = s.persistSvc.LoadProjectContext(workDir)
	}
	return buildToolLoopSystem(env, steering, directorySnapshot(workDir, 80), projectCtx)
}

// directorySnapshot lists the immediate children of dir — directories first
// (trailing slash), then files — skipping dot-entries, capped at max with a
// "(N more)" note so the prompt stays bounded.
func directorySnapshot(dir string, max int) string {
	if dir == "" {
		return ""
	}
	entries, err := os.ReadDir(dir)
	if err != nil {
		return ""
	}
	var dirs, files []string
	for _, e := range entries {
		name := e.Name()
		if strings.HasPrefix(name, ".") {
			continue
		}
		if e.IsDir() {
			dirs = append(dirs, name+"/")
		} else {
			files = append(files, name)
		}
	}
	sort.Strings(dirs)
	sort.Strings(files)
	all := append(dirs, files...)
	more := 0
	if len(all) > max {
		more = len(all) - max
		all = all[:max]
	}
	out := strings.Join(all, "\n")
	if more > 0 {
		out += fmt.Sprintf("\n… (%d more)", more)
	}
	return out
}

// gitInfo reports whether dir is inside a git work tree and its current branch.
func gitInfo(dir string) (bool, string) {
	out, err := exec.Command("git", "-C", dir, "rev-parse", "--abbrev-ref", "HEAD").Output()
	if err != nil {
		return false, ""
	}
	return true, strings.TrimSpace(string(out))
}

// AttachConversation implements proto.AgentServer: a second surface subscribes
// (read-only) to a conversation's turn events without starting a new turn.
//
// Turn events are sent in replay order using the caller's cursor, including
// events published after attach. An opted-in observer first receives a scoped
// input-request snapshot, then live changes independent of the turn cursor.
// A slow input-request observer must reconnect for a fresh snapshot rather
// than silently miss a change. Live pending approvals are sent independently
// of historical events; Attach never grants approval or starts a turn.
func (s *Server) AttachConversation(req *proto.AttachConversationRequest, stream proto.Agent_AttachConversationServer) error {
	_, attachment, _, err := s.BeginTerminalStream(stream.Context(), req.GetConversationId(), 0)
	if err != nil {
		return err
	}
	if attachment != nil {
		defer attachment.Detach()
		// A pinned observer is enrolled before the caller can release its session.
		if err := stream.SendHeader(metadata.Pairs("cercano-terminal-attached", "true")); err != nil {
			return err
		}
	}
	var revoked <-chan struct{}
	if attachment != nil {
		revoked = attachment.Revoked()
	}
	convID := req.GetConversationId()
	if convID == "" {
		return grpcstatus.Error(codes.InvalidArgument, "conversation_id is required")
	}

	changes, detach := s.turnBroker.Observe(convID)
	defer detach()
	promptChanges, detachPrompts := s.pendingPrompts.subscribe(convID)
	defer detachPrompts()
	var requests <-chan *proto.InputRequestState
	sendRequestState := func(state *proto.InputRequestState) error {
		return stream.Send(&proto.StreamProcessResponse{Payload: &proto.StreamProcessResponse_InputRequests{InputRequests: state}})
	}
	if req.GetObserveInputRequests() {
		var stop func()
		requests, stop = s.inputRequests.subscribe(convID)
		defer stop()
		// subscribe queues the snapshot under the same lock as registration.
		// Send it before turn replay, even when the caller resumes at a cursor.
		select {
		case <-revoked:
			return grpcstatus.Error(codes.PermissionDenied, "client attachment replaced in another terminal")
		case <-stream.Context().Done():
			return stream.Context().Err()
		default:
		}
		if err := sendRequestState(<-requests); err != nil {
			return err
		}
	}
	epoch, gen, seq := req.GetAfterTurnEpoch(), req.GetAfterTurnGeneration(), req.GetAfterEventSequence()
	for {
		for {
			page := s.turnBroker.ReplayPage(convID, epoch, gen, seq)
			if len(page) == 0 {
				break
			}
			for _, ev := range page {
				if s.turnBroker.IsCurrent(convID, ev.TurnGeneration) {
					if err := sendAttachedEvent(stream, ev); err != nil {
						return err
					}
				}
				epoch, gen, seq = ev.TurnEpoch, ev.TurnGeneration, ev.EventSequence
			}
		}
		select {
		case <-revoked:
			return grpcstatus.Error(codes.PermissionDenied, "client attachment replaced in another terminal")
		case <-changes:
		case state, ok := <-requests:
			if !ok {
				return grpcstatus.Error(codes.Unavailable, "input request observer fell behind")
			}
			if err := sendRequestState(state); err != nil {
				return err
			}
		case <-promptChanges:
			for _, prompt := range s.pendingPrompts.snapshot(convID) {
				if prompt.TurnGeneration != 0 && !s.turnBroker.IsCurrent(convID, prompt.TurnGeneration) {
					continue
				}
				if err := stream.Send(&proto.StreamProcessResponse{TurnEpoch: prompt.TurnEpoch, TurnGeneration: prompt.TurnGeneration, BackgroundTurn: prompt.BackgroundTurn, Payload: &proto.StreamProcessResponse_PermissionRequired{PermissionRequired: prompt}}); err != nil {
					return err
				}
			}
		case <-stream.Context().Done():
			return stream.Context().Err()
		}
	}

}

// streamProcessRequestWithToolLoop drives the native tool-calling loop and
// emits per-event stream payloads. Used when a layered LLM provider has been
// wired via SetCloudLLMProvider.
//
// This is the host-side "front door": it handles the per-conversation turn
// fence (BeginTurn), attaches the initiator as the first subscriber on the
// conversation broker, runs the turn in a goroutine that publishes events to
// the broker, and drains those events to the initiator's stream. This is the
// unified model: the initiator is just the first (and, until Task 4, only)
// subscriber — identical to what an attacher will do in Task 4.
//
// Single-surface behavior is byte-identical to the old hostProtoSink path:
// the same events are mapped to the same proto payloads, in the same order,
// by sendRunnerEvent — the only difference is the indirection through the
// broker's channel rather than a direct stream.Send in Emit.
func (s *Server) streamProcessRequestWithToolLoop(req *proto.ProcessRequestRequest, stream proto.Agent_StreamProcessRequestServer) error {
	return s.streamConversationTurn(req, stream, nil)
}

// A host completion turn supplies an already acquired idle-only lease. Human
// requests still use BeginTurn and retain their right to supersede background work.
func (s *Server) streamConversationTurn(req *proto.ProcessRequestRequest, stream proto.Agent_StreamProcessRequestServer, reserved *completionTurnLease) error {
	if stream.Context().Value(foregroundKey{}) == nil && (reserved == nil || reserved.ctx.Value(ownedCompletionKey{}) == nil) {
		if err := s.refuseUnintegratedCoexistenceWork(); err != nil {
			return err
		}
	}
	if err := s.refuseUnboundRun(stream.Context(), req.GetConversationId()); err != nil {
		return err
	}
	// One live turn per conversation. A new turn here supersedes any turn still
	// running on the same conversation (cancels its ctx); this turn's own ctx
	// is canceled if a later turn supersedes IT. turnGen fences persistence so
	// a superseded turn's late writes never interleave into the live history.
	var ctx context.Context
	var turnGen uint64
	var releaseTurn func()
	if reserved != nil {
		ctx, turnGen, releaseTurn = reserved.ctx, reserved.gen, reserved.release
	} else {
		ctx, turnGen, releaseTurn = s.beginTurn(stream.Context(), req.GetConversationId())
	}
	if reserved == nil {
		defer func() {
			releaseTurn()
			if w, _ := ctx.Value(foregroundKey{}).(*foregroundWork); w != nil {
				if !w.failed.Load() {
					_ = s.notifyOwnedTaskChange(context.WithoutCancel(ctx), w.owner, req.GetConversationId())
				}
			} else {
				s.notifyTaskChange(req.GetConversationId())
			}
		}()
	}
	if reserved == nil {
		if err := s.persistDevMode(ctx, req); err != nil {
			persistsvc.ReportAccountedFailure(ctx, err)
			return err
		}
	}

	convID := req.GetConversationId()

	// Attach the initiator as the first subscriber using a LOSSLESS subscription.
	// replay is empty at this point — no events have been published for this turn
	// yet (BeginTurn just reset the buffer). detach closes ch and removes us from
	// the fan-out set.
	//
	// The initiator uses AttachLossless (not Attach) because its stream is the
	// turn's authoritative output: every event must arrive, even if stream.Send
	// is momentarily slow. Passive Task-4 attachers use Attach (drop-on-full).
	// One subscription carries BOTH delivery boundaries: the per-turn barrier
	// fences ordered delivery after each RunTurn, and finishDelivery seals the
	// queue once at request end (never per-turn, so autonomous continuation
	// turns keep the live subscription).
	replay, ch, deliveryBarrier, finishDelivery, detach := s.turnBroker.AttachLosslessWithBarrierAndFinish(convID)
	defer detach()

	// requester gates a W/X permission prompt: blocks until the client responds
	// via an exact prompt decision or a legacy terminal RPC.
	requester := runnersvc.PermissionRequester(func(ctx context.Context, toolUseID, name string, args json.RawMessage, tier llm.Permission, destructive bool) (bool, error) {
		// An explicitly requested new chat is honored only by the new-chat route.
		// Without an offer there is nothing to ask: refuse with the reason.
		wantsNewChat := name == "request_autonomous_execution" && builtins.RequestedExecutionDestination(args) == builtins.DestinationNewChat
		var newChat *newChatPlan
		if wantsNewChat {
			if newChat = s.offerNewChat(ctx, convID, name, args, req.GetWorkDir()); newChat == nil {
				return false, &agent.FollowUpDenial{Message: newChatUnavailableMessage}
			}
		}
		if s.permBroker == nil || !s.permBroker.HasPending() {
			if wantsNewChat {
				return false, &agent.FollowUpDenial{Message: newChatUnavailableMessage}
			}
			return false, nil
		}
		prompt := &proto.PermissionRequired{Disclosure: approvaldisclosure.ForTool(name, args, req.GetWorkDir()), ToolUseId: toolUseID, ToolName: name, ArgsJson: string(args), Tier: string(tier), Destructive: destructive}
		meta := s.turnBroker.TurnMetadata(convID, turnGen)
		prompt.TurnEpoch = meta.TurnEpoch
		prompt.TurnGeneration = meta.TurnGeneration
		prompt.BackgroundTurn = meta.BackgroundTurn
		var forget func()
		defer func() {
			if forget != nil {
				forget()
			}
		}()
		id := fmt.Sprintf("permission-%d-%s", turnGen, conversation.NewID())
		if !wantsNewChat {
			newChat = s.offerNewChat(ctx, convID, name, args, req.GetWorkDir())
		}
		if newChat != nil {
			defer s.newChats.publish(id, newChat)()
		}
		d, err := s.waitPermissionPrompt(ctx, convID, toolUseID, id, func(exact bool, proof []byte) error {
			owner, source := s.inputOwner(ctx, convID)
			if source == "" {
				source = name
			}
			prompt.InputRequestId = id
			removePrompt := s.pendingPrompts.publish(convID, prompt)
			s.inputRequests.openRequest(owner, &proto.InputRequest{Id: id, Source: source, Question: "Allow " + name + "?", Kind: "permission", DecisionConversationId: convID, Permission: prompt})
			forget = func() { removePrompt(); s.inputRequests.close(owner, id, "permission") }
			// Observer snapshots must not advertise the owner-stream capability.
			ownerPrompt := protobuf.Clone(prompt).(*proto.PermissionRequired)
			ownerPrompt.SupportsExactDecision = exact
			ownerPrompt.DecisionProof = proof
			if exact && newChat != nil {
				ownerPrompt.NewChatOffer = newChat.offer
			}
			return stream.Send(&proto.StreamProcessResponse{Payload: &proto.StreamProcessResponse_PermissionRequired{PermissionRequired: ownerPrompt}})
		})
		if err != nil {
			return false, err
		}
		if !d.Allow && d.Message != "" {
			// "Chat about this": a denial carrying a redirect message. Surface it as
			// a FollowUpDenial so the tool loop records the message and continues.
			return false, &agent.FollowUpDenial{Message: d.Message, Handled: d.Handled}
		}
		if wantsNewChat {
			// Only ExecuteInNewChat honors this preference; it answers with a
			// message above. An in-place Allow or a plain decline starts nothing.
			if d.Allow {
				return false, &agent.FollowUpDenial{Message: newChatAllowedInPlaceMessage}
			}
			return false, &agent.FollowUpDenial{Message: newChatDeclinedMessage}
		}
		if d.Allow && d.Persist {
			if tool, ok := s.toolSvc.Registry().Get(name); ok && agenttools.OriginOf(tool) == agenttools.OriginMCP {
				if err := s.permBroker.AddMCPAllow(name); err != nil {
					fmt.Fprintf(os.Stderr, "[mcp] persist always-allow for %s: %v\n", name, err)
				}
			}
		}
		return d.Allow, nil
	})

	// persist is the host-fenced turn persister. The generation fence ensures a
	// superseded turn's late writes cannot land in the live history.
	var persist runnersvc.PersistFunc
	if convID != "" {
		persist = func(m llm.Message) {
			if !s.turnIsCurrent(convID, turnGen) {
				if w, _ := ctx.Value(ownedCompletionKey{}).(*ownedCompletionWake); w != nil {
					w.fail(broker.CauseOwnerResolution)
				}
				return
			}
			s.persistTurn(ctx, convID, m)
		}
	}

	// brokerSink publishes runner events to the turn broker so all subscribers
	// (including this initiator) receive them via Attach channels.
	privateReview := reserved != nil && reserved.review != nil
	if privateReview {
		completion, ok := stream.(*completionTurnStream)
		if !ok {
			return fmt.Errorf("budget review requires internal completion stream")
		}
		completion.privateReview = true
	}
	sink := &brokerSink{privateReview: privateReview, ctx: ctx, server: s, broker: s.turnBroker, conv: convID, gen: turnGen}

	// Restore saved planning mode, or the autonomous profile from the durable
	// ledger, at the start of this request (see session_profile.go): a
	// reconnected or restarted session must not depend on the client calling
	// GetSessionProfile before its first turn for the fence to be in place.
	// Purely a restore — it never launches turns.
	if err := s.restoreSessionProfile(ctx, convID); err != nil {
		return err
	}
	// A recorded report_autonomous_blocker pause is cleared by the user's
	// explicit message: this is the resume signal. The run stayed "running"
	// while paused; clearing the blocker lets the host chain turns again.
	if reserved == nil {
		s.clearAutonomyBlockerAtRequestStart(ctx, convID)
	}
	// The per-turn runnersvc.Request is built inside the loop below (each turn
	// gets the latest session chat route and the request's model_override).

	// Host-managed autonomous continuation state (see autonomy_continuation.go).
	// prevRun/havePrevRun is the ledger snapshot taken before the upcoming turn;
	// noProgress counts consecutive turns that produced neither durable ledger
	// progress nor real tool work; workMonitor (see autonomy_work.go) counts
	// structural work evidence from the runner events drained below.
	prevRun, havePrevRun := s.activeAutonomyRun(ctx, convID)
	noProgress := 0
	workMonitor := newAutonomyWorkMonitor()
	input := req.GetInput()
	var completionBatch []completionNotice
	seenCompletionNotices := make(map[string]bool)
	inputRole := string(llm.RoleUser)
	if reserved != nil {
		inputRole = string(llm.RoleSystem)
	} // human input by default; the gate flips to "system" for host-generated continuations
	images := mapInlineImages(req.GetImages())

	// turnResult carries RunTurn's return values from the goroutine to the
	// main goroutine. Written exactly once before doneCh receives; read after.
	type turnResult struct {
		result runnersvc.Result
		err    error
		worker bool // true if this turn ran in the worker child (post-turn bookkeeping is then host-owned)
	}

	// Send replay events first (guaranteed empty here — BeginTurn just reset
	// the buffer and no Publish has happened yet), before any turn starts, so
	// ordering is guaranteed: replay, then live events.
	for _, ev := range replay {
		if err := sendRunnerEvent(stream, ev); err != nil {
			return err
		}
	}

	// One iteration per model turn. The first uses the user's input; when the
	// autonomy gate allows it (durable run still "running", etc. — decided
	// strictly from structured ledger state in autonomy_continuation.go), later
	// iterations chain host-authored continuation turns on the same
	// conversation, broker turn, and stream. Nothing is launched outside this
	// client-initiated stream: a disconnect or server restart ends the chain.
	for turn := 0; ; turn++ {
		runReq := runnersvc.Request{
			ConversationID: req.GetConversationId(),
			Input:          input,
			InputRole:      inputRole,
			Images:         images,
			WorkDir:        req.GetWorkDir(),
			DebugMode:      req.GetDebugMode(),
			Gen:            turnGen,
			// Explicit per-request model intent. Unmanaged: honored as a plain
			// model override (main semantics). Managed routing validates it
			// against the enterprise policy in the runner — forbidden choices
			// fail the turn with the policy's denial, never a silent fallback.
			ModelOverride: req.GetModelOverride(),
		}
		human := ""
		if inputRole == string(llm.RoleUser) {
			human = input
		}
		runReq.InputRequests, runReq.InputRequestContext = s.turnInputRequests(convID, turnGen, turn, human)
		if reserved != nil {
			runReq.BudgetReview = reserved.review
		}
		images = nil // attachments apply to the user's turn only

		if req.GetSupportsAuthRecovery() {
			runReq.AuthRecovery = s.authenticationRequester(convID, sink)
		}
		runReq.ReportWriteFailure = func(err error) { persistsvc.ReportWriteFailure(ctx, err) }
		doneCh := make(chan turnResult, 1)

		// Run the turn concurrently so the main goroutine can drain the broker
		// channel without blocking RunTurn (which calls sink.Emit synchronously).
		//
		// Panic recovery: a panic inside RunTurn would otherwise crash the whole
		// process (kills every client). We recover it here, log the stack (matching
		// RecoveryStreamInterceptor's style in recovery.go), and write a
		// codes.Internal result to doneCh so the main goroutine can return cleanly.
		// doneCh is written exactly once: either the normal return at the end of the
		// func, or the recover path — never both (the recover fires only when a panic
		// unwinds past the normal write).
		go func() {
			defer func() {
				if r := recover(); r != nil {
					persistsvc.ReportWriteFailure(ctx, fmt.Errorf("runner teardown unknown after panic: %v", r))
					log.Printf("panic recovered in StreamProcessRequest: %v\n%s", r, debug.Stack())
					doneCh <- turnResult{err: grpcstatus.Errorf(codes.Internal, "internal server error")}
				}
			}()
			// Per-turn runner pick. See pickTurnRunner: in-process by default; the
			// worker only when armed AND this turn touches no host-side MCP tool.
			tr := s.pickTurnRunner()
			// Worker turns run in a child process with no local store, so ensure the
			// conversation row on the host here — otherwise the worker's forwarded
			// turn writes hit a missing-parent foreign key and are silently dropped
			// (see docs/bugs/2026-07-09-worker-turn-persistence.md). In-process the
			// runner ensures the row itself. Model only backfills an empty column on
			// first insert (EnsureConversation preserves a non-empty model), so the
			// primary model is a safe value.
			if convID != "" && s.workerRunner != nil && tr == s.workerRunner &&
				s.agent != nil && s.agent.PersistentStore() != nil {
				model := ""
				if s.providerSvc != nil {
					model = s.providerSvc.PrimaryModel()
				}
				if err := conversation.ForegroundEnsure(ctx, s.agent.PersistentStore(), convID, runReq.WorkDir, model); err != nil {
					persistsvc.ReportAccountedFailure(ctx, err)
					fmt.Fprintf(os.Stderr, "[server] worker EnsureConversation(%s) failed: %v\n", convID, err)
				}
			}
			if store, ok := s.persistSvc.Store().(chatroute.Store); ok {
				var err error
				runReq.ChatRoute, err = store.ChatRoute(ctx, convID)
				if err == nil {
					runReq.ChatRoute, err = s.resolveFollowedTier(runReq.ChatRoute)
				}
				if err != nil {
					doneCh <- turnResult{err: fmt.Errorf("load session model: %w", err)}
					return
				}
			}
			isWorker := s.workerRunner != nil && tr == s.workerRunner
			res, err := tr.RunTurn(ctx, runReq, sink, requester, persist)
			doneCh <- turnResult{result: res, err: err, worker: isWorker}
		}()

		// Drain the initiator's subscriber channel to the stream. Replay events
		// were already sent before the loop. When doneCh fires the turn is
		// complete; drain any remaining buffered events in ch before proceeding
		// to send FinalResponse.
		var tr turnResult
		draining := false
		for !draining {
			select {
			case ev, ok := <-ch:
				if !ok {
					// ch closed by detach (deferred) — should not happen here because
					// detach runs after this loop, but handle defensively.
					tr = <-doneCh // Never release authority before the producer joins.
					draining = true
				} else {
					workMonitor.Observe(ev) // autonomous-continuation work evidence
					if err := sendRunnerEvent(stream, ev); err != nil {
						<-doneCh
						return err
					}
				}
			case tr = <-doneCh:
				draining = true
			}
		}

		// Turn completion precedes asynchronous broker forwarding. Fence the
		// ordered queue and keep receiving until every earlier event has been
		// forwarded. Only then does an empty output channel prove completion.
		delivered := deliveryBarrier()
	deliveryLoop:
		for {
			select {
			case <-stream.Context().Done():
				return stream.Context().Err()
			case <-delivered:
				break deliveryLoop
			case ev, ok := <-ch:
				if !ok {
					return fmt.Errorf("initiator subscription closed before delivery barrier")
				}
				workMonitor.Observe(ev)
				if err := sendRunnerEvent(stream, ev); err != nil {
					return err
				}
			}
		}

		// Drain any events still buffered in ch after the turn completed. This
		// ensures trailing events (e.g. a final tool-exec-complete published just
		// before RunTurn returned) are not dropped. This is the PER-TURN drain
		// only — the request-end finishDelivery() seal happens further below,
		// once, right before the request's terminal FinalResponse.
	drainLoop:
		for {
			select {
			case ev, ok := <-ch:
				if !ok {
					break drainLoop
				}
				workMonitor.Observe(ev) // autonomous-continuation work evidence
				if err := sendRunnerEvent(stream, ev); err != nil {
					return err
				}
			default:
				break drainLoop
			}
		}

		// The persistence callback can report unsaved output before the runner
		// returns a separate error. Do not let that error hide the safe status.
		if work, _ := ctx.Value(foregroundKey{}).(*foregroundWork); work != nil {
			if err := work.checkUnsavedAssistant(); err != nil {
				return err
			}
		}
		if tr.err != nil {
			if isTurnCancellation(tr.err) {
				return nil
			}
			return tr.err
		}

		// If the runner returned a synthetic provider-selection error FinalText
		// (no real loop ran), wrap it in a FinalResponse and exit.  The runner
		// signals this by
		// returning a non-empty FinalText with no Model set. This is a request
		// end: seal the lossless subscription and deliver its entire remaining
		// queue BEFORE the terminal FinalResponse — an empty channel does not
		// mean the broker's forwarding queue is empty (enterprise finish seal;
		// harmless when nothing is queued).
		if tr.result.Model == "" {
			finishDelivery()
			for ev := range ch {
				workMonitor.Observe(ev)
				if err := sendRunnerEvent(stream, ev); err != nil {
					return err
				}
			}
			if err := stream.Send(&proto.StreamProcessResponse{
				Payload: &proto.StreamProcessResponse_FinalResponse{
					FinalResponse: &proto.ProcessRequestResponse{Output: tr.result.FinalText},
				},
			}); err != nil {
				return err
			}
			if reserved == nil {
				s.turnBroker.Publish(convID, turnGen, runnersvc.Event{Kind: runnersvc.EventReplyBoundary})
			}
			return nil
		}

		// Post-turn bookkeeping for WORKER turns. In-process, runner.Core does this
		// via c.d.Agent inside RunTurn; the worker child has no Agent and skips it,
		// so the host compensates here. Runs for worker turns only (tr.worker) —
		// in-process already did it, so no double-counting.
		if tr.worker {
			if err := s.workerPostTurn(ctx, convID, tr.result); err != nil {
				return err
			}
		}

		if reserved == nil && ctx.Err() == nil && s.turnIsCurrent(convID, turnGen) {
			s.handleCompletionBatch(ctx, convID, completionBatch)
			completionBatch = nil
		}

		// Turn boundary: after post-turn bookkeeping (so raw-token accounting is
		// current) and before the final response, offer a session rollover if the
		// conversation has grown long enough and the offer is armed. Non-blocking —
		// we emit the offer and continue; the user replies later via the
		// Accept/DeclineRollover RPCs. Fully off unless configured.
		s.maybeOfferRollover(stream.Context(), convID, stream)

		// ── Autonomous continuation gate ────────────────────────────────────
		// After a normal successful turn, decide from durable structured state
		// (autonomy_continuation.go) whether to chain another turn. Stop
		// conditions: turn error/cancellation (handled above), run no longer
		// "running" (completed/abandoned/review_pending), no active run, turn
		// superseded by a newer user message, stream canceled, or the bounded
		// no-progress safeguard. Progress is durable-first (ledger content),
		// with real tool work (workMonitor, autonomy_work.go) as the fallback
		// signal. Never parse model prose. Evaluated BEFORE the response send
		// so a request-ending turn can seal delivery first (pure evaluation:
		// no durable side effects, no stream sends).
		gate := autonomyGate{}
		// Release the busy lease before trying the private reviewer. A resumed
		// public chain yields at the same boundary as the original request.
		canChain := reserved == nil || reserved.resumeAutonomy
		yieldReview := canChain && (serverTasks{s}).PendingBudgetReviews(convID)
		if canChain && !yieldReview {
			gate = s.evaluateAutonomyContinuation(ctx, convID, turnGen, turn+1, prevRun, havePrevRun, workMonitor, &noProgress)
		}

		if reserved == nil && !yieldReview && ctx.Err() == nil && s.turnIsCurrent(convID, turnGen) {
			notice, batch := s.pendingCompletionBoundary(ctx, convID, seenCompletionNotices)
			if len(batch) > 0 {
				if gate.cont {
					gate.input += "\n\n" + notice
				} else {
					gate.input = notice
					gate.cont = true
				}
				completionBatch = batch
				for _, notice := range batch {
					seenCompletionNotices[notice.TaskID] = true
				}
			}
		}

		if !gate.cont {
			// Request end. Seal the lossless subscription (enterprise finish
			// semantics) and deliver its ENTIRE remaining queue before the
			// terminal FinalResponse: an empty channel does not mean the
			// broker's forwarding queue is empty, so no event can be lost
			// between the last turn and the client's completion. finish is
			// called exactly once at request end — never per-turn — so
			// subsequent autonomous turns keep the live subscription (their
			// ordered delivery is fenced by the per-turn barrier above).
			finishDelivery()
			for ev := range ch {
				workMonitor.Observe(ev)
				if err := sendRunnerEvent(stream, ev); err != nil {
					return err
				}
			}
		}

		// Send the final response. Every turn — including each intermediate
		// turn of an autonomous chain — terminates its output with a
		// FinalResponse on this stream, preserving main's semantics.
		if err := stream.Send(&proto.StreamProcessResponse{
			Payload: &proto.StreamProcessResponse_FinalResponse{
				FinalResponse: &proto.ProcessRequestResponse{
					Output: strings.ToValidUTF8(tr.result.FinalText, "�"),
					RoutingMetadata: &proto.RoutingMetadata{
						ModelName: tr.result.Model,
					},
					// Carry token counts so the CLI's "last turn" footer isn't stuck at 0.
					InputTokens:  int32(tr.result.InputTokens),
					OutputTokens: int32(tr.result.OutputTokens),
				},
			},
		}); err != nil {
			return err
		}

		if reserved == nil {
			s.turnBroker.Publish(convID, turnGen, runnersvc.Event{Kind: runnersvc.EventReplyBoundary})
		}

		if !gate.cont {
			// Removed generic "autonomous continuation ended — waiting for human input" message.
			// Preserve structured notices (e.g., no-progress safeguard) and explicit blocker handling.
			// Normal completion/abandonment/review_pending no longer emit redundant meta messages.
			if gate.notice != "" {
				// Structured pause notice (e.g. the no-progress safeguard): a
				// ProgressUpdate event, not prose spliced into the final response.
				if err := stream.Send(&proto.StreamProcessResponse{
					Payload: &proto.StreamProcessResponse_Progress{
						Progress: &proto.ProgressUpdate{Message: gate.notice},
					},
				}); err != nil {
					return err
				}
			}
			return nil
		}
		ledgerAdvanced := autonomyLedgerContentChanged(prevRun, havePrevRun, gate.run)
		if workMonitor.HasWork() {
			if req.GetDebugMode() && !ledgerAdvanced && turn >= 1 {
				// The ledger stayed quiet but the turn did real tool work —
				// surface that the no-progress bound was reset by work.
				if err := stream.Send(&proto.StreamProcessResponse{
					Payload: &proto.StreamProcessResponse_Progress{
						Progress: &proto.ProgressUpdate{Message: autonomyWorkNotice(), Kind: proto.ProgressKind_PROGRESS_KIND_HOST_ACTIVITY},
					},
				}); err != nil {
					return err
				}
			}
			// Fresh segment: the next turn is measured on its own evidence.
			// Reset also closes the old monitor against late drained events.
			workMonitor = newAutonomyWorkMonitor()
		}
		if gate.run.RunID != "" {
			prevRun, havePrevRun = gate.run, true
		}

		// Announce the host-driven continuation with a structured progress event
		// so clients can display a distinct "continuing autonomously" marker.
		if req.GetDebugMode() {
			if err := stream.Send(&proto.StreamProcessResponse{
				Payload: &proto.StreamProcessResponse_Progress{
					Progress: &proto.ProgressUpdate{Message: continuationAnnouncement(gate, turn+1), Kind: proto.ProgressKind_PROGRESS_KIND_HOST_ACTIVITY},
				},
			}); err != nil {
				return err
			}
		}
		input = gate.input
		inputRole = string(llm.RoleSystem) // host-generated continuation, not a human turn
	} // end turn loop
}

// workerPostTurn runs the host-owned post-turn bookkeeping that the worker
// child's runner skips (the child has no Agent): context-usage recording (so the
// context meter advances and reactive auto-compaction can trigger), recap +
// compaction scheduling (auto-titles / background compaction), and usage
// telemetry. In-process, runner.Core does all of this inside RunTurn. Uses the
// model + aggregate token counts the worker returned. No-op when there is no
// conversation or no host Agent.
func (s *Server) workerPostTurn(ctx context.Context, convID string, res runnersvc.Result) error {
	if convID == "" || s.agent == nil {
		return nil
	}
	model := ""
	if s.providerSvc != nil {
		model = s.providerSvc.MainModel(res.IsCloud)
	}
	if res.Route != nil {
		model = res.Route.Model
	}
	s.agent.RecordContextUsageForRoute(convID, model, res.InputTokens, res.OutputTokens, res.Route)
	// Preserve the admitted foreground capability for owned background work.
	// Context-aware scheduling retains the legacy behavior on unowned agents.
	if err := s.agent.ScheduleRecapContext(ctx, convID); err != nil {
		return err
	}
	if err := s.agent.ScheduleCompactionContext(ctx, convID); err != nil {
		return err
	}
	// Usage telemetry: one aggregate event for the whole worker turn — the host
	// only has turn totals (the child provider is unwrapped), whereas in-process
	// emits per model call via usage.Wrap. Approximate, but keeps cost/usage
	// stats from silently zeroing out under worker mode.
	provider := ""
	if res.Route != nil {
		provider = res.Route.Provider
	}
	if s.usageSink != nil {
		s.usageSink(usage.Usage{
			Source: "main",
			Model:  model, Provider: provider,
			IsCloud:      res.IsCloud,
			InputTokens:  res.InputTokens,
			OutputTokens: res.OutputTokens,
		})
	}
	return nil
}

// brokerSink implements runner.EventSink by publishing each event to the turn
// broker, fenced by the conversation's current generation. All subscribers
// (including the turn initiator, attached via Attach) receive the event on
// their channels.
type brokerSink struct {
	privateReview bool
	ctx           context.Context
	server        *Server
	broker        *broker.Broker
	conv          string
	gen           uint64
}

func (s *brokerSink) Emit(ev runnersvc.Event) {
	if !s.privateReview {
		s.broker.Publish(s.conv, s.gen, ev)
	}
}

func (s *brokerSink) RecordRequestAccounting(acct runnersvc.RequestAccounting) {
	if s.server == nil {
		return
	}
	s.server.recordRequestAccounting(s.conv, requestAccountingSnapshot{
		MessageTokens:          acct.MessageTokens,
		SystemTokens:           acct.SystemTokens,
		ToolSchemaTokens:       acct.ToolSchemaTokens,
		OutputReserveTokens:    acct.OutputReserveTokens,
		EstimatedRequestTokens: acct.EstimatedRequestTokens,
		ContextWindow:          acct.ContextWindow,
		ContextWindowKnown:     acct.ContextWindowKnown,
	})
	// Also cache it durably. The in-memory map above is per-process, so without
	// this the meter resets to "unknown" on restart and for any conversation
	// loaded without running a turn — the case that showed a context of 0.
	ctx := s.ctx
	if ctx == nil {
		ctx = context.Background()
	}
	s.server.persistTurnContextUsage(ctx, s.conv, acct)
}

// streamResponseSender is the minimal interface required by sendRunnerEvent so
// both proto.Agent_StreamProcessRequestServer and
// proto.Agent_AttachConversationServer (which are both type aliases for
// grpc.ServerStreamingServer[proto.StreamProcessResponse]) can be passed
// without duplicating the mapping switch.
type streamResponseSender interface {
	Send(*proto.StreamProcessResponse) error
}

func isTurnCancellation(err error) bool {
	if err == nil {
		return false
	}
	if errors.Is(err, context.Canceled) || errors.Is(err, context.DeadlineExceeded) {
		return true
	}
	if st, ok := grpcstatus.FromError(err); ok {
		return st.Code() == codes.Canceled || st.Code() == codes.DeadlineExceeded
	}
	msg := strings.ToLower(err.Error())
	return strings.Contains(msg, "context canceled") || strings.Contains(msg, "context deadline exceeded")
}

// sendRunnerEvent maps a runner.Event to the appropriate proto.StreamProcessResponse
// payload and sends it on stream. This is the extracted mapping switch formerly
// inlined in hostProtoSink.Emit. It is a free function so the Task-4
// AttachConversation handler can reuse the same mapping without duplicating it.
//
// FinalResponse is NOT sent here (the handler sends it after RunTurn returns).
// EventWatchdog/escalate is silently dropped — behavior-preserving (old sink
// did the same).
func sendRunnerEvent(stream streamResponseSender, ev runnersvc.Event) error {
	if ev.TurnEpoch != "" {
		stream = identifiedStreamSender{streamResponseSender: stream, event: ev}
	}
	switch ev.Kind {
	case runnersvc.EventAuthentication:
		if ev.Authentication == nil {
			return nil
		}
		a := ev.Authentication
		return stream.Send(&proto.StreamProcessResponse{Payload: &proto.StreamProcessResponse_AuthenticationRequired{AuthenticationRequired: &proto.AuthenticationRequired{ConversationId: a.ConversationID, RequestId: a.RequestID, Provider: a.Challenge.Provider, ProfileName: a.Challenge.Profile, Reason: a.Challenge.Reason, Fallback: a.Challenge.Fallback, RetrySafe: a.Challenge.RetrySafe, Resolved: a.Resolved}}})

	case runnersvc.EventProgress:
		return stream.Send(&proto.StreamProcessResponse{
			Payload: &proto.StreamProcessResponse_Progress{
				Progress: &proto.ProgressUpdate{Message: ev.Text, Kind: proto.ProgressKind(ev.ProgressKind)},
			},
		})

	case runnersvc.EventRouteSelected:
		return stream.Send(&proto.StreamProcessResponse{
			Payload: &proto.StreamProcessResponse_RouteSelected{
				RouteSelected: &proto.RouteSelected{Model: ev.Model, IsCloud: ev.IsCloud},
			},
		})

	case runnersvc.EventToken:
		return stream.Send(&proto.StreamProcessResponse{
			Payload: &proto.StreamProcessResponse_TokenDelta{
				TokenDelta: &proto.TokenDelta{Content: ev.Text},
			},
		})

	case runnersvc.EventToolUseStart:
		return stream.Send(&proto.StreamProcessResponse{
			Payload: &proto.StreamProcessResponse_ToolUseStart{
				ToolUseStart: &proto.ToolUseStart{
					ToolUseId: ev.ToolUseID,
					ToolName:  ev.ToolName,
				},
			},
		})

	case runnersvc.EventToolUseStop:
		return stream.Send(&proto.StreamProcessResponse{
			Payload: &proto.StreamProcessResponse_ToolUseStop{
				ToolUseStop: &proto.ToolUseStop{
					ToolUseId:   ev.ToolUseID,
					ArgsSummary: ev.ArgsSummary,
				},
			},
		})

	case runnersvc.EventToolExecStart:
		return stream.Send(&proto.StreamProcessResponse{
			Payload: &proto.StreamProcessResponse_ToolExecStart{
				ToolExecStart: &proto.ToolExecStart{
					ToolUseId: ev.ToolUseID,
				},
			},
		})

	case runnersvc.EventToolExecComplete:
		return stream.Send(&proto.StreamProcessResponse{
			Payload: &proto.StreamProcessResponse_ToolExecComplete{
				ToolExecComplete: &proto.ToolExecComplete{
					ToolUseId: ev.ToolUseID,
					Summary:   ev.Summary,
					Detail:    ev.Detail,
					StartLine: int32(ev.StartLine),
					IsError:   ev.IsError,
				},
			},
		})

	case runnersvc.EventWatchdog:
		switch ev.WatchdogKind {
		case "challenge", "block":
			return stream.Send(&proto.StreamProcessResponse{
				Payload: &proto.StreamProcessResponse_WatchdogEvent{
					WatchdogEvent: &proto.WatchdogEvent{
						Kind: ev.WatchdogKind, Protocol: ev.Detail, Text: ev.Summary,
					},
				},
			})
		case "echo":
			return stream.Send(&proto.StreamProcessResponse{
				Payload: &proto.StreamProcessResponse_WatchdogEvent{
					WatchdogEvent: &proto.WatchdogEvent{
						Kind: "echo", Text: ev.Summary, Thread: ev.Thread,
					},
				},
			})
		case "escalate":
			// Behavior-preserving: old sink dropped LoopWatchdogEscalate (no send).
		}

	case runnersvc.EventSubAgent:
		return stream.Send(&proto.StreamProcessResponse{
			Payload: &proto.StreamProcessResponse_SubAgentEvent{
				SubAgentEvent: &proto.SubAgentEvent{
					Id:           ev.SubAgentID,
					Title:        ev.SubAgentTitle,
					Kind:         ev.SubAgentKind,
					ParentId:     ev.SubAgentParentID,
					GrantedTools: append([]string(nil), ev.GrantedTools...),
					IgnoredTools: append([]string(nil), ev.IgnoredTools...),
					Text:         ev.Text,
					ToolUseId:    ev.ToolUseID,
					ToolName:     ev.ToolName,
					ArgsSummary:  ev.ArgsSummary,
					Summary:      ev.Summary,
					Detail:       ev.Detail,
					StartLine:    int32(ev.StartLine),
					IsError:      ev.IsError,
				},
			},
		})

	case runnersvc.EventTaskChange:
		return stream.Send(&proto.StreamProcessResponse{
			Payload: &proto.StreamProcessResponse_TaskChange{
				TaskChange: &proto.TaskChange{
					Kind: ev.TaskChangeKind,
					Task: taskSnapshotToProto(ev.TaskSnapshot),
				},
			},
		})

	case runnersvc.EventDone:
		// Not used by the in-process host (result comes back from RunTurn directly).
	}
	return nil
}

// taskSnapshotToProto recursively maps a runner.TaskSnapshot (proto-free) to a
// proto.TaskNode, preserving child order. It is the wire half of the store→
// broker task-change seam.
func taskSnapshotToProto(t runnersvc.TaskSnapshot) *proto.TaskNode {
	node := &proto.TaskNode{
		Id:       t.ID,
		Title:    t.Title,
		Status:   t.Status,
		Notes:    t.Notes,
		ParentId: t.ParentID,
	}
	if len(t.Children) > 0 {
		node.Children = make([]*proto.TaskNode, len(t.Children))
		for i := range t.Children {
			node.Children[i] = taskSnapshotToProto(t.Children[i])
		}
	}
	return node
}

// primaryModel returns the model the context meter measures against: the
// primary serving model of the configured provider set. Delegates to
// providerSvc.PrimaryModel().
func (s *Server) primaryModel() string {
	return s.providerSvc.PrimaryModel()
}

// mainModelFor returns the configured model name for the active tier.
// Delegates to providerSvc.MainModel().
func (s *Server) mainModelFor(isCloud bool) string {
	return s.providerSvc.MainModel(isCloud)
}

// persistTurn is a front-door shim used by the tool loop and tests.
// The canonical implementation lives in hostsvc/persistence.
func (s *Server) persistTurn(ctx context.Context, convID string, m llm.Message) {
	s.persistSvc.PersistTurn(ctx, convID, m)
}

// assembleHistory is a front-door shim for the tool loop and test suite.
// The canonical implementation lives in hostsvc/persistence (no store param).
// The store parameter is accepted but ignored — the service owns the store.
func (s *Server) assembleHistory(ctx context.Context, _ conversation.Store, convID string) []llm.Message {
	return s.persistSvc.AssembleHistory(ctx, convID)
}

// mapInlineImages converts proto images to agent.InlineImage.
func mapInlineImages(in []*proto.InlineImage) []agent.InlineImage {
	if len(in) == 0 {
		return nil
	}
	out := make([]agent.InlineImage, 0, len(in))
	for _, p := range in {
		out = append(out, agent.InlineImage{
			Index:     int(p.GetIndex()),
			Data:      p.GetData(),
			MediaType: p.GetMediaType(),
		})
	}
	return out
}

func (s *Server) mapRequest(req *proto.ProcessRequestRequest) *agent.Request {
	return &agent.Request{
		Input:           req.Input,
		WorkDir:         req.WorkDir,
		FileName:        req.FileName,
		ConversationID:  req.ConversationId,
		DirectOpen:      req.DirectOpen,
		ModelOverride:   req.ModelOverride,
		Coproc:          req.Coproc,
		RoutingTask:     req.GetRoutingTask(),
		DisableThinking: req.GetDisableThinking(),
		Images:          mapInlineImages(req.GetImages()),
	}
}

// SetPermissionMode implements proto.AgentServer.
func (s *Server) SetPermissionMode(ctx context.Context, req *proto.SetPermissionModeRequest) (*proto.SetPermissionModeResponse, error) {
	_, work, err := s.beginSettingsWork(ctx)
	if err != nil {
		return nil, err
	}
	defer work.finish()
	if s.permBroker == nil {
		return &proto.SetPermissionModeResponse{Ok: false, Error: "permission store not configured"}, nil
	}
	m, err := agent.ParseMode(req.GetMode())
	if err != nil {
		return &proto.SetPermissionModeResponse{Ok: false, Error: err.Error()}, nil
	}
	if err := s.permBroker.SetMode(m); err != nil {
		return &proto.SetPermissionModeResponse{Ok: false, Error: err.Error()}, nil
	}
	return &proto.SetPermissionModeResponse{Ok: true}, nil
}

// GetPermissionMode implements proto.AgentServer.
func (s *Server) GetPermissionMode(ctx context.Context, req *proto.GetPermissionModeRequest) (*proto.GetPermissionModeResponse, error) {
	if s.permBroker == nil {
		return &proto.GetPermissionModeResponse{Mode: string(agent.ModePermissive)}, nil
	}
	return &proto.GetPermissionModeResponse{Mode: string(s.permBroker.Mode())}, nil
}

// ExportImage implements proto.AgentServer — returns the raw bytes of an image
// the user attached to a live conversation, looked up by its per-conversation
// attachment ID. It reads directly from the temporary-file-backed vision attachment store
// without touching the placeholder/rewrite or inspect_image paths. A miss
// (unknown ID, or after restart/resume when the store is empty) is reported as
// found=false, not an error, so callers can prompt the user to reattach.
func (s *Server) ExportImage(ctx context.Context, req *proto.ExportImageRequest) (*proto.ExportImageResponse, error) {
	if s.visionStore == nil {
		return &proto.ExportImageResponse{Found: false}, nil
	}
	var att *visionattach.Attachment
	var ok bool
	convID := req.GetConversationId()
	imageID := req.GetImageId()
	if convID == "" {
		var ambiguous bool
		att, _, ok, ambiguous = s.visionStore.LookupAny(imageID)
		if ambiguous {
			return nil, grpcstatus.Error(codes.FailedPrecondition, "image id is ambiguous across live conversations; pass conversation_id")
		}
	} else {
		att, ok = s.visionStore.Lookup(convID, imageID)
	}
	if !ok || att == nil {
		return &proto.ExportImageResponse{Found: false}, nil
	}
	return &proto.ExportImageResponse{
		Found:     true,
		MediaType: att.MediaType,
		Data:      att.Data,
	}, nil
}

// SetSessionProfile implements proto.AgentServer — switches the active
// capability profile (planning fence / future modes). Orthogonal to the
// permission mode; takes effect on the next turn (the runner reads the active
// profile live at turn time).
func (s *Server) SetSessionProfile(ctx context.Context, req *proto.SetSessionProfileRequest) (*proto.SetSessionProfileResponse, error) {
	ctx, work, err := s.beginOrdinaryServiceWork(ctx, req.GetConversationId())
	if err != nil {
		return nil, err
	}
	defer work.finish()
	if s.profileBroker == nil {
		return &proto.SetSessionProfileResponse{Ok: false, Error: "profile broker not configured"}, nil
	}
	if err := s.setSessionProfile(req.GetConversationId(), req.GetName()); err != nil {
		return &proto.SetSessionProfileResponse{Ok: false, Error: err.Error()}, nil
	}
	return &proto.SetSessionProfileResponse{Ok: true}, nil
}

// GetSessionProfile implements proto.AgentServer — reports the active profile
// name and the registered names for the /mode command.
func (s *Server) GetSessionProfile(ctx context.Context, req *proto.GetSessionProfileRequest) (*proto.GetSessionProfileResponse, error) {
	if s.profileBroker == nil {
		return &proto.GetSessionProfileResponse{Active: agent.DefaultProfileName}, nil
	}
	convID := req.GetConversationId()
	// ProfileBroker is in memory, but planning mode and unfinished autonomous
	// runs are saved. Turn start restores them the same way, so a session that
	// never calls GetSessionProfile still runs fenced turns.
	if err := s.restoreSessionProfile(ctx, convID); err != nil {
		return nil, err
	}
	active := s.profileBroker.ActiveName(convID)
	return &proto.GetSessionProfileResponse{
		Active:    active,
		Available: s.profileBroker.Names(),
	}, nil
}

// AllowToolCall implements proto.AgentServer.
func (s *Server) AllowToolCall(ctx context.Context, req *proto.AllowToolCallRequest) (*proto.AllowToolCallResponse, error) {
	ok, err := s.resolvePermission(ctx, req.GetConversationId(), req.GetToolUseId(), agent.Decision{Allow: true, Persist: req.GetPersist()})
	if err != nil {
		return nil, err
	}
	return &proto.AllowToolCallResponse{Ok: ok}, nil
}

// DenyToolCall implements proto.AgentServer.
func (s *Server) DenyToolCall(ctx context.Context, req *proto.DenyToolCallRequest) (*proto.DenyToolCallResponse, error) {
	ok, err := s.resolvePermission(ctx, req.GetConversationId(), req.GetToolUseId(), agent.Decision{Allow: false, Message: req.GetMessage()})
	if err != nil {
		return nil, err
	}
	return &proto.DenyToolCallResponse{Ok: ok}, nil
}

// AcceptRollover implements proto.AgentServer — the client's "yes" to a
// RolloverOffered. Mints a new conversation seeded by the handoff artifact,
// links it to the current one via precursor_id, and returns the new id to
// resume into. offer_id must match the outstanding offer (else stale).
func (s *Server) AcceptRollover(ctx context.Context, req *proto.AcceptRolloverRequest) (*proto.AcceptRolloverResponse, error) {
	ctx, work, err := s.beginOrdinaryServiceWork(ctx, req.GetConversationId())
	if err != nil {
		return nil, err
	}
	defer work.finish()
	if s.rollover == nil {
		return &proto.AcceptRolloverResponse{Ok: false, Error: "rollover not enabled"}, nil
	}
	convID := req.GetConversationId()
	if !s.rollover.NoteAccepted(convID, req.GetOfferId()) {
		return &proto.AcceptRolloverResponse{Ok: false, Error: "stale or unknown offer"}, nil
	}
	store := s.persistSvc.Store()
	if store == nil {
		return &proto.AcceptRolloverResponse{Ok: false, Error: "no store"}, nil
	}
	info, err := store.Get(ctx, convID)
	if err != nil {
		return &proto.AcceptRolloverResponse{Ok: false, Error: fmt.Sprintf("load conversation: %v", err)}, nil
	}
	handoff := s.buildHandoffFor(ctx, convID)
	newID := conversation.NewID()
	create := func(writeCtx context.Context) error {
		err := store.CreateRolledOver(writeCtx, newID, info.ProjectDir, info.Model, convID,
			conversation.Turn{Role: "user", Content: handoff})
		persistsvc.ReportWriteFailure(ctx, err)
		return err
	}
	if s.ordinaryGeneration {
		// Both endpoints require exact capabilities. Keep the source foreground
		// ticket and the destination acquisition ticket live through the atomic
		// insert, then reload only the fully seeded destination.
		var source *conversation.Ownership
		source, err = s.resolvePreparedTaskOwner(ctx, convID)
		if err == nil {
			l := s.coexistence
			l.mu.Lock()
			_, err = l.acquireInitialized(ctx, newID, nil, func(writeCtx context.Context, destination *conversation.Ownership) error {
				return create(conversation.WithOwnership(writeCtx, source, destination))
			})
			l.mu.Unlock()
		}
	} else {
		err = create(ctx)
	}
	if err != nil {
		return &proto.AcceptRolloverResponse{Ok: false, Error: fmt.Sprintf("create rolled-over conversation: %v", err)}, nil
	}
	return &proto.AcceptRolloverResponse{Ok: true, NewConversationId: newID}, nil
}

// DeclineRollover implements proto.AgentServer — the client's "no". Disarms the
// offer until the session grows past the re-arm line (hysteresis). offer_id must
// match the outstanding offer.
func (s *Server) DeclineRollover(ctx context.Context, req *proto.DeclineRolloverRequest) (*proto.DeclineRolloverResponse, error) {
	ctx, work, err := s.beginOrdinaryServiceWork(ctx, req.GetConversationId())
	if err != nil {
		return nil, err
	}
	defer work.finish()
	if s.rollover == nil {
		return &proto.DeclineRolloverResponse{Ok: false}, nil
	}
	// Re-arm relative to the CURRENT raw-token level so growth is measured from
	// the decline point.
	raw := s.rawTokensFor(ctx, req.GetConversationId())
	ok := s.rollover.NoteDeclined(req.GetConversationId(), req.GetOfferId(), raw)
	return &proto.DeclineRolloverResponse{Ok: ok}, nil
}

// maybeOfferRollover emits a RolloverOffered event when the conversation has
// crossed a configured threshold and no offer is currently outstanding. It is a
// no-op when rollover is disabled, when there's no conversation, or when the
// thresholds haven't tripped. Best effort: a send failure is swallowed (the
// offer isn't committed via NoteOffered until the send returns) so a rollover
// hiccup never breaks a turn.
func (s *Server) maybeOfferRollover(ctx context.Context, convID string, stream proto.Agent_StreamProcessRequestServer) {
	if s.rollover == nil || !s.rollover.enabled() || convID == "" {
		return
	}
	raw := s.rawTokensFor(ctx, convID)
	// Reconsolidation count is not yet tracked anywhere in the pipeline; gate on
	// raw tokens alone for now. TODO: thread a real re-consolidation counter from
	// the compactor state once it persists one, then pass it here.
	reconsolidations := 0
	offer, reason := s.rollover.ShouldOffer(convID, raw, reconsolidations)
	if !offer {
		return
	}
	offerID := s.rollover.NoteOffered(convID, raw)
	preview := s.buildHandoffFor(ctx, convID)
	if err := stream.Send(&proto.StreamProcessResponse{
		Payload: &proto.StreamProcessResponse_RolloverOffered{
			RolloverOffered: &proto.RolloverOffered{
				OfferId:          offerID,
				ConversationId:   convID,
				Reason:           reason,
				RawTokens:        raw,
				Reconsolidations: int32(reconsolidations),
				HandoffPreview:   strings.ToValidUTF8(preview, "\uFFFD"),
			},
		},
	}); err != nil {
		// The event didn't reach the client. We already recorded it as
		// outstanding; that's fine — ShouldOffer won't spam re-offers, and the
		// next turn boundary can surface it again once the client reconnects and
		// a fresh offer arms after re-arm growth. Nothing to unwind here.
		return
	}
}

// rawTokensFor returns the current uncompacted token total for a conversation,
// reusing the same accounting GetContextUsage exposes. 0 on any error (the
// caller treats 0 as "below threshold").
func (s *Server) rawTokensFor(ctx context.Context, convID string) int64 {
	if convID == "" {
		return 0
	}
	usage, err := s.persistSvc.GetContextUsage(ctx, &proto.GetContextUsageRequest{ConversationId: convID})
	if err != nil || usage == nil {
		return 0
	}
	return int64(usage.GetRawTokens())
}

// buildHandoffFor assembles the durable handoff string for a conversation: its
// current consolidated summary (if any) plus the verbatim recent tail. Best
// effort — an empty/absent summary just yields the tail, and a store error
// yields an empty string rather than failing the rollover.
func (s *Server) buildHandoffFor(ctx context.Context, convID string) string {
	store := s.persistSvc.Store()
	if store == nil {
		return ""
	}
	var summary compaction.StructuredSummary
	if comp, err := store.GetCompaction(ctx, convID); err == nil && comp.ConsolidatedJSON != "" {
		_ = json.Unmarshal([]byte(comp.ConsolidatedJSON), &summary)
	}
	turns, _ := store.GetTurns(ctx, convID)
	return buildHandoff(summary, turns, s.rollover.verbatimTurns())
}

// GetProviderCapabilities implements proto.AgentServer.
func (s *Server) GetProviderCapabilities(ctx context.Context, req *proto.GetProviderCapabilitiesRequest) (*proto.GetProviderCapabilitiesResponse, error) {
	if s.providerSvc.Cloud() == nil {
		return &proto.GetProviderCapabilitiesResponse{
			SupportsTools:         true,
			SupportsParallelTools: true,
			SupportsCaching:       true,
			// No provider is built, so no model is selected and nothing
			// confirms image support. Claiming vision here would advertise a
			// capability nothing has established.
			SupportsVision:  false,
			MaxToolsPerCall: 0,
		}, nil
	}
	c := s.providerSvc.Cloud().Capabilities()
	return &proto.GetProviderCapabilitiesResponse{
		SupportsTools:         c.SupportsTools,
		SupportsParallelTools: c.SupportsParallelTools,
		SupportsCaching:       c.SupportsCaching,
		SupportsVision:        c.SupportsVision,
		MaxToolsPerCall:       int32(c.MaxToolsPerCall),
	}, nil
}

// MapResponseForTest exposes mapResponse for testing.
func (s *Server) MapResponseForTest(response *agent.Response) *proto.ProcessRequestResponse {
	return s.mapResponse(response)
}

func (s *Server) mapResponse(response *agent.Response) *proto.ProcessRequestResponse {
	// Sanitize output to valid UTF-8 — gRPC requires all string fields
	// to be valid UTF-8 and will fail marshaling otherwise.
	protoRes := &proto.ProcessRequestResponse{
		Output: strings.ToValidUTF8(response.Output, "\uFFFD"),
		Notice: response.Notice,
	}

	if len(response.FileChanges) > 0 {
		protoRes.FileChanges = make([]*proto.FileChange, len(response.FileChanges))
		for i, fc := range response.FileChanges {
			action := proto.FileAction_UPDATE
			switch fc.Action {
			case "CREATE":
				action = proto.FileAction_CREATE
			case "DELETE":
				action = proto.FileAction_DELETE
			}
			protoRes.FileChanges[i] = &proto.FileChange{
				Path:    fc.Path,
				Content: fc.Content,
				Action:  action,
			}
		}
	}

	rm := &proto.RoutingMetadata{
		ModelName:  response.RoutingMetadata.ModelName,
		Confidence: float32(response.RoutingMetadata.Confidence),
		Escalated:  response.RoutingMetadata.Escalated,
		IsCloud:    response.RoutingMetadata.IsCloud,
	}

	if r := s.providerSvc.Registry(); r != nil {
		if eng, err := r.GetEngine("ollama"); err == nil {
			if confEng, ok := eng.(engine.ConfigurableEngine); ok {
				rm.Endpoint = confEng.GetActiveURL()
				rm.IsFallback = confEng.IsUsingFallback()
			}
		}
	}

	protoRes.RoutingMetadata = rm

	protoRes.ValidationErrors = response.ValidationErrors
	protoRes.InputTokens = int32(response.InputTokens)
	protoRes.OutputTokens = int32(response.OutputTokens)

	return protoRes
}

func (s *Server) profileModelEvidence(p config.CloudProfile, model string) modelmetadata.Evidence {
	if model == "" {
		return modelmetadata.Evidence{}
	}
	ctx, cancel := context.WithTimeout(context.Background(), cloudEvidenceTimeout)
	defer cancel()
	return s.modelEvidence().Resolve(ctx, modelevidence.IdentityFor(p, model))
}

func (s *Server) restartRuntimeTool(ctx context.Context, id string) (json.RawMessage, error) {
	ctx, work, err := s.beginOrdinaryServiceWork(ctx, "")
	if err != nil {
		return nil, err
	}
	defer work.finish()
	return runtimecontrol.Restart(ctx, s, id)
}

// Identity is host-owned and shared by request delivery and attachment replay.
type identifiedStreamSender struct {
	streamResponseSender
	event runnersvc.Event
}

func (s identifiedStreamSender) Send(msg *proto.StreamProcessResponse) error {
	msg.PersistedTurnId = s.event.PersistedTurnID
	msg.TurnEpoch = s.event.TurnEpoch
	msg.TurnGeneration = s.event.TurnGeneration
	msg.EventSequence = s.event.EventSequence
	msg.BackgroundTurn = s.event.BackgroundTurn
	return s.streamResponseSender.Send(msg)
}
func sendAttachedEvent(stream streamResponseSender, ev runnersvc.Event) error {
	if ev.Kind != runnersvc.EventDone {
		return sendRunnerEvent(stream, ev)
	}
	return (identifiedStreamSender{streamResponseSender: stream, event: ev}).Send(&proto.StreamProcessResponse{Payload: &proto.StreamProcessResponse_FinalResponse{FinalResponse: &proto.ProcessRequestResponse{Output: ev.Result.FinalText, InputTokens: int32(ev.Result.InputTokens), OutputTokens: int32(ev.Result.OutputTokens), Notice: ev.Result.Notice, RoutingMetadata: &proto.RoutingMetadata{ModelName: ev.Result.Model, IsCloud: ev.Result.IsCloud}}}})
}

// SetCloudProviderBuilder installs an invocation-local transport constructor.
// Call only during composition, before RebuildCloud or request admission.
func (s *Server) SetCloudProviderBuilder(build providers.CloudBuilder) {
	s.providerSvc.SetCloudBuilder(build)
}
