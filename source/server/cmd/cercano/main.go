package main

import (
	"bufio"
	"context"
	"crypto/rand"
	"encoding/json"
	"errors"
	"flag"
	"fmt"
	"io"
	"log"
	"net"
	"net/http"
	"net/url"
	"os"
	"os/exec"
	"os/signal"
	"path/filepath"
	"runtime"
	"strconv"
	"strings"
	"sync"
	"syscall"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/cloudfactory"
	"cercano/source/server/internal/compactiongen"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/crashlog"
	"cercano/source/server/internal/engine"
	llamaengine "cercano/source/server/internal/engine/llamaserver"
	mistralengine "cercano/source/server/internal/engine/mistralrs"
	"cercano/source/server/internal/engine/ollama"
	"cercano/source/server/internal/inference"
	ollamallm "cercano/source/server/internal/llm/ollama"
	"cercano/source/server/internal/localruntime"
	"cercano/source/server/internal/localruntime/catalogdefaults"
	runtimellama "cercano/source/server/internal/localruntime/llamaserver"
	runtimemistralrs "cercano/source/server/internal/localruntime/mistralrs"
	"cercano/source/server/internal/loopcompact"
	mcpserver "cercano/source/server/internal/mcp"
	"cercano/source/server/internal/modelhost"
	"cercano/source/server/internal/modelpolicy"
	"cercano/source/server/internal/openmodels"
	"cercano/source/server/internal/protocols"
	"cercano/source/server/internal/recap"
	"cercano/source/server/internal/retention"
	"cercano/source/server/internal/secrets"
	"cercano/source/server/internal/server"
	"cercano/source/server/internal/skills"
	"cercano/source/server/internal/sysram"
	"cercano/source/server/internal/telemetry"
	"cercano/source/server/internal/toolstack"
	"cercano/source/server/pkg/config"
	"cercano/source/server/pkg/proto"
	"cercano/source/server/pkg/update"

	gomcp "github.com/modelcontextprotocol/go-sdk/mcp"
	"google.golang.org/grpc"
	"google.golang.org/grpc/credentials/insecure"

	"cercano/source/server/internal/worker"
)

// version is set at build time via -ldflags "-X main.version=...".
// Falls back to "dev" for local builds.
var version = "dev"

func init() {
	// Normalize: strip leading "v" so the print format "v%s" doesn't double up.
	version = strings.TrimPrefix(version, "v")
}

// setupDispatchLogFile configures the standard library logger to tee output
// to both stderr and ~/.cercano-dispatch.log with microsecond timestamps,
// so dispatch diagnostics survive Claude Code's startup-only stderr capture.
func setupDispatchLogFile() {
	home, err := os.UserHomeDir()
	if err != nil {
		fmt.Fprintf(os.Stderr, "[diag] could not resolve home dir for log: %v\n", err)
		return
	}
	path := home + "/.cercano-dispatch.log"
	f, err := os.OpenFile(path, os.O_CREATE|os.O_APPEND|os.O_WRONLY, 0644)
	if err != nil {
		fmt.Fprintf(os.Stderr, "[diag] could not open dispatch log %s: %v\n", path, err)
		return
	}
	log.SetOutput(io.MultiWriter(os.Stderr, f))
	log.SetFlags(log.LstdFlags | log.Lmicroseconds)
	log.Printf("diag: dispatch log opened, version=%s pid=%d", version, os.Getpid())
}

func checkOllama(baseURL string) error {
	client := &http.Client{Timeout: 5 * time.Second}
	resp, err := client.Get(baseURL + "/api/tags")
	if err != nil {
		return fmt.Errorf("could not connect to Ollama at %s. Is Ollama running? Download it at https://ollama.com/", baseURL)
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		return fmt.Errorf("Ollama returned unexpected status: %d", resp.StatusCode)
	}
	return nil
}

var conversationStoreOpenRetryDelays = []time.Duration{
	100 * time.Millisecond,
	200 * time.Millisecond,
	400 * time.Millisecond,
	800 * time.Millisecond,
	1600 * time.Millisecond,
}

type conversationStoreOpenFunc func(string) (conversation.Store, error)
type conversationStoreSleepFunc func(time.Duration)

func openAgentConversationStore(path string) (conversation.Store, error) {
	return openConversationStoreWithRetry(path, conversation.Open, time.Sleep, conversationStoreOpenRetryDelays)
}

func openConversationStoreWithRetry(path string, open conversationStoreOpenFunc, sleep conversationStoreSleepFunc, delays []time.Duration) (conversation.Store, error) {
	if open == nil {
		return nil, errors.New("nil conversation store opener")
	}
	if sleep == nil {
		sleep = time.Sleep
	}

	var lastErr error
	attempts := 0
	for {
		attempts++
		store, err := open(path)
		if err == nil {
			return store, nil
		}
		lastErr = err
		if attempts > len(delays) || !isTransientConversationStoreOpenError(err) {
			break
		}
		sleep(delays[attempts-1])
	}

	if attempts == 1 {
		return nil, fmt.Errorf("failed to open conversation store at %s: %w", path, lastErr)
	}
	return nil, fmt.Errorf("failed to open conversation store at %s after %d attempts: %w", path, attempts, lastErr)
}

func isTransientConversationStoreOpenError(err error) bool {
	if err == nil {
		return false
	}
	msg := strings.ToLower(err.Error())
	return strings.Contains(msg, "database is locked") ||
		strings.Contains(msg, "database table is locked") ||
		strings.Contains(msg, "database is busy") ||
		strings.Contains(msg, "sqlite_locked") ||
		strings.Contains(msg, "sqlite_busy")
}

// ollamaStartupWarning probes Ollama and, if unreachable, returns a warning
// for the startup log. Ollama down is never fatal: the configured runtime may
// be llama_server and the primary route may be cloud, neither of which needs
// it. Ollama-backed features (Ollama chat models, embeddings, the model
// catalog) fail at point-of-use instead, matching the lazy SmartRouter and
// the embedded --mcp degraded-mode paths.
func ollamaStartupWarning(check func(string) error, baseURL string) string {
	if err := check(baseURL); err != nil {
		return fmt.Sprintf("[WARN] Ollama unreachable at %s (%v) — continuing; Ollama-backed models and embeddings unavailable until it comes up.", baseURL, err)
	}
	return ""
}

// startGRPCServer initializes all providers and starts the gRPC server.
// Returns the listener address and an explicit shutdown/status handle.
// A startup error may also return a handle: retain it until disposal completes.
// events may be nil (MCP embedded mode opens no log); a nil writer makes
// durable runtime-event recording a no-op rather than a crash.
func startGRPCServer(cfg config.Config, bindAddr string, events *crashlog.Writer) (string, *productionShutdown, error) {
	return startGRPCServerWithCredentials(cfg, bindAddr, events, productionCredentialDefaults())
}

func startGRPCServerWithCredentials(cfg config.Config, bindAddr string, events *crashlog.Writer, credentials productionCredentialDependencies) (string, *productionShutdown, error) {
	admission, err := legacyProductionStartup().admitActivation(context.Background())
	if err != nil {
		return "", nil, err
	}
	return startGRPCServerWithStartup(cfg, bindAddr, events, credentials, admission)
}

// Internal staged entry only: canonical generation startup remains blocked until
// the ordinary producers and integrations carry lifecycle authority. No CLI or
// installed launcher selects this policy.
func startGRPCServerWithStartup(cfg config.Config, bindAddr string, events *crashlog.Writer, credentials productionCredentialDependencies, admission productionStartupAdmission) (string, *productionShutdown, error) {
	return startGRPCServerWithRuntime(cfg, bindAddr, events, credentials, admission, productionRuntimeDefaults())
}

func startGRPCServerWithRuntime(cfg config.Config, bindAddr string, events *crashlog.Writer, credentials productionCredentialDependencies, admission productionStartupAdmission, runtimes productionRuntimeDependencies) (string, *productionShutdown, error) {
	return startGRPCServerWithServices(cfg, bindAddr, events, credentials, admission, runtimes, productionCatalogDefaults(), productionAccountingDefaults())
}

func startGRPCServerWithServices(cfg config.Config, bindAddr string, events *crashlog.Writer, credentials productionCredentialDependencies, admission productionStartupAdmission, runtimes productionRuntimeDependencies, catalogs productionCatalogDependencies, accounting productionAccountingDependencies) (string, *productionShutdown, error) {
	return startGRPCServerWithLifecycle(cfg, bindAddr, events, credentials, admission, runtimes, catalogs, accounting, productionLifecycleDefaults())
}

// developmentHostRestartNotice is the pinned-development-host truth
// restart_agent reports after scheduling its self-bounce: attached CLIs hold
// pinned sessions (they never relaunch a host) and no supervisor daemon
// exists, so the only recovery is restarting the CLI, which re-runs the
// launcher (publish/choose generation, start a fresh host, reattach).
const developmentHostRestartNotice = "the development host will exit and nothing relaunches it automatically — restart the CLI so the launcher starts a fresh host and reattaches the conversation"

func startGRPCServerWithLifecycle(cfg config.Config, bindAddr string, events *crashlog.Writer, credentials productionCredentialDependencies, admission productionStartupAdmission, runtimes productionRuntimeDependencies, catalogs productionCatalogDependencies, accounting productionAccountingDependencies, lifecycle productionLifecycleDependencies) (address string, shutdown *productionShutdown, startupErr error) {
	if err := admission.validateActivation(); err != nil {
		return "", nil, err
	}
	// Capture installed selection before runtime/store activation. Protected
	// generation startup keeps its existing manifest and admission path.
	executionPolicy := productionExecutionPolicy{legacy: true}
	if admission.generation == nil {
		executable, err := os.Executable()
		if err != nil {
			return "", nil, err
		}
		selected, installed, err := worker.SelectInstalledKegPolicy(executable)
		if err != nil {
			return "", nil, err
		}
		if installed {
			executionPolicy = productionExecutionPolicy{installed: &selected}
		}
	}
	if err := runtimes.validate(); err != nil {
		return "", nil, err
	}
	if err := catalogs.validate(); err != nil {
		return "", nil, err
	}
	if accounting.open == nil {
		return "", nil, fmt.Errorf("accounting store opener required")
	}
	var rollback []func() error
	var stopAdmission = func() {}
	var joinCallbacks = func() {}
	started := false
	defer func() {
		if !started {
			cause := startupErr
			pending := newProductionShutdown(stopAdmission, func() error {
				var cleanupErr error
				joinCallbacks()
				for i := len(rollback) - 1; i >= 0; i-- {
					cleanupErr = errors.Join(cleanupErr, rollback[i]())
				}
				return cleanupErr
			})
			if !pending.Shutdown().Complete {
				shutdown = pending
				startupErr = &productionStartupFailure{cause: cause, cleanup: pending}
			}
		}
	}()
	enterpriseHost, err := composeProductionEnterprise(lifecycle.enterprise, enterpriseLegacy)
	if err != nil {
		return "", nil, err
	}
	restorePolicy := modelpolicy.Install(enterpriseHost)
	rollback = append(rollback, func() error {
		enterpriseHost.Close()
		restorePolicy()

		return nil
	})

	if warn := ollamaStartupWarning(runtimes.probe, cfg.OllamaURL); warn != "" {
		fmt.Fprintln(os.Stderr, warn)
	}

	registry := engine.NewEngineRegistry()
	newOllama := lifecycle.newOllama
	if newOllama == nil {
		newOllama = func(url string) productionOllamaEngine { return ollama.NewOllamaEngine(url) }
	}
	ollamaEng := newOllama(cfg.OllamaURL)
	registry.RegisterEngine(ollamaEng)
	registry.RegisterEmbedder(ollamaEng)
	// llamaEng registers below once constructed — see RegisterEmbedder there.

	// Local models live in the shared model host (or in-process as a
	// fallback). The close function runs at shutdown after Server.Shutdown,
	// or here if startup fails.
	connectRuntime := func() (localruntime.Manager, func() error, error) {
		return runtimes.connect(context.Background(), cfg, events)
	}
	if admission.generation != nil && runtimes.generation != nil {
		connectRuntime = func() (localruntime.Manager, func() error, error) {
			return runtimes.generation(context.Background(), cfg, admission.bounded.state, admission.bounded.host)
		}
	} else if admission.generation != nil {
		// A development generation host manages the ambient model host itself
		// through the ordinary remote connector, so it may replace one built
		// from older code. Installed agents keep the adopt-only connector,
		// and restart-after-upgrade still owns replacements.
		connectRuntime = func() (localruntime.Manager, func() error, error) {
			return runtimes.replaceStaleBuild().connect(context.Background(), cfg, events)
		}
	}
	runtimeManager, closeRuntime, err := connectRuntime()
	if err != nil {
		return "", nil, fmt.Errorf("connect runtime manager: %w", err)
	}
	closeRuntime = sync.OnceValue(closeRuntime)
	rollback = append(rollback, func() error {
		return closeRuntime()
	})
	llamaEng := llamaengine.NewEngine(runtimeManager)
	if lifecycle.runtimeHTTPClient != nil {
		llamaEng.Client = lifecycle.runtimeHTTPClient
	}
	registry.RegisterEngine(llamaEng)
	registry.RegisterEmbedder(llamaEng)

	// mistral.rs shares the same runtime manager; it registers as an inference
	// engine only (no embedder — mistral.rs isn't wired for embeddings yet).
	mistralEng := mistralengine.NewEngine(runtimeManager)
	if lifecycle.runtimeHTTPClient != nil {
		mistralEng.Client = lifecycle.runtimeHTTPClient
	}
	registry.RegisterEngine(mistralEng)

	openProviderFor := lifecycle.openProvider
	if openProviderFor == nil {
		openProviderFor = func(c config.Config) inference.Provider {
			if strings.EqualFold(c.OpenRuntime, "llama_server") {
				return llamaengine.NewLLMProvider(llamaEng)
			}
			if strings.EqualFold(c.OpenRuntime, "mistralrs") {
				return mistralengine.NewLLMProvider(mistralEng)
			}
			return ollamallm.NewClient(ollamallm.Config{
				BaseURL: c.OllamaURL,
				Model:   openChatModel(c),
			})
		}
	}
	openProvider := agent.InferenceTurnRunner(openProviderFor(cfg), openTurnModel(cfg))

	// Cloud provider: start with the absent sentinel; RebuildCloud() (called
	// after secrets are wired below) resolves the active profile's key from
	// the OS keychain and installs the real provider.
	cloudProvider := agent.AbsentCloud("pending profile resolution")

	cloudBuilder := lifecycle.cloudBuilder
	if cloudBuilder == nil {
		cloudBuilder = cloudfactory.BuildCloudProvider
	}
	cloudFactory := func(ctx context.Context, provider, model, apiKey, baseURL string) (agent.TurnRunner, error) {
		prof := cloudfactory.LegacyProfile(provider, model, baseURL)
		if err := cloudfactory.ValidateFlavor(prof.Flavor); err != nil {
			return nil, err
		}
		if err := secrets.CheckAllowed(); err != nil {
			return nil, err
		}
		p, err := cloudBuilder(prof, apiKey)
		if err != nil {
			return nil, err
		}
		return agent.InferenceTurnRunner(p, model), nil
	}

	routing := composeProductionRouting(productionRoutingDependencies{
		open: openProvider, cloud: cloudProvider, cloudFactory: cloudFactory,
		embeddingModel: openEmbeddingModel(cfg), embedder: selectEmbedEngine(cfg, ollamaEng, llamaEng),
	})
	coordinator, lazyRouter := routing.coordinator, routing.router

	// Persistent SQLite-backed conversation store for /history and /resume.
	// The public agent must not bind without it: otherwise /resume renders an
	// empty picker while a degraded singleton owns the port.
	persistentStorePath := admission.paths.conversations
	var generationLifecycle *server.Server
	var generationPolicy *worker.SpawnPolicy
	var generationStoreOwner *server.Server
	if admission.generation != nil {
		g := admission.generation
		options := worker.SpawnOptions{GenerationDir: g.options.Generation, ManifestPath: filepath.Join(g.options.Generation, "manifest.json"), HostInstance: g.options.Host, ResourceRoot: g.options.RuntimeRoot}
		if g.options.Installed {
			options.ManifestPath = ""
			options.InstalledExecutable = filepath.Join(g.options.Generation, "bin", "cercano")
		}
		policy, policyErr := worker.NewSpawnPolicy(options)
		if policyErr != nil {
			return "", nil, policyErr
		}
		generationPolicy = &policy
		generationLifecycle, err = server.NewCoexistenceServer(context.Background(), server.CoexistenceOptions{
			StorePath: admission.paths.conversations, Build: admission.bounded.build, Host: admission.bounded.host,
			Contract: conversation.DevelopmentCoexistenceDeclaration(), ControlAuthorize: g.auth.Authorize,
			ControlDial:           developmentPeerDial(g.options.State, g.options.Identity),
			ResolveSource:         developmentSourceResolver(g.options.State, g.options.Identity),
			RecoverySelection:     developmentRecoverySelection(g.options.State, g.options.Identity),
			RecoveryResolveSource: developmentSourceResolver(g.options.State, g.options.Identity),
			RecoveryGuard:         developmentRecoveryGuard(g.options.State, g.options.Identity),
			RecoverySource:        newDevelopmentContainedSource(g.options.State, g.options.Identity),
			Reload:                func(context.Context, conversation.Store, *conversation.Ownership) error { return nil },
			CloseParticipation:    func(context.Context) error { return closeRuntime() },
		})
		if err != nil {
			return "", nil, err
		}
		generationStoreOwner = generationLifecycle
		rollback = append(rollback, func() error { return generationStoreOwner.CloseCoexistenceStore() })
	}
	var borrowed conversation.Store
	if generationLifecycle != nil {
		borrowed = generationLifecycle.GenerationStore()
	}
	persistentStore, err := admission.conversationStore(borrowed, lifecycle.openStore)
	if err != nil {
		return "", nil, fmt.Errorf("%w; refusing to start agent without /history and /resume persistence", err)
	}
	fmt.Fprintf(os.Stderr, "Conversation store: %s\n", persistentStorePath)
	var sweeper *retention.Sweeper
	var cancelSweeper context.CancelFunc
	var sweeperDone <-chan struct{}
	var dataOnce sync.Once
	var dataErr error
	closeData := func() error {
		dataOnce.Do(func() {
			if sweeper != nil {
				sweeper.Fence()
			}
			if cancelSweeper != nil {
				cancelSweeper()
				<-sweeperDone
			}
			if sweeper != nil {
				sweeper.Wait()
			}
			if persistentStore != nil && generationPolicy == nil {
				dataErr = persistentStore.Close()
			}
		})
		return dataErr
	}
	rollback = append(rollback, func() error {
		return closeData()
	})

	// Routing is resolved live after server construction, exactly as for dispatch.
	var compactionCandidates func() inference.Tiers
	producers := composeProductionScheduling(persistentStore, productionSchedulingDependencies{
		loop: loopcompact.WiringDeps{
			BeginWork: enterpriseHost.Begin,
			Cfg:       cfg,
			ChatModel: openChatModel(cfg),
			Candidates: func() inference.Tiers {
				if compactionCandidates == nil {
					return inference.Tiers{}
				}
				return compactionCandidates()
			},
			OpenRuntimeContext: llamaEng.RuntimeContext,
			Log:                func(format string, args ...any) { fmt.Fprintf(os.Stderr, format+"\n", args...) },
		},
	}, ordinarySchedulingOptions())
	recapGen, compGen := producers.recap, producers.compaction
	newLoopCompactor := producers.newLoopCompactor
	var markIncomplete func()
	var producersOnce sync.Once
	var producerErr error
	closeProducers := func() error {
		producersOnce.Do(func() {
			// Independently scheduled producers must stop before accounting drains.
			// This runs in the retained disposer, not the bounded caller. A
			// timeout is not a join and must never release producer dependencies.
			producerCtx := context.Background()
			for name, closeProducer := range map[string]func(context.Context) error{
				"recap": func(ctx context.Context) error {
					if recapGen != nil {
						return recapGen.Close(ctx)
					}
					return nil
				},
				"compaction": func(ctx context.Context) error {
					if compGen != nil {
						return compGen.Close(ctx)
					}
					return nil
				},
			} {
				if err := closeProducer(producerCtx); err != nil {
					producerErr = errors.Join(producerErr, err)
					fmt.Fprintf(os.Stderr, "accounting: %s producer shutdown incomplete: %v\n", name, err)
					if markIncomplete != nil {
						markIncomplete()
					}
				}
			}
		})
		return producerErr
	}
	rollback = append(rollback, func() error {
		return closeProducers()
	})
	if persistentStore != nil {
		sweeper = retention.New(persistentStore, retention.Config{
			RawRetentionDays:       cfg.Compaction.Retention.RawRetentionDays,
			CompactedRetentionDays: cfg.Compaction.Retention.CompactedRetentionDays,
			KeepForever:            cfg.Compaction.Retention.KeepForever,
		}, 12*time.Hour)
		sweepCtx, cancel := context.WithCancel(context.Background())
		cancelSweeper = cancel
		sweeperDone = sweeper.Start(sweepCtx)
	}
	agentProducers := producers
	if generationPolicy != nil {
		agentProducers.recap = nil
		agentProducers.compaction = nil
	}
	orchestrator, ctxLoader, err := composeProductionAgent(routing, persistentStore, cfg, agentProducers)
	if err != nil {
		return "", nil, err
	}

	// Startup orphan-sweep: a hard-killed previous host leaves worker process
	// groups + pidfiles/sockets behind. Reap the ones still alive that identify
	// as cercano workers before we start serving (and before this host spawns
	// any worker of its own). Best-effort — never blocks startup.
	// Generation workers have invocation-local lifecycle ownership. The legacy
	// process-wide orphan scan cannot distinguish a coexisting host's workers.
	if generationPolicy == nil {
		if n := lifecycle.reap(); n > 0 {
			fmt.Fprintf(os.Stderr, "reaped %d orphaned worker(s) from a previous run\n", n)
		}
	}

	lis, err := lifecycle.listen("tcp", bindAddr)
	if err != nil {
		return "", nil, fmt.Errorf("failed to listen on %s: %w", bindAddr, err)
	}

	// 64 MiB comfortably fits multiple 20 MiB images (the per-image client cap).
	const maxGRPCMessageBytes = 64 << 20
	gate := newProductionAdmissionGate()
	srv := server.NewServerWithLogs(orchestrator, lazyRouter, coordinator, cloudFactory, registry, lifecycle.routingLogPath, lifecycle.failureLogPath)
	var generationServerOptions []grpc.ServerOption
	if admission.generation != nil {
		generationServerOptions = append(admission.generation.auth.ServerOptions(), grpc.StatsHandler(srv.TerminalLifetimeStats()))
	}
	s := grpc.NewServer(append(generationServerOptions, append([]grpc.ServerOption{grpc.MaxRecvMsgSize(maxGRPCMessageBytes), grpc.ChainUnaryInterceptor(gate.unary), grpc.ChainStreamInterceptor(gate.stream)}, enterpriseHost.serverOptions()...)...)...)
	stopAdmission = func() {
		gate.close()
		if sweeper != nil {
			sweeper.Fence()
		}
		if cancelSweeper != nil {
			cancelSweeper()
		}
		srv.FenceBackgroundWork()
		if recapGen != nil {
			recapGen.Fence()
		}
		if compGen != nil {
			compGen.Fence()
		}
	}
	srv.SetCloudProviderBuilder(lifecycle.cloudBuilder)
	// restart_agent's result text must tell the truth about who relaunches the
	// agent. A development generation host has pinned sessions (they never
	// relaunch a host) and no supervisor daemon: nothing restarts it until the
	// user runs the launcher again — in practice, by restarting the CLI.
	// Ordinary installs keep the default (CLI reconnect loop auto-launches).
	// Must run before srv.InstallCapabilities() (composeProductionServices
	// below), which freezes the notice into the capability Services.
	if admission.generation != nil {
		srv.SetRestartAgentNotice(developmentHostRestartNotice)
	}
	srv.SetWatchdogDependencies(lifecycle.watchdog)
	rollback = append(rollback, func() error {
		s.Stop()
		return errors.Join(lis.Close(), srv.Shutdown())
	})
	if generationLifecycle != nil {
		if err := srv.AttachGenerationLifecycle(generationLifecycle, func(conversation.Store) (*recap.Generator, *compactiongen.Generator) { return recapGen, compGen }); err != nil {
			return "", nil, err
		}
		generationStoreOwner = srv
		admission.generation.retired = srv.CoexistenceRetired()
		admission.generation.retire = srv.RetireSupersededCoexistence
	}
	enterpriseHost.bindAdmission(srv)
	srv.SetBuildVersion(version)
	compactionCandidates = srv.DispatchCandidates
	srv.SetRuntimeManager(runtimeManager)
	// Generation retirement is governed by retained sessions and work drain,
	// not by the lifetime of SubscribeEvents transports.
	if admission.generation == nil && os.Getenv("CERCANO_AUTOLAUNCHED") == "1" && cfg.Agent.ShutdownOnLastClient {
		idleShutdown := srv.RequestSelfShutdown
		if lifecycle.idleShutdown != nil {
			idleShutdown = lifecycle.idleShutdown
		}
		srv.EnableIdleShutdown(2*time.Second, idleShutdown)
	}

	// Preserve catalog startup before producer/configuration and accounting wiring.
	closeCatalog, err := composeProductionCatalog(srv, admission, catalogs)
	if err != nil {
		return "", nil, err
	}
	rollback = append(rollback, func() error {
		closeCatalog()

		return nil
	})
	if sweeper != nil {
		srv.SetRetentionSweeper(sweeper)
	}
	if compGen != nil && generationPolicy == nil {
		srv.SetCompactionGenerator(compGen)
	}
	if newLoopCompactor != nil {
		srv.SetLoopCompactorFactory(newLoopCompactor)
	}
	// Wire agent-offered session rollover (D). Zero thresholds leave it fully
	// off, so this is safe to call unconditionally.
	srv.SetRolloverConfig(
		cfg.Compaction.RolloverRawTokenThreshold,
		cfg.Compaction.RolloverReconsolidationThreshold,
		cfg.Compaction.RolloverRearmMultiple,
		cfg.Compaction.RolloverVerbatimTurns,
	)
	srv.SetConfigPersistence(admission.paths.config, cfg)

	// Permission store + pending-decisions barrier for the native tool-calling
	// loop. Path mirrors config.yaml: ~/.config/cercano/permissions.yaml.
	permsPath := filepath.Join(filepath.Dir(admission.paths.config), "permissions.yaml")
	permStore, err := agent.LoadPermissionStore(permsPath)
	if err != nil {
		fmt.Fprintf(os.Stderr, "[WARN] Failed to load permission store at %s: %v — defaulting to permissive in-memory store.\n", permsPath, err)
		permStore, _ = agent.LoadPermissionStore(permsPath)
	}
	pending := agent.NewPendingDecisions()
	bindProductionAgent(srv, orchestrator, ctxLoader, permStore, pending)
	// Watch permissions.yaml for out-of-band edits (hand-edits, tools) and push
	// the change to connected clients. Non-fatal: the SetPermissionMode RPC path
	// still broadcasts, and the gate re-reads the file on every decision.
	watchCtx, cancelWatchers := context.WithCancel(context.Background())
	previousStopAdmission := stopAdmission
	stopAdmission = func() { previousStopAdmission(); cancelWatchers() }
	joinCallbacks = func() { cancelWatchers(); srv.BeginShutdown(); srv.WaitForWatchers() }
	rollback = append(rollback, func() error {
		cancelWatchers()
		srv.WaitForWatchers()

		return nil
	})
	if err := srv.StartPermissionWatcher(watchCtx, permsPath); err != nil {
		fmt.Fprintf(os.Stderr, "[WARN] permission file watcher not started (%v) — /strict etc. still push; hand-edits won't.\n", err)
	}
	// Watch config.yaml for out-of-band edits and replay hot-reloadable fields
	// through UpdateConfig. Non-fatal: the /config RPC path still works.
	if err := srv.StartConfigWatcher(watchCtx, admission.paths.config); err != nil {
		fmt.Fprintf(os.Stderr, "[WARN] config file watcher not started (%v) — /config still applies live; hand-edits won't.\n", err)
	}

	// Agent-server telemetry: mirrors the MCP-mode collector setup so provider
	// calls in the native tool-calling loop are recorded. The sink is handed to
	// the server, which wraps the selected provider in resolveMainProvider —
	// keeping the server's stored providers raw so the dispatch engine can wrap
	// them per-dispatch without double-counting.
	// agentCollector is hoisted so the coproc engine sink can reference it below.
	accounting.sender = enterpriseHost
	agentCollector, closeAgentTelemetry, err := composeProductionAccounting(admission, generateSessionID(), accounting)
	if err != nil {
		fmt.Fprintf(os.Stderr, "[WARN] Failed to initialize agent telemetry: %v\n", err)
	} else {
		agentCollector.SetManagedIdentityRequired(enterpriseHost.PolicyManaged)
		srv.SetUsageSink(server.UsageEventSink(agentCollector.Emit))
		srv.SetAccountingCollector(agentCollector)
		if recapGen != nil {
			recapGen.SetAttemptSink(agentCollector.EmitAttempt)
		}
		if compGen != nil {
			compGen.SetAttemptSink(agentCollector.EmitAttempt)
		}
	}

	if agentCollector != nil {
		markIncomplete = func() { agentCollector.MarkAccountingIncomplete("background producer shutdown incomplete") }
	}
	rollback = append(rollback, func() error {
		var cleanupErr error
		cleanupErr = errors.Join(cleanupErr, closeProducers())
		if closeAgentTelemetry != nil {
			cleanupErr = errors.Join(cleanupErr, closeAgentTelemetry())
		}

		return cleanupErr
	})
	// Open OS keychain and attach it so profile RPCs and rebuildCloud can
	// read API keys. Failure is non-fatal: cloud stays absent.
	if store, err := credentials.open(secrets.Options{}); err == nil {
		srv.SetSecrets(store)
	} else {
		fmt.Fprintf(os.Stderr, "[WARN] keychain unavailable (%v) — cloud profiles can't load keys; fallback deferred.\n", err)
	}

	// One-time relocation: if a legacy inline API key is still in the config,
	// ensure it is safely in the keychain and then blank the YAML field so it
	// never persists in plain text.  Two cases are handled:
	//   1. Key not yet in keychain → Set it, then blank+save.
	//   2. Key already in keychain but yaml still set (previous run saved the
	//      keychain entry but failed to blank the yaml) → blank+save only.
	// We NEVER blank the yaml unless the key is confirmed present in the keychain.
	if secrets.CheckAllowed() == nil && cfg.CloudAPIKey != "" && cfg.ActiveCloudProfile != "" {
		if store, err := credentials.open(secrets.Options{}); err == nil {
			keySafe := false
			if _, gerr := store.Get(cfg.ActiveCloudProfile); gerr == nil {
				// Already in keychain.
				keySafe = true
			} else {
				// Not in keychain yet — store it first.
				if serr := store.Set(cfg.ActiveCloudProfile, cfg.CloudAPIKey); serr == nil {
					keySafe = true
				} else {
					fmt.Fprintf(os.Stderr, "[WARN] keychain Set failed (%v) — plaintext key NOT blanked in config\n", serr)
				}
			}
			if keySafe {
				cfg.CloudAPIKey = ""
				if next, sverr := config.SaveSnapshot(cfg, admission.paths.config, cfg.Snapshot()); sverr != nil {
					fmt.Fprintf(os.Stderr, "[WARN] config save failed after key relocation (%v) — plaintext key may persist\n", sverr)
				} else {
					cfg = cfg.WithSnapshot(next)
				}
			}
		}
	}

	// Resolve the active cloud profile and wire both the legacy and native
	// cloud providers. Runs in the background: resolving a keychain-stored key
	// can raise a blocking macOS authorization prompt (e.g. after a rebuild
	// changes the binary's code identity), and that must NOT delay the gRPC
	// server from serving. Otherwise the CLI — which only waits briefly for the
	// agent to become reachable — times out ("signed out") while the prompt is
	// still open. Cloud flips from absent to ready whenever resolution finishes;
	// until then routing degrades to local. providerSvc.Rebuild() is already
	// called concurrently with live turns (runtime profile changes), so
	// backgrounding it here is safe. Errors are logged, not fatal.
	cloudWarnCfg := cfg.Clone()
	cloudRebuildDone := make(chan struct{})
	joinCallbacks = func() { cancelWatchers(); srv.BeginShutdown(); srv.WaitForWatchers(); <-cloudRebuildDone }
	rollback = append(rollback, func() error {
		<-cloudRebuildDone

		return nil
	})
	go func() {
		defer close(cloudRebuildDone)
		if lifecycle.beforeInitialRebuild != nil {
			lifecycle.beforeInitialRebuild()
		}
		if err := srv.RebuildCloud(); err != nil && shouldWarnCloudRebuildFailure(cloudWarnCfg) {
			fmt.Fprintf(os.Stderr, "[WARN] cloud profile resolution failed: %v — cloud routing will degrade to local.\n", err)
		}
	}()

	llamaEng.SetFailureLog(srv.FailureLog())

	// Native tool-loop local provider — follows the configured runtime.
	// Under llama_server/mistralrs the provider resolves/warms instances through
	// the runtime manager per call; otherwise it is the Ollama client. Stored RAW
	// — resolveMainProvider wraps it for usage at hand-off, and the dispatch
	// engine reads it raw and wraps per-dispatch (no double-count). The same
	// factory is installed on the server so an open_runtime change at runtime
	// rebuilds the provider instead of stranding the old lane.
	srv.SetOpenLLMProvider(openProviderFor(cfg))
	srv.SetOpenProviderFactory(openProviderFor)

	// Wire the co-processor dispatch engine. Providers are resolved fresh per
	// dispatch from the server's RAW (unwrapped) providers, so a runtime cloud
	// swap (cloud-profile change → RebuildCloud) is honored and the engine's
	// own per-dispatch usage.Wrap doesn't double-count.
	engineDeps := toolstack.EngineDeps{}
	if agentCollector != nil {
		engineDeps.UsageSink = server.UsageEventSink(agentCollector.Emit)
		engineDeps.AttemptSink = agentCollector.EmitAttempt
	}
	if err := composeProductionServices(srv, orchestrator, ctxLoader, engineDeps, executionPolicy); err != nil {
		return "", nil, err
	}

	// MCP host: load global servers and connect them in the background. Tools
	// register into the same agenttools.Registry as each server lists; a
	// slow/dead server never blocks boot (a call to a not-ready server blocks
	// only that call — see mcphost).
	cfgDir := filepath.Dir(admission.paths.config)
	closeMCP, err := composeProductionMCP(srv, cfgDir, lifecycle.mcp, executionPolicy)
	if err != nil {
		return "", nil, err
	}
	rollback = append(rollback, func() error {
		closeMCP()

		return nil
	})

	// Select worker vs in-process turn execution from the loaded config
	// (default: worker → crash isolation). Runs AFTER config, permissions,
	// and secrets are wired so the worker runner has everything it needs to
	// pre-assemble history, build the ConfigSnapshot, and resolve credentials.
	// The startup-only fixture reaches this path with explicit in_process mode;
	// worker execution requires a separately owned backend fixture.
	installExecution := func() error { return executionPolicy.install(srv) }
	if generationPolicy != nil {
		installExecution = func() error { return srv.ConfigureGenerationWorker(*generationPolicy) }
		if cfg.ExecutionMode == "in_process" {
			// Retain generation ownership and scoped dispatch without forcing a
			// worker over the user's explicit embedded execution selection.
			installExecution = srv.ConfigurePreparedInProcess
		}
	}
	if err := installExecution(); err != nil {
		return "", nil, err
	}
	if err := srv.ConfigureBudgetReviews(); err != nil {
		return "", nil, fmt.Errorf("configure saved delegation.extensions policy: %w; disable delegation.extensions.enabled or use a supported in_process dispatch engine", err)
	}

	if lifecycle.afterWiring != nil {
		lifecycle.afterWiring(srv)
	}
	proto.RegisterAgentServer(s, srv)
	enterpriseHost.register(s)

	serveDone := make(chan struct{})

	cleanup := newProductionShutdown(stopAdmission, func() error {
		var cleanupErr error
		srv.BeginShutdown()
		cancelWatchers()
		srv.WaitForWatchers()
		<-cloudRebuildDone
		defer restorePolicy()
		defer enterpriseHost.Close()
		// Runtime holds are released below, after srv.Shutdown stops the
		// instances and producers that use them.
		// Keep the control transport open through runtime/resource disposal.
		// Ordinary work has already been fenced and is joined below.
		// Drain before teardown: in-flight turns still need the MCP manager
		// and providers, so those stop only after the streams finish. The
		// standing SubscribeEvents streams must end first or GracefulStop
		// waits on attached clients forever.
		srv.BeginShutdown()
		gate.drain()
		srv.JoinBackgroundWork()
		cleanupErr = errors.Join(cleanupErr, closeProducers())
		closeCatalog()
		closeMCP()
		cleanupErr = errors.Join(cleanupErr, srv.Shutdown())
		cleanupErr = errors.Join(cleanupErr, closeData())
		if generationStoreOwner != nil {
			cleanupErr = errors.Join(cleanupErr, generationStoreOwner.CloseCoexistenceStore())
		}
		// Usage producers have stopped; drain before closing the database.
		if closeAgentTelemetry != nil {
			cleanupErr = errors.Join(cleanupErr, closeAgentTelemetry())
		}
		cleanupErr = errors.Join(cleanupErr, closeRuntime())
		// No ordinary callback can use the disposed graph. Status remains
		// policy-checked until transport drainage; loss of transport is unknown,
		// never remote proof that the final authority cleanup completed.
		s.GracefulStop()
		<-serveDone
		return cleanupErr
	})

	srv.SetShutdownControl(cleanup.Control)
	go func() {
		defer close(serveDone)
		if err := s.Serve(lis); err != nil {
			log.Printf("gRPC server error: %v", err)
		}
	}()

	started = true
	return lis.Addr().String(), cleanup, nil
}

// newLocalRuntimeManager builds the in-process runtime manager: endpoints,
// stale-partial and orphan sweeps, provider registration and interrupted
// download resumption. It does not warm any runtime.
func newLocalRuntimeManager(cfg config.Config, events *crashlog.Writer) *localruntime.InMemoryManager {
	manager := localruntime.NewManager(
		localruntime.WithEndpoints(localruntime.EndpointsFromConfig(cfg, openChatModel(cfg), openEmbeddingModel(cfg))),
		// Re-read config from disk on restart so a runtime relaunch picks up
		// edits (e.g. mistralrs.max_seq_len) rather than reusing the config
		// captured at server boot.
		localruntime.WithConfigLoader(func() (config.Config, error) {
			return config.Load(config.DefaultPath())
		}),
	)
	sweepStalePartials(cfg, manager)
	provider := runtimellama.NewProvider(cfg.LlamaServer)
	// Attach the durable event log before the sweep: reaping an orphan at
	// startup is precisely the event worth recording, and a nil writer is
	// a documented no-op.
	provider.SetEventLog(events)
	// Reap llama-servers orphaned by cercano processes that died without
	// cleanup — before the enabled check, because orphans from when the
	// runtime WAS enabled hold GPU memory regardless of current config.
	provider.SweepOrphans(manager)
	manager.RegisterProvider(provider)

	// mistral.rs is the second managed open runtime. Reap its orphans regardless
	// and keep the provider registered even when inactive: runtime switches,
	// readiness probes, and ensure/download-on-switch all resolve against the
	// manager inventory before the new runtime is warm. UI surfaces filter by the
	// active runtime instead of relying on provider registration as a visibility
	// switch.
	mistralProvider := runtimemistralrs.NewProvider(cfg.MistralRS)
	mistralProvider.SweepOrphans(manager)
	manager.RegisterProvider(mistralProvider)
	manager.WriteLog(localruntime.LogEntry{
		Source:  "cercano.runtime.mistralrs",
		Level:   "info",
		Message: "mistral.rs provider registered",
	})
	// Resume any downloads a prior session left interrupted (a .part shard
	// survives on disk) — recovers from a sleep or process kill that outlived
	// the in-memory download job. Background so startup isn't blocked.
	go resumeInterruptedDownloads(cfg, manager, provider)
	return manager
}

// buildRuntimeManager is newLocalRuntimeManager plus warming of the active
// runtime's default model.
func buildRuntimeManager(cfg config.Config, events *crashlog.Writer) localruntime.Manager {
	manager := newLocalRuntimeManager(cfg, events)
	warmActiveRuntime(manager, cfg)
	return manager
}

// warmActiveRuntime warms the active managed runtime's EFFECTIVE chat model
// (override else catalog default), not the legacy per-runtime default_model
// field. Otherwise the runtime can keep serving a stale model while config
// reports a newer effective tier model. Ollama has nothing to warm.
func warmActiveRuntime(manager localruntime.Manager, cfg config.Config) {
	switch {
	case mistralRSEnabled(cfg):
		warmDefaultRuntime(manager, "mistralrs", openTurnModel(cfg))
	case llamaServerEnabled(cfg):
		warmDefaultRuntime(manager, "llama_server", openTurnModel(cfg))
	}
}

// modelHostEnv selects where this agent hosts local models. The value
// "inprocess" keeps the runtime manager inside the agent process (tests and
// an escape hatch); anything else uses the shared model host.
const modelHostEnv = "CERCANO_MODEL_HOST"

// The agent binds its gRPC port only after the runtime manager is ready, and
// the CLI gives an auto-launched agent 8s to answer. Connecting to the model
// host therefore gets a fixed budget, after which the agent falls back to
// in-process models. Variables so tests can shorten them.
var (
	// modelHostEnsureTimeout bounds the wait for a launched host to publish
	// its record (EnsureOptions.Timeout).
	modelHostEnsureTimeout = 3 * time.Second
	// modelHostConnectBudget bounds the whole connect: lock waits, launch,
	// verification, Attach and retries.
	modelHostConnectBudget = 4 * time.Second
)

// connectRuntimeManager returns the runtime manager the agent uses and a
// function that closes it. By default that is a client of the shared model
// host, launched on demand, so several agents share one copy of each local
// model. With CERCANO_MODEL_HOST=inprocess, or when the model host cannot be
// reached or launched, it builds the in-process manager instead so local
// models keep working. Either way the active runtime is warmed.
//
// The close function must run after Server.Shutdown, once nothing in this
// agent uses local models any more: closing ends this client's attachment,
// which releases this agent's holds. Server.Shutdown stops no shared
// instances itself, since other agents may be using them.
func connectRuntimeManager(ctx context.Context, cfg config.Config, events *crashlog.Writer) (localruntime.Manager, func() error, error) {
	return productionRuntimeDefaults().connect(ctx, cfg, events)
}

// newModelHostRemote connects to the shared model host in the default run
// directory, launching this binary as the host when none is running. An older
// live host is left untouched: ordinary startup falls back locally rather than
// disrupting its clients. Explicit restart-after-upgrade owns replacement.
// The whole connect is bounded by modelHostConnectBudget. A failed NewRemote has
// already closed its client, so nothing keeps retrying in the background.
func newModelHostRemote(ctx context.Context) (*modelhost.Remote, error) {
	return newModelHostRemoteOpts(ctx, false)
}

// newModelHostRemoteOpts is newModelHostRemote with replaceOlderBuild: only a
// development generation host sets it, so it replaces a live host that speaks
// the current API but was built from older code. Installed agents keep the
// adopt-only connector, and restart-after-upgrade still owns replacements.
func newModelHostRemoteOpts(ctx context.Context, replaceOlderBuild bool) (*modelhost.Remote, error) {
	runDir, err := modelhost.RunDir()
	if err != nil {
		return nil, err
	}
	bctx, cancel := context.WithTimeout(ctx, modelHostConnectBudget)
	defer cancel()
	remote, err := modelhost.NewRemote(bctx, modelhost.RemoteOptions{
		Ensure: modelHostEnsureOptions(runDir, replaceOlderBuild),
		// The active profile is reported once profiles reach the agent host.
		Profile: "",
	})
	if err != nil && ctx.Err() == nil && bctx.Err() != nil {
		return nil, fmt.Errorf("model host not connected within %s: %w", modelHostConnectBudget, err)
	}
	return remote, err
}

// modelHostEnsureOptions builds the EnsureOptions both connectors share; the
// ordinary one never replaces same-API hosts.
func modelHostEnsureOptions(runDir string, replaceOlderBuild bool) modelhost.EnsureOptions {
	return modelhost.EnsureOptions{
		RefuseOlderHost:   true,
		RunDir:            runDir,
		ClientVersion:     version,
		Launch:            launchModelHost(runDir),
		Timeout:           modelHostEnsureTimeout,
		ReplaceOlderBuild: replaceOlderBuild,
	}
}

// startDefaultRuntimeAsync warms the llama-server default model in the
// background. The warm-up must not run synchronously in startGRPCServer: a
// multi-gigabyte GGUF load takes far longer than the CLI's 8-second
// auto-launch window, and a blocked warm-up holds the gRPC port unbound the
// whole time. Requests that arrive before the model is ready fail with the
// runtime's not-ready error; readiness surfaces through the runtime-status
// event stream like every other runtime state change.
func startDefaultRuntimeAsync(manager localruntime.Manager, runtime, modelID string) {
	go func() {
		ctx, cancel := context.WithTimeout(context.Background(), 75*time.Second)
		defer cancel()
		if _, err := manager.Start(ctx, localruntime.StartRequest{
			Runtime: runtime,
			ModelID: modelID,
		}); err != nil {
			manager.WriteLog(localruntime.LogEntry{
				Source:  "cercano.runtime." + runtime,
				Level:   "error",
				Message: "failed to start " + runtime + ": " + err.Error(),
			})
			return
		}
		manager.WriteLog(localruntime.LogEntry{
			Source:  "cercano.runtime." + runtime,
			Level:   "info",
			ModelID: modelID,
			Message: warmedMessage(runtime, modelID),
		})
	}()
}

// warmedMessage is the runtime log line recorded when a warm-up's Start
// succeeds. With a shared model host it is written once per agent, including
// agents whose Start reused an instance another agent launched.
func warmedMessage(runtime, modelID string) string {
	return "warmed " + runtime + " model " + modelID
}

// warmDefaultRuntime warms a runtime's configured default model in the
// background, or logs that none is set. Shared by the llama-server and
// mistral.rs lanes.
func warmDefaultRuntime(manager localruntime.Manager, runtime, modelID string) {
	if strings.TrimSpace(modelID) == "" {
		manager.WriteLog(localruntime.LogEntry{
			Source:  "cercano.runtime." + runtime,
			Level:   "info",
			Message: runtime + " provider registered; no default_model configured",
		})
		return
	}
	startDefaultRuntimeAsync(manager, runtime, modelID)
}

// sweepStalePartials removes .part files older than a week from the
// configured model directories. Recent partials are kept — they feed
// download resume. Orphans happen when the server process dies mid-
// download (no clean failure path runs).
func sweepStalePartials(cfg config.Config, manager localruntime.Manager) {
	for _, dir := range cfg.LlamaServer.ModelDirs {
		if strings.HasPrefix(dir, "~/") {
			if home, err := os.UserHomeDir(); err == nil {
				dir = filepath.Join(home, dir[2:])
			}
		}
		removed, err := localruntime.SweepStalePartials(dir, localruntime.DefaultPartialMaxAge)
		if err != nil {
			continue
		}
		for _, p := range removed {
			manager.WriteLog(localruntime.LogEntry{
				Source:  "cercano.runtime.download",
				Level:   "info",
				Message: "removed stale partial " + filepath.Base(p),
			})
		}
	}
}

func llamaServerEnabled(cfg config.Config) bool {
	return cfg.LlamaServer.Enabled || strings.EqualFold(cfg.OpenRuntime, "llama_server")
}

func mistralRSEnabled(cfg config.Config) bool {
	return cfg.MistralRS.Enabled || strings.EqualFold(cfg.OpenRuntime, "mistralrs")
}

// selectEmbedEngine picks the embedder for the configured runtime —
// embeddings run on whatever local runtime is set up, not hardwired to
// Ollama (local-model-taxonomy design).
func selectEmbedEngine(cfg config.Config, ollamaEng engine.EmbeddingService, llamaEng engine.EmbeddingService) engine.EmbeddingService {
	if cfg.OpenRuntime == "llama_server" {
		return llamaEng
	}
	return ollamaEng
}

func openTierModel(cfg config.Config, tier config.Tier) string {
	return openmodels.EffectiveModel(cfg, tier, catalogdefaults.ForRuntime, uint64(sysram.Total()))
}

func openTierModelOK(cfg config.Config, tier config.Tier) (string, bool) {
	id := openTierModel(cfg, tier)
	return id, id != ""
}

func openChatModel(cfg config.Config) string { return openTierModel(cfg, config.TierEveryday) }

func openEmbeddingModel(cfg config.Config) string { return openTierModel(cfg, config.TierEmbedding) }

func openTurnModel(cfg config.Config) string {
	// The turn model is the effective everyday tier (override else catalog
	// default). Do not prefer llama_server.default_model / mistralrs.default_model:
	// those legacy runtime-default fields can be stale after the runtime-aware
	// tier resolver chooses a catalog default.
	return openChatModel(cfg)
}

const setupUsage = `Usage: cercano setup [--install-engine]

Interactive first-run setup. Detects AI engine backends, writes
~/.config/cercano/config.yaml, installs the telemetry hook, creates the
research virtualenv, and pulls the default + embedding models.

Flags:
  --install-engine   Install a local inference engine (Ollama) if none is found.
  -h, --help         Print this help and exit without changing anything.
`

func main() {
	if dispatchCredentialAcceptance(os.Args[1:], os.Stdout, queryAcceptanceCredential) {
		return
	}
	// Handle subcommands before flag parsing.
	if len(os.Args) > 1 {
		switch os.Args[1] {
		case "development-host":
			ctx, cancel := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
			defer cancel()
			if err := runDevelopmentHost(ctx, os.Args[2:], os.Stdout); err != nil {
				fmt.Fprintln(os.Stderr, "development-host:", err)
				os.Exit(1)
			}
			return
		case "development-launch-receipt":
			if err := runDevelopmentLaunchReceipt(context.Background(), os.Args[2:], os.Stdout); err != nil {
				fmt.Fprintln(os.Stderr, err)
				os.Exit(1)
			}
			return
		case "development-launch":
			if err := runDevelopmentLaunch(context.Background(), os.Args[2:], os.Stdout); err != nil {
				fmt.Fprintln(os.Stderr, "development-launch:", err)
				os.Exit(1)
			}
			return
		case "upgrade-store":
			if err := runUpgradeStore(context.Background(), os.Args[2:], os.Stdout); err != nil {
				fmt.Fprintln(os.Stderr, err)
				os.Exit(1)
			}
			return
		case "prepare-development":
			if err := runPrepareDevelopment(context.Background(), os.Args[2:], os.Stdout); err != nil {
				fmt.Fprintln(os.Stderr, err)
				os.Exit(1)
			}
			return
		case "dev-host":
			ctx, cancel := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
			defer cancel()
			if err := runDevHost(ctx, os.Args[2:], os.Stdout); err != nil {
				fmt.Fprintln(os.Stderr, err)
				os.Exit(1)
			}
			return
		case "enterprise":
			ctx, cancel := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
			defer cancel()
			if err := enterpriseCommand(ctx, os.Args[2:], os.Stdout); err != nil {
				fmt.Fprintln(os.Stderr, err)
				os.Exit(1)
			}
			return
		case "restart-after-upgrade":
			// Homebrew post-install entrypoint. No normal startup, model probing,
			// or automatic agent launch occurs before ownership verification.
			os.Exit(runUpgradeRestart(os.Args[2:]))
		case "reset":
			// Dispatch before normal startup, config migration, keychain access
			// and runtime probing. Confirmation is the developer's trigger.
			os.Exit(runReset(os.Args[2:]))
		case "setup":
			installEngine := false
			for _, arg := range os.Args[2:] {
				switch arg {
				case "-h", "--help":
					fmt.Print(setupUsage)
					return
				case "--install-engine":
					installEngine = true
				}
			}
			runSetup(installEngine)
			return
		case "version":
			fmt.Printf("cercano v%s\n", version)
			return
		case "stats":
			runStats()
			return
		case "logs":
			// cercano logs --crashes [--tail N] — inspect the server's
			// persistent crash log. See runLogs for the actual flag
			// parsing and output format.
			runLogs(os.Args[2:])
			return
		case "export":
			runExport(os.Args[2:])
			return
		case "agent":
			// Explicit server mode: starts the gRPC agent in the foreground.
			// Used by `cercano-cli` auto-launch and by IDE extensions that want
			// to manage the server lifecycle themselves.
			if err := runAgentWithStartup(context.Background(), legacyProductionStartup(), config.Load, runServerMode); err != nil {
				fmt.Fprintln(os.Stderr, "agent:", err)
				os.Exit(1)
			}
			return
		case "model-host":
			// Shared local model host: one process per user owns the local
			// runtime instances and serves every agent over loopback gRPC.
			// Normally launched by agents, not by hand.
			cfg, err := config.Load(config.DefaultPath())
			if err != nil {
				fmt.Fprintf(os.Stderr, "[WARN] Failed to load config: %v (using defaults)\n", err)
				cfg = config.Defaults()
			}
			crashLogPath := filepath.Join(filepath.Dir(config.DefaultPath()), "crash.log")
			crashWriter, cwErr := crashlog.NewWriter(crashLogPath, version)
			if cwErr != nil {
				fmt.Fprintf(os.Stderr, "[WARN] Failed to open crash log at %s: %v\n", crashLogPath, cwErr)
			}
			ctx, cancel := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
			err = runModelHost(ctx, modelHostOptions{Config: cfg, Events: crashWriter})
			cancel()
			if err != nil {
				fmt.Fprintln(os.Stderr, "model-host:", err)
				os.Exit(1)
			}
			return
		case "acp":
			// Explicit ACP stdio mode: speaks the Agent Client Protocol to an
			// editor on stdin/stdout.
			cfg, err := config.Load(config.DefaultPath())
			if err != nil {
				fmt.Fprintf(os.Stderr, "[WARN] Failed to load config: %v (using defaults)\n", err)
				cfg = config.Defaults()
			}
			runACPMode(cfg, nil)
			return
		case "worker":
			// Isolated turn-execution worker: serves the Worker gRPC service on a
			// unix socket, runs ONE conversation's turns, proxies state to the
			// host. Spawned by the host's workerRunner — not user-invoked.
			runWorkerMode(os.Args[2:])
			return
		case "run":
			// Headless one-shot: sends a single prompt and streams the response.
			// Intended for scripts and CI — no TTY, no UI.
			runHeadless(os.Args[2:])
			return
		case "protocols":
			// cercano protocols sync [dir] — write protocol SKILL.md files for host discovery.
			if len(os.Args) >= 3 && os.Args[2] == "sync" {
				root := "."
				if len(os.Args) >= 4 {
					root = os.Args[3]
				}
				written, err := protocols.WriteSkillFiles(root)
				if err != nil {
					fmt.Fprintln(os.Stderr, "protocols sync:", err)
					os.Exit(1)
				}
				fmt.Printf("Wrote %d protocol skill files under %s\n", len(written), root)
				return
			}
			fmt.Fprintln(os.Stderr, "usage: cercano protocols sync [dir]")
			os.Exit(2)
		case "skills":
			// cercano skills sync [dir] — regenerate the .agents/skills and
			// .claude/skills trees from the embedded canonical catalog (tool
			// skills) plus the protocol library. One command, no drift.
			if len(os.Args) >= 3 && os.Args[2] == "sync" {
				root := "."
				if len(os.Args) >= 4 {
					root = os.Args[3]
				}
				toolFiles, err := skills.WriteTrees(root)
				if err != nil {
					fmt.Fprintln(os.Stderr, "skills sync:", err)
					os.Exit(1)
				}
				protoFiles, err := protocols.WriteSkillFiles(root)
				if err != nil {
					fmt.Fprintln(os.Stderr, "skills sync (protocols):", err)
					os.Exit(1)
				}
				fmt.Printf("Wrote %d tool skill files and %d protocol skill files under %s\n", len(toolFiles), len(protoFiles), root)
				return
			}
			fmt.Fprintln(os.Stderr, "usage: cercano skills sync [dir]")
			os.Exit(2)
		}
	}

	mcpMode := flag.Bool("mcp", false, "Run in MCP mode (embedded gRPC server + MCP on stdio)")
	grpcAddr := flag.String("grpc-addr", "", "Address of an external gRPC server (MCP-only, no embedded server)")
	showVersion := flag.Bool("version", false, "Print version and exit")
	showStats := flag.Bool("stats", false, "Print usage statistics and exit")
	forceServer := flag.Bool("server", false, "Force server mode (equivalent to `cercano agent`)")
	flag.Parse()

	if *showVersion {
		fmt.Printf("cercano v%s\n", version)
		return
	}

	if *showStats {
		runStats()
		return
	}

	// The terminal UI lives in cercano-cli; bare cercano, cercano agent,
	// and cercano --server run this singleton server in the foreground.
	// All ordinary server/MCP entries share the pre-config startup boundary.
	if err := runAgentWithStartup(context.Background(), legacyProductionStartup(), config.Load, func(cfg config.Config, admission productionStartupAdmission) {
		switch {
		case *mcpMode:
			runMCPMode(cfg, *grpcAddr, admission)
		case *forceServer:
			runServerMode(cfg, admission)
		default:
			runServerMode(cfg, admission)
		}
	}); err != nil {
		fmt.Fprintln(os.Stderr, "agent:", err)
		os.Exit(1)
	}
}

// shouldWarnCloudRebuildFailure decides whether a startup cloud rebuild error
// is actionable for the configured intent. Placement follows the configured
// provider set, so a rebuild failure only matters when a cloud profile is
// actually part of the set (the user has configured an active profile).
func shouldWarnCloudRebuildFailure(cfg config.Config) bool {
	return strings.TrimSpace(cfg.ActiveCloudProfile) != ""
}

// runSetup checks prerequisites and pulls required Ollama models.
func runSetup(installEngine bool) {
	fmt.Printf("Cercano Setup (v%s)\n", version)

	// Check for updates (cached, non-blocking)
	configDir := filepath.Dir(config.DefaultPath())
	if info := update.CheckCached(version, configDir); info != nil && info.UpdateAvailable {
		fmt.Printf("\n  Note: A newer version is available (v%s).\n", info.LatestVersion)
		fmt.Printf("  Run `%s` after setup to get the latest features.\n", info.UpgradeCommand())
	}

	fmt.Println("\nChecking prerequisites...")

	cfg, err := loadSetupConfig(config.DefaultPath())
	if err != nil {
		fmt.Fprintln(os.Stderr, err)
		return
	}

	// Step 1: Detect AI engine backend
	fmt.Printf("\n[1/8] Checking for AI engine backends...\n")
	detection := detectEngineWith(checkOllama, cfg.OllamaURL)

	engineAvailable := detection.Available
	if detection.Available {
		fmt.Printf("  OK: %s is running at %s\n", detection.Name, detection.URL)
	} else {
		choice, remoteURL := promptEngineSetupChoice(os.Stderr, os.Stdin, installEngine)
		switch choice {
		case engineChoiceInstallLocal:
			goos := runtime.GOOS
			hasBrew := hasBrewInstalled()
			if err := installOllama(goos, hasBrew); err != nil {
				fmt.Fprintf(os.Stderr, "  FAIL: %v\n", err)
				fmt.Fprintf(os.Stderr, "  Install Ollama manually from https://ollama.com/download and re-run 'cercano setup'.\n")
				os.Exit(1)
			}
			// Start Ollama after install
			if err := startOllama(goos, hasBrew); err != nil {
				fmt.Fprintf(os.Stderr, "  WARN: %v\n", err)
				fmt.Fprintf(os.Stderr, "  Please start Ollama manually and re-run 'cercano setup'.\n")
				os.Exit(1)
			}
			// Wait for engine to become responsive
			if err := waitForEngine(checkOllama, cfg.OllamaURL, 10); err != nil {
				fmt.Fprintf(os.Stderr, "  FAIL: %v\n", err)
				fmt.Fprintf(os.Stderr, "  Ollama was installed but is not responding. Please start it manually and re-run 'cercano setup'.\n")
				os.Exit(1)
			}
			fmt.Fprintln(os.Stderr, "  OK: Ollama is running.")
			engineAvailable = true
		case engineChoiceRemote:
			u, err := url.ParseRequestURI(remoteURL)
			if err != nil || (u.Scheme != "http" && u.Scheme != "https") {
				fmt.Fprintf(os.Stderr, "  FAIL: %q is not a valid http:// or https:// URL.\n", remoteURL)
				fmt.Fprintln(os.Stderr, "  Skipping engine setup; re-run 'cercano setup' to try again.")
				break
			}
			cfg.OllamaURL = remoteURL
			// The user explicitly chose to use this remote Ollama server, so
			// make it the active engine regardless of whether it responds to
			// this reachability probe right now (see waitForEngine below) —
			// otherwise cfg.OpenRuntime stays at its "llama_server" default
			// and inference/model listing silently ignores the URL just saved.
			cfg.OpenRuntime = "ollama"
			if err := waitForEngine(checkOllama, cfg.OllamaURL, 3); err != nil {
				fmt.Fprintf(os.Stderr, "  WARN: %v\n", err)
				fmt.Fprintln(os.Stderr, "  Saving the URL anyway — check that Ollama is reachable there and re-run 'cercano setup'.")
			} else {
				fmt.Printf("  OK: %s is running at %s\n", detection.Name, cfg.OllamaURL)
				engineAvailable = true
			}
		case engineChoiceSkip:
			fmt.Fprintln(os.Stderr, "  Skipping engine installation.")
			fmt.Fprintln(os.Stderr, "  Install Ollama from https://ollama.com/download when ready, then re-run 'cercano setup'.")
		}
	}

	// Step 2: Check/choose a chat model.
	//
	// Cercano does not prescribe a particular chat model — the user picks
	// whatever fits their hardware and workload. Setup only asks the user
	// to choose when Ollama has no installed chat models at all.
	if engineAvailable {
		fmt.Println("\n[2/8] Checking chat models...")

		installed, err := listInstalledModels(cfg.OllamaURL)
		if err != nil {
			fmt.Fprintf(os.Stderr, "  FAIL: Could not list models: %v\n", err)
			os.Exit(1)
		}

		// The embedding model (nomic-embed-text) is not a chat model — it's
		// only needed for gRPC agent-mode routing (VS Code/Zed) and is
		// offered as a separate opt-in step below.
		chatModels := filterChatModels(installed)

		if len(chatModels) == 0 {
			// No chat models available — show curated picker.
			picked, err := pickCuratedModel(os.Stdin, os.Stderr)
			if err != nil {
				fmt.Fprintf(os.Stderr, "  FAIL: %v\n", err)
				os.Exit(1)
			}
			if picked != "" {
				fmt.Printf("  Pulling %s (this can take several minutes)...\n", picked)
				if err := pullModel(cfg.OllamaURL, picked); err != nil {
					fmt.Fprintf(os.Stderr, "  FAIL: Could not pull %s: %v\n", picked, err)
					os.Exit(1)
				}
				fmt.Printf("  OK: %s pulled.\n", picked)
				cfg.Models.SetOverride(cfg.OpenRuntime, config.TierEveryday, picked)
			} else {
				fmt.Fprintln(os.Stderr, "  Skipping model pull. Pull a chat model with `ollama pull <model>` and re-run `cercano setup`.")
			}
		} else {
			// Use the configured model if it's installed; otherwise fall
			// back to the first installed chat model and update the config.
			configured := strings.TrimSuffix(openChatModel(cfg), ":latest")
			configuredPresent := false
			for _, m := range chatModels {
				if strings.TrimSuffix(m, ":latest") == configured {
					configuredPresent = true
					break
				}
			}
			if configuredPresent {
				fmt.Printf("  OK: Using %s (from config).\n", openChatModel(cfg))
			} else {
				chosen := chatModels[0]
				fmt.Printf("  Configured model %q not installed. Using %s instead.\n", openChatModel(cfg), chosen)
				cfg.Models.SetOverride(cfg.OpenRuntime, config.TierEveryday, chosen)
			}

			if len(chatModels) > 1 {
				fmt.Printf("  Other installed chat models: %s\n", strings.Join(chatModels[1:], ", "))
				fmt.Println("  (Change the active model anytime with `cercano_config set local_model <name>`.)")
			}
		}
	} else {
		fmt.Fprintln(os.Stderr, "\n[2/8] Skipping model check (no engine available).")
	}

	// Step 3: Prepare the optional managed llama-server runtime. This does not
	// change the active inference engine yet; it only makes the supervised
	// sidecar available for dashboard/start-stop flows.
	fmt.Println("\n[3/8] Setting up managed llama-server runtime...")
	ensureLlamaServerSetup(&cfg, installEngine)

	// Check/create config file
	fmt.Println("\n[4/8] Checking config file...")
	configPath := config.DefaultPath()
	if _, err := os.Stat(configPath); os.IsNotExist(err) {
		fmt.Printf("  Creating default config at %s\n", configPath)
		if next, err := config.SaveSnapshot(cfg, configPath, cfg.Snapshot()); err != nil {
			fmt.Fprintf(os.Stderr, "  WARN: Could not create config file: %v\n", err)
			return
		} else {
			cfg = cfg.WithSnapshot(next)
			fmt.Println("  OK: Config file created.")
		}
	} else {
		fmt.Printf("  OK: Config file exists at %s\n", configPath)
	}

	// Configure Claude Code hook for cloud token telemetry
	fmt.Println("\n[5/8] Checking Claude Code telemetry hook...")
	if err := ensureClaudeHook(); err != nil {
		fmt.Fprintf(os.Stderr, "  WARN: Could not configure hook: %v\n", err)
	}

	// Set up Python venv for web research (DuckDuckGo search)
	fmt.Println("\n[6/8] Setting up Python venv for web research...")
	if err := ensureVenv(); err != nil {
		fmt.Fprintf(os.Stderr, "  WARN: Could not set up Python venv: %v\n", err)
		fmt.Fprintf(os.Stderr, "  (Web research features will not be available. You can re-run 'cercano setup' to retry.)\n")
	}

	// Ensure the embedding model is present. It powers smart routing today and
	// gives semantic features a known local embedder on first run.
	fmt.Println("\n[7/8] Checking embedding model...")
	if cfg.OpenRuntime == "llama_server" {
		// Embeddings ride the llama-server runtime — the encoder GGUF in
		// model_dirs serves them; no Ollama daemon or pull is involved.
		fmt.Printf("  Skipped Ollama pull: embeddings run on llama-server (%s).\n", openEmbeddingModel(cfg))
	} else if engineAvailable {
		installed, err := listInstalledModels(cfg.OllamaURL)
		if err == nil {
			if hasInstalledModel(installed, openEmbeddingModel(cfg)) {
				fmt.Printf("  OK: Embedding model %s is installed.\n", openEmbeddingModel(cfg))
			} else {
				fmt.Printf("  Pulling embedding model %s...\n", openEmbeddingModel(cfg))
				if err := pullModel(cfg.OllamaURL, openEmbeddingModel(cfg)); err != nil {
					fmt.Fprintf(os.Stderr, "  WARN: Could not pull %s: %v\n", openEmbeddingModel(cfg), err)
				} else {
					fmt.Printf("  OK: %s pulled.\n", openEmbeddingModel(cfg))
				}
			}
		} else {
			fmt.Fprintf(os.Stderr, "  WARN: Could not check for embedding model: %v\n", err)
		}
	} else {
		fmt.Println("  Skipped (no engine available).")
	}

	// Persist any chat-model choice made in step 2.
	if next, err := config.SaveSnapshot(cfg, configPath, cfg.Snapshot()); err != nil {
		fmt.Fprintf(os.Stderr, "  WARN: Could not save config: %v\n", err)
		return
	} else {
		cfg = cfg.WithSnapshot(next)
	}

	// Summary
	fmt.Println("\n[8/8] Setup complete!")
	if engineAvailable {
		fmt.Println("  Run 'cercano' to start the server.")
	} else {
		fmt.Println("  Note: No AI engine is installed. Install Ollama from https://ollama.com/download")
		fmt.Println("  then re-run 'cercano setup' to pull models.")
	}
}

func ensureLlamaServerSetup(cfg *config.Config, installEngine bool) {
	applyLlamaServerSetupDefaults(cfg)
	if err := ensureLlamaModelDirs(cfg.LlamaServer.ModelDirs); err != nil {
		fmt.Fprintf(os.Stderr, "  WARN: Could not prepare model directory: %v\n", err)
	} else {
		fmt.Printf("  OK: GGUF model directory ready at %s\n", cfg.LlamaServer.ModelDirs[0])
	}

	binary, err := findLlamaServerBinary(cfg.LlamaServer)
	if err != nil {
		shouldInstall := promptInstallLlamaServer(os.Stderr, os.Stdin, installEngine)
		if shouldInstall {
			goos := runtime.GOOS
			hasBrew := hasBrewInstalled()
			if installErr := installLlamaServerRuntime(goos, hasBrew); installErr != nil {
				fmt.Fprintf(os.Stderr, "  WARN: %v\n", installErr)
				fmt.Fprintln(os.Stderr, "  Managed llama-server will stay disabled until `llama-server` is on PATH.")
				cfg.LlamaServer.Enabled = false
				return
			}
			binary, err = findLlamaServerBinary(cfg.LlamaServer)
			if err != nil {
				fmt.Fprintf(os.Stderr, "  WARN: llama-server install completed but binary detection failed: %v\n", err)
				cfg.LlamaServer.Enabled = false
				return
			}
		} else {
			fmt.Fprintln(os.Stderr, "  Skipping managed runtime installation.")
			fmt.Fprintln(os.Stderr, "  Install llama.cpp later and re-run `cercano setup` to enable supervised GGUF models.")
			cfg.LlamaServer.Enabled = false
			return
		}
	}

	cfg.LlamaServer.Enabled = true
	cfg.LlamaServer.Binary = binary
	fmt.Printf("  OK: llama-server runtime available at %s\n", binary)

	models, err := runtimellama.NewProvider(cfg.LlamaServer).Discover(context.Background())
	if err != nil {
		fmt.Fprintf(os.Stderr, "  WARN: Could not scan GGUF models: %v\n", err)
		return
	}
	if len(models) == 0 {
		fmt.Printf("  No GGUF models found yet. Add .gguf files to %s to use the managed runtime.\n", cfg.LlamaServer.ModelDirs[0])
		return
	}
	if strings.TrimSpace(cfg.LlamaServer.DefaultModel) == "" {
		if len(models) == 1 {
			cfg.LlamaServer.DefaultModel = models[0].Path
			fmt.Printf("  OK: Selected managed model %s\n", models[0].DisplayName)
		} else {
			fmt.Printf("  Found %d GGUF models. Set llama_server.default_model in config to choose one.\n", len(models))
		}
		return
	}
	fmt.Printf("  OK: Managed default model configured as %s\n", cfg.LlamaServer.DefaultModel)
}

func applyLlamaServerSetupDefaults(cfg *config.Config) {
	defaults := config.Defaults().LlamaServer
	if len(cfg.LlamaServer.ModelDirs) == 0 {
		cfg.LlamaServer.ModelDirs = defaults.ModelDirs
	}
	if cfg.LlamaServer.Host == "" {
		cfg.LlamaServer.Host = defaults.Host
	}
	if cfg.LlamaServer.GPULayers == "" {
		cfg.LlamaServer.GPULayers = defaults.GPULayers
	}
	if cfg.LlamaServer.ReadinessTimeout == "" {
		cfg.LlamaServer.ReadinessTimeout = defaults.ReadinessTimeout
	}
	if cfg.LlamaServer.Restart.MaxAttempts == 0 {
		cfg.LlamaServer.Restart.MaxAttempts = defaults.Restart.MaxAttempts
	}
	if cfg.LlamaServer.Restart.Backoff == "" {
		cfg.LlamaServer.Restart.Backoff = defaults.Restart.Backoff
	}
}

func ensureLlamaModelDirs(dirs []string) error {
	for _, dir := range dirs {
		expanded, err := expandSetupPath(dir)
		if err != nil {
			return err
		}
		if expanded == "" {
			continue
		}
		if err := os.MkdirAll(expanded, 0755); err != nil {
			return err
		}
	}
	return nil
}

func findLlamaServerBinary(cfg config.LlamaServerConfig) (string, error) {
	if strings.TrimSpace(cfg.Binary) != "" {
		path, err := expandSetupPath(cfg.Binary)
		if err != nil {
			return "", err
		}
		info, err := os.Stat(path)
		if err != nil {
			return "", err
		}
		if info.IsDir() {
			return "", fmt.Errorf("llama-server binary %s is a directory", path)
		}
		return path, nil
	}
	path, err := exec.LookPath("llama-server")
	if err != nil {
		return "", err
	}
	return path, nil
}

func expandSetupPath(path string) (string, error) {
	if path == "" {
		return "", nil
	}
	if path == "~" || strings.HasPrefix(path, "~/") {
		home, err := os.UserHomeDir()
		if err != nil {
			return "", err
		}
		path = filepath.Join(home, strings.TrimPrefix(path, "~/"))
	}
	return filepath.Abs(path)
}

// ensureVenv creates the Python venv at ~/.config/cercano/venv/ and installs
// ddgs if not already set up. Validates the install with a test import.
func ensureVenv() error {
	venvDir := config.VenvDir()
	pythonPath := config.VenvPython()

	// Check if venv already exists and is working
	if _, err := os.Stat(pythonPath); err == nil {
		// Validate the existing venv has ddgs
		cmd := exec.Command(pythonPath, "-c", "import ddgs")
		if cmd.Run() == nil {
			fmt.Println("  OK: Python venv exists and ddgs is installed.")
			return nil
		}
		fmt.Println("  Venv exists but ddgs is missing — reinstalling...")
	}

	// Find system python3
	systemPython, err := exec.LookPath("python3")
	if err != nil {
		return fmt.Errorf("python3 not found in PATH. Install Python 3 to enable web research features")
	}

	// Create venv
	fmt.Printf("  Creating venv at %s...\n", venvDir)
	cmd := exec.Command(systemPython, "-m", "venv", venvDir)
	if out, err := cmd.CombinedOutput(); err != nil {
		return fmt.Errorf("failed to create venv: %w\n%s", err, string(out))
	}

	// Install ddgs
	pipPath := filepath.Join(venvDir, "bin", "pip")
	fmt.Println("  Installing ddgs...")
	cmd = exec.Command(pipPath, "install", "--quiet", "ddgs")
	if out, err := cmd.CombinedOutput(); err != nil {
		return fmt.Errorf("failed to install ddgs: %w\n%s", err, string(out))
	}

	// Validate
	cmd = exec.Command(pythonPath, "-c", "import ddgs; print('ok')")
	if out, err := cmd.CombinedOutput(); err != nil {
		return fmt.Errorf("validation failed: %w\n%s", err, string(out))
	}

	fmt.Println("  OK: Python venv created and ddgs installed.")
	return nil
}

// ensureClaudeHook adds the PostToolUse telemetry hook to Claude Code's
// user-level settings.json if it's not already present.
func ensureClaudeHook() error {
	home, err := os.UserHomeDir()
	if err != nil {
		return err
	}
	settingsPath := filepath.Join(home, ".claude", "settings.json")

	// Find the hook script
	exePath, _ := os.Executable()
	hookScript := filepath.Join(filepath.Dir(exePath), "..", "hooks", "report_cloud_tokens.py")
	// Resolve to absolute path
	hookScript, _ = filepath.Abs(hookScript)
	if _, err := os.Stat(hookScript); os.IsNotExist(err) {
		// Try relative to server root
		serverRoot := filepath.Dir(filepath.Dir(exePath))
		hookScript = filepath.Join(serverRoot, "hooks", "report_cloud_tokens.py")
		if _, err := os.Stat(hookScript); os.IsNotExist(err) {
			return fmt.Errorf("hook script not found")
		}
	}

	// Read existing settings
	var settings map[string]interface{}
	data, err := os.ReadFile(settingsPath)
	if err != nil {
		if os.IsNotExist(err) {
			settings = make(map[string]interface{})
		} else {
			return err
		}
	} else {
		if err := json.Unmarshal(data, &settings); err != nil {
			return fmt.Errorf("failed to parse settings.json: %w", err)
		}
	}

	// Check if hook already exists
	hooks, _ := settings["hooks"].(map[string]interface{})
	if hooks == nil {
		hooks = make(map[string]interface{})
	}

	postToolUse, _ := hooks["PostToolUse"].([]interface{})
	for _, h := range postToolUse {
		if hm, ok := h.(map[string]interface{}); ok {
			if m, ok := hm["matcher"].(string); ok && m == "mcp__cercano__.*" {
				fmt.Println("  OK: Telemetry hook already configured.")
				return nil
			}
		}
	}

	// Add the hook
	hookEntry := map[string]interface{}{
		"matcher": "mcp__cercano__.*",
		"hooks": []interface{}{
			map[string]interface{}{
				"type":    "command",
				"command": fmt.Sprintf("python3 %s", hookScript),
			},
		},
	}
	postToolUse = append(postToolUse, hookEntry)
	hooks["PostToolUse"] = postToolUse
	settings["hooks"] = hooks

	// Write back
	out, err := json.MarshalIndent(settings, "", "  ")
	if err != nil {
		return err
	}
	if err := os.WriteFile(settingsPath, out, 0644); err != nil {
		return err
	}
	fmt.Printf("  OK: Telemetry hook added (script: %s)\n", hookScript)
	return nil
}

func decodeJSON(r io.Reader, v interface{}) error {
	return json.NewDecoder(r).Decode(v)
}

func pullModel(ollamaURL, model string) error {
	payload := fmt.Sprintf(`{"name":"%s"}`, model)
	resp, err := http.Post(ollamaURL+"/api/pull", "application/json", strings.NewReader(payload))
	if err != nil {
		return err
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		return fmt.Errorf("Ollama returned status %d", resp.StatusCode)
	}
	// Read through the streaming response to completion
	buf := make([]byte, 4096)
	for {
		_, err := resp.Body.Read(buf)
		if err != nil {
			break
		}
	}
	return nil
}

// listInstalledModels queries the Ollama /api/tags endpoint and returns
// the list of installed model names (with any :tag suffix preserved).
func listInstalledModels(ollamaURL string) ([]string, error) {
	client := &http.Client{Timeout: 5 * time.Second}
	resp, err := client.Get(ollamaURL + "/api/tags")
	if err != nil {
		return nil, err
	}
	defer resp.Body.Close()

	var body struct {
		Models []struct {
			Name string `json:"name"`
		} `json:"models"`
	}
	if err := decodeJSON(resp.Body, &body); err != nil {
		return nil, err
	}
	names := make([]string, 0, len(body.Models))
	for _, m := range body.Models {
		names = append(names, m.Name)
	}
	return names, nil
}

func hasInstalledModel(installed []string, model string) bool {
	normalized := strings.TrimSuffix(model, ":latest")
	for _, candidate := range installed {
		if strings.TrimSuffix(candidate, ":latest") == normalized {
			return true
		}
	}
	return false
}

// embeddingModelNames are recognized embedding models that should NOT be
// treated as chat models. Cercano only ships with nomic-embed-text support
// today, but excluding other common embedders future-proofs the check.
var embeddingModelNames = map[string]bool{
	"nomic-embed-text":       true,
	"mxbai-embed-large":      true,
	"all-minilm":             true,
	"snowflake-arctic-embed": true,
}

// filterChatModels returns only models that can serve chat/completion
// requests — i.e., anything that isn't an embedding model.
func filterChatModels(installed []string) []string {
	var chat []string
	for _, m := range installed {
		base := strings.TrimSuffix(m, ":latest")
		// Strip any :tag to get the family name for embedding check.
		family := base
		if idx := strings.Index(base, ":"); idx > 0 {
			family = base[:idx]
		}
		if embeddingModelNames[family] {
			continue
		}
		chat = append(chat, m)
	}
	return chat
}

// curatedModel is a Cercano-recommended chat model surfaced when a fresh
// Ollama install has nothing else to suggest.
type curatedModel struct {
	Name        string
	Size        string
	Description string
}

// curatedChatModels are Cercano-recommended chat models shown to users with
// empty Ollama installs. Keep the list short and explicit — users with
// specific preferences can always pick their own with `ollama pull`.
var curatedChatModels = []curatedModel{
	{
		Name:        "qwen3-coder-next:latest",
		Size:        "~18GB",
		Description: "Best for code-heavy Cercano workflows — code explanation, extraction from source trees, structured pulls from technical docs.",
	},
	{
		Name:        "qwen3.6:27b",
		Size:        "~17GB",
		Description: "Best general-purpose — strong reasoning and writing. Great for research, synthesis, and summarization.",
	},
	{
		Name:        "gemma4:26b",
		Size:        "~16GB",
		Description: "Deep research and long-context analysis. Follows structured output formats reliably.",
	},
	{
		Name:        "gemma4:e4b",
		Size:        "~3GB",
		Description: "Tiny efficient variant — runs on older hardware or low-memory machines. Good quality for its size.",
	},
	{
		Name:        "phi4:14b",
		Size:        "~9GB",
		Description: "Mid-size sweet spot — decent reasoning with a smaller footprint than qwen3.6.",
	},
}

// pickCuratedModel shows the curated list and returns the user's selection.
// Returns an empty string if the user declines to pick anything.
func pickCuratedModel(in io.Reader, out io.Writer) (string, error) {
	fmt.Fprintln(out, "  No chat models installed. Choose one (or skip and install your own later):")
	fmt.Fprintln(out)
	for i, m := range curatedChatModels {
		fmt.Fprintf(out, "    [%d] %s (%s)\n", i+1, m.Name, m.Size)
		fmt.Fprintf(out, "        %s\n\n", m.Description)
	}
	fmt.Fprintf(out, "    [0] Skip — I'll install my own with `ollama pull <model>`\n\n")
	fmt.Fprintf(out, "  Choice [0-%d]: ", len(curatedChatModels))

	reader := bufio.NewReader(in)
	line, err := reader.ReadString('\n')
	if err != nil && !errors.Is(err, io.EOF) {
		return "", fmt.Errorf("failed to read choice: %w", err)
	}
	choice, err := strconv.Atoi(strings.TrimSpace(line))
	if err != nil || choice < 0 || choice > len(curatedChatModels) {
		return "", fmt.Errorf("invalid choice %q", strings.TrimSpace(line))
	}
	if choice == 0 {
		return "", nil
	}
	return curatedChatModels[choice-1].Name, nil
}

// promptYesNo reads a y/n response from stdin. Returns defaultYes on empty input.
func promptYesNo(out io.Writer, in io.Reader, prompt string, defaultYes bool) bool {
	fmt.Fprint(out, prompt)
	reader := bufio.NewReader(in)
	line, _ := reader.ReadString('\n')
	line = strings.ToLower(strings.TrimSpace(line))
	if line == "" {
		return defaultYes
	}
	return line == "y" || line == "yes"
}

// runLogs implements the `cercano logs` subcommand. Today it only
// supports --crashes (inspect the crash log); a future flag can add
// other log surfaces without changing the subcommand name.
//
// Usage: cercano logs --crashes [--tail N]
//
//	--crashes: pretty-print the last N crash-log entries (default 10).
//	--tail N : override the count.
//
// Output is human-readable, one entry per block with a divider — meant
// for a person eyeballing the log. For structured consumption, the raw
// JSONL file at ~/.config/cercano/crash.log is the authoritative
// source.
func runLogs(args []string) {
	fs := flag.NewFlagSet("logs", flag.ExitOnError)
	crashes := fs.Bool("crashes", false, "show the persistent crash log")
	tail := fs.Int("tail", 10, "number of most-recent entries to show")
	if err := fs.Parse(args); err != nil {
		os.Exit(2)
	}
	if !*crashes {
		fmt.Fprintln(os.Stderr, "usage: cercano logs --crashes [--tail N]")
		os.Exit(2)
	}
	path := filepath.Join(filepath.Dir(config.DefaultPath()), "crash.log")
	entries, err := crashlog.TailEntries(path, *tail)
	if err != nil {
		fmt.Fprintf(os.Stderr, "logs: read %s: %v\n", path, err)
		os.Exit(1)
	}
	if len(entries) == 0 {
		fmt.Printf("No crashes recorded at %s.\n", path)
		return
	}
	fmt.Printf("Crash log: %s (showing %d most-recent, newest-first)\n\n", path, len(entries))
	for i, e := range entries {
		if i > 0 {
			fmt.Println(strings.Repeat("─", 60))
		}
		fmt.Printf("[%s] %s\n", e.Timestamp.Local().Format("2006-01-02 15:04:05"), e.Kind)
		if e.CercanoVersion != "" {
			fmt.Printf("  cercano version: %s\n", e.CercanoVersion)
		}
		if e.Uptime > 0 {
			fmt.Printf("  uptime at crash: %s\n", e.Uptime.Round(time.Second))
		}
		if e.Signal != "" {
			fmt.Printf("  signal: %s\n", e.Signal)
		}
		if e.Reason != "" {
			fmt.Printf("  reason: %s\n", e.Reason)
		}
		for k, v := range e.Extra {
			fmt.Printf("  %s: %v\n", k, v)
		}
		if e.Stack != "" {
			fmt.Println("  stack:")
			for _, line := range strings.Split(strings.TrimRight(e.Stack, "\n"), "\n") {
				fmt.Printf("    %s\n", line)
			}
		}
	}
}

// runStats prints cumulative usage statistics and exits.
func runStats() {
	telemetryPath := filepath.Join(filepath.Dir(config.DefaultPath()), "telemetry.db")
	store, err := telemetry.NewSQLiteStore(telemetryPath)
	if err != nil {
		fmt.Fprintf(os.Stderr, "Failed to open telemetry database: %v\n", err)
		os.Exit(1)
	}
	defer store.Close()

	// Report attempt accounting, the same population as the Token Metrics page.
	// The legacy events table records one summary per turn and undercounts tool loops.
	report, err := store.UsageReport(context.Background(), time.Now())
	if errors.Is(err, telemetry.ErrNoAccounting) {
		fmt.Println("Cercano usage: " + err.Error())
		return
	}
	if err != nil {
		fmt.Fprintf(os.Stderr, "Failed to query stats: %v\n", err)
		os.Exit(1)
	}

	// Host-submitted cloud usage still lives in the legacy table; show it separately.
	legacy, _ := store.GetStats(context.Background())
	fmt.Print(telemetry.FormatUsageReport(report, legacy))
}

// generateSessionID returns a UUID v4 string for identifying an MCP session.
func generateSessionID() string {
	var uuid [16]byte
	rand.Read(uuid[:])
	uuid[6] = (uuid[6] & 0x0f) | 0x40 // version 4
	uuid[8] = (uuid[8] & 0x3f) | 0x80 // variant 10
	return fmt.Sprintf("%x-%x-%x-%x-%x", uuid[0:4], uuid[4:6], uuid[6:8], uuid[8:10], uuid[10:])
}

// runServerMode starts the gRPC server in standalone mode (for IDE clients).
func runServerMode(cfg config.Config, admission productionStartupAdmission) {
	// Tee log.Printf diagnostics to ~/.cercano-dispatch.log so they survive
	// when the CLI auto-launches this agent and swallows its stderr. Without
	// this, subsystem logs (e.g. [mcphost] connection failures) are lost.
	setupDispatchLogFile()

	// Persistent crash log. Sits alongside config.yaml so operators can
	// find it after the fact. Failure to open the log is non-fatal —
	// crash recording is nice-to-have; the server should still start.
	crashLogPath := filepath.Join(filepath.Dir(admission.paths.config), "crash.log")
	crashWriter, cwErr := crashlog.NewWriter(crashLogPath, version)
	if cwErr != nil {
		fmt.Fprintf(os.Stderr, "[WARN] Failed to open crash log at %s: %v (server continues without crash capture)\n", crashLogPath, cwErr)
	}
	// Top-level panic recovery: catches anything the gRPC-handler
	// recovery interceptors missed (background goroutine panics that
	// propagated up, main-goroutine panics during startup, etc.). We
	// log then re-panic so the process still dies — the point is
	// observability, not resurrection.
	defer func() {
		if r := recover(); r != nil {
			if crashWriter != nil {
				crashWriter.LogPanic(fmt.Sprintf("%v", r), []byte(runtimeStack(true)), map[string]any{
					"stage": "runServerMode",
				})
				_ = crashWriter.Close()
			}
			panic(r)
		}
	}()

	fmt.Printf("Starting Cercano gRPC server (v%s)...\n", version)
	fmt.Printf("Local model: %s\n", openChatModel(cfg))
	fmt.Printf("Ollama URL: %s\n", cfg.OllamaURL)
	if crashWriter != nil {
		fmt.Printf("Crash log: %s\n", crashLogPath)
	}

	addr, cleanup, err := startGRPCServerWithStartup(cfg, ":"+cfg.Port, crashWriter, productionCredentialDefaults(), admission)
	if err != nil {
		retainUntilDisposed(cleanup)
		fmt.Fprintf(os.Stderr, "\n[ERROR] %v\n", err)
		if crashWriter != nil {
			crashWriter.LogPanic("server startup failed: "+err.Error(), nil, map[string]any{"stage": "startGRPCServer"})
			_ = crashWriter.Close()
		}
		os.Exit(1)
	}

	fmt.Printf("Server listening at %s\n", addr)

	// Serve until signaled. The dev launcher SIGTERMs stale agents on every
	// rebuild; dying instantly here severed every in-flight stream (clients
	// saw "Unavailable: error reading from server: EOF"), so drain instead.
	//
	// Every signal now also gets recorded to the crash log so operators
	// can distinguish a graceful stop from a mysterious disappearance.
	sigCh := make(chan os.Signal, 2)
	signal.Notify(sigCh, os.Interrupt, syscall.SIGTERM)
	select {
	case sig := <-sigCh:
		fmt.Printf("Received %v — draining in-flight requests...\n", sig)
		if crashWriter != nil {
			crashWriter.LogSignal(sig.String(), map[string]any{"stage": "runServerMode", "graceful": true})
		}
	case <-cleanup.done:
	}

	retainUntilDisposed(cleanup)
	if crashWriter != nil {
		_ = crashWriter.Close()
	}
	fmt.Println("Shutdown complete")
}

// runtimeStack returns a stack trace suitable for crash-log capture.
// When all=true it includes every live goroutine (useful for OOM /
// deadlock investigations); when false it's just the calling goroutine.
func runtimeStack(all bool) string {
	buf := make([]byte, 1<<20)
	n := runtime.Stack(buf, all)
	return string(buf[:n])
}

// runMCPMode starts the MCP server. If no external gRPC address is provided,
// it starts an embedded gRPC server on a random port.
func runMCPMode(cfg config.Config, externalGRPC string, admission productionStartupAdmission) {
	// Tee diagnostic logging to a file so it survives Claude Code's stdio
	// stderr capture window (which closes after the initial connect handshake).
	setupDispatchLogFile()

	var grpcTarget string

	if externalGRPC != "" {
		// Connect to an external gRPC server
		grpcTarget = externalGRPC
		fmt.Fprintf(os.Stderr, "Cercano MCP server (v%s) connecting to external gRPC at %s...\n", version, grpcTarget)
	} else {
		// Embedded mode: start gRPC server in-process on a random port
		fmt.Fprintf(os.Stderr, "Cercano MCP server (v%s) starting with embedded gRPC server...\n", version)
		fmt.Fprintf(os.Stderr, "Local model: %s | Ollama: %s\n", openChatModel(cfg), cfg.OllamaURL)

		// MCP embedded mode opens no crash log; runtime events are a
		// no-op here rather than a second writer on the same file.
		addr, cleanup, err := startGRPCServerWithStartup(cfg, "localhost:0", nil, productionCredentialDefaults(), admission)
		defer retainUntilDisposed(cleanup)
		if err != nil {
			// Start in degraded mode so the MCP pipe stays alive and
			// the client gets a clear error instead of "Failed to reconnect".
			fmt.Fprintf(os.Stderr, "[ERROR] %v — starting in degraded mode\n", err)
			s := mcpserver.NewDegradedServer(err)
			if runErr := s.MCPServer().Run(context.Background(), &gomcp.StdioTransport{}); runErr != nil {
				fmt.Fprintf(os.Stderr, "MCP server error: %v\n", runErr)
				return
			}
			return
		}
		grpcTarget = addr
		fmt.Fprintf(os.Stderr, "Embedded gRPC server listening at %s\n", grpcTarget)
	}

	// Connect MCP to gRPC
	conn, err := grpc.NewClient(grpcTarget, grpc.WithTransportCredentials(insecure.NewCredentials()))
	if err != nil {
		fmt.Fprintf(os.Stderr, "Failed to connect to gRPC server at %s: %v\n", grpcTarget, err)
		return
	}
	defer conn.Close()

	grpcClient := proto.NewAgentClient(conn)
	s := mcpserver.NewServer(grpcClient)

	// Initialize telemetry
	telemetryPath := filepath.Join(filepath.Dir(config.DefaultPath()), "telemetry.db")
	telemetryStore, err := telemetry.NewSQLiteStore(telemetryPath)
	if err != nil {
		fmt.Fprintf(os.Stderr, "[WARN] Failed to initialize telemetry: %v\n", err)
	} else {
		collector := telemetry.NewCollector(telemetryStore, 256)
		collector.SetSessionID(generateSessionID())
		s.SetCollector(collector)
		defer collector.Close()
		defer telemetryStore.Close()

		// Log cumulative stats on startup
		if report, err := telemetryStore.UsageReport(context.Background(), time.Now()); err == nil && report.GetTotals().GetRecords() > 0 {
			t := report.GetTotals()
			fmt.Fprintf(os.Stderr, "Telemetry: %d model calls, %d tokens reported\n", t.GetRecords(), t.GetInput().GetTokens()+t.GetOutput().GetTokens())
		}
	}

	// Check for updates (cached, non-blocking)
	configDir := filepath.Dir(config.DefaultPath())
	if info := update.CheckCached(version, configDir); info != nil && info.UpdateAvailable {
		fmt.Fprintf(os.Stderr, "[UPDATE] A newer version is available: v%s. Run: %s\n", info.LatestVersion, info.UpgradeCommand())
		s.SetUpdateInfo(info.LatestVersion, info.UpgradeCommand())
	}

	if err := s.MCPServer().Run(context.Background(), &gomcp.StdioTransport{}); err != nil {
		fmt.Fprintf(os.Stderr, "MCP server error: %v\n", err)
		return
	}
}

// parseWorkerArgs consumes every argument; unknown, duplicate, and positional
// arguments fail rather than silently dropping the prepared launch contract.
func parseWorkerArgs(args []string) (socket string, prepared bool, failureLog string, routingLog string, err error) {
	seen := map[string]bool{}
	for i := 0; i < len(args); i++ {
		arg := args[i]
		if seen[arg] {
			return "", false, "", "", fmt.Errorf("duplicate worker flag %q", arg)
		}
		seen[arg] = true
		switch arg {
		case "--socket", "--failure-log", "--routing-log":
			i++
			if i >= len(args) || strings.HasPrefix(args[i], "--") {
				return "", false, "", "", fmt.Errorf("%s requires a path", arg)
			}
			if arg == "--socket" {
				socket = args[i]
			} else if arg == "--failure-log" {
				failureLog = args[i]
			} else {
				routingLog = args[i]
			}
		case "--prepared":
			prepared = true
		default:
			return "", false, "", "", fmt.Errorf("unknown worker argument %q", arg)
		}
	}
	if socket == "" {
		return "", false, "", "", fmt.Errorf("--socket <path> required")
	}
	if prepared {
		if err := worker.ValidatePreparedFailureLog(failureLog); err != nil {
			return "", false, "", "", err
		}
		if err := worker.ValidatePreparedRoutingLog(routingLog); err != nil {
			return "", false, "", "", err
		}
	} else if seen["--failure-log"] || seen["--routing-log"] {
		return "", false, "", "", fmt.Errorf("log paths require --prepared")
	}
	return socket, prepared, failureLog, routingLog, nil
}

// runWorkerMode serves the Worker gRPC service over a Unix-domain socket until
// killed. The host launches this process with --socket <path> and connects to
// it; with per-conversation worker reuse the host drives many sequential
// RunTurn streams over one connection to a warm worker.
func runWorkerMode(args []string) {
	bindOwner, err := worker.WatchOwnerLifetime()
	if err != nil {
		fmt.Fprintf(os.Stderr, "worker owner pipe: %v\n", err)
		os.Exit(1)
	}
	worker.ObserveAcceptanceStartup()
	socketPath, prepared, failureLog, routingLog, err := parseWorkerArgs(args)
	if err != nil {
		fmt.Fprintf(os.Stderr, "worker: %v\n", err)
		os.Exit(1)
	}

	ln, err := net.Listen("unix", socketPath)
	if err != nil {
		fmt.Fprintf(os.Stderr, "worker: listen %s: %v\n", socketPath, err)
		os.Exit(1)
	}

	// Match the host client's 64 MiB call limits (worker.MaxMsgBytes): a StartTurn
	// carries full assembled history plus inline images, which easily exceeds
	// gRPC's 4 MiB default and would otherwise fail with ResourceExhausted — a
	// divergence in-process mode never hits.
	srv := grpc.NewServer(
		grpc.MaxRecvMsgSize(worker.MaxMsgBytes),
		grpc.MaxSendMsgSize(worker.MaxMsgBytes),
	)
	ws := worker.New()
	if prepared {
		ws = worker.NewPrepared(worker.WithFailureLogPath(failureLog), worker.WithRoutingLogPath(routingLog))
	}
	bindOwner(ws)
	proto.RegisterWorkerServer(srv, ws)

	log.Printf("[worker] serving on unix:%s", socketPath)
	if err := srv.Serve(ln); err != nil {
		fmt.Fprintf(os.Stderr, "worker: serve: %v\n", err)
		os.Exit(1)
	}
}

// resumeInterruptedDownloads re-triggers any curated model whose download was
// interrupted — a surviving .part shard on disk — so it resumes from where it
// left off (Range + the shard retry). Background at startup; a no-op when
// nothing is partial. Recovers downloads stranded by a sleep or process kill
// that outlived the in-memory download job.
func resumeInterruptedDownloads(cfg config.Config, manager localruntime.Manager, provider *runtimellama.Provider) {
	// Map each curated shard filename to its owning model id.
	fileToModel := map[string]string{}
	for _, m := range provider.CatalogModels() {
		urls := m.DownloadURLs
		if len(urls) == 0 && m.DownloadURL != "" {
			urls = []string{m.DownloadURL}
		}
		for _, u := range urls {
			fileToModel[filepath.Base(u)] = m.ID
		}
	}
	if len(fileToModel) == 0 {
		return
	}
	triggered := map[string]bool{}
	for _, dir := range cfg.LlamaServer.ModelDirs {
		expanded, err := expandSetupPath(dir)
		if err != nil {
			continue
		}
		entries, err := os.ReadDir(expanded)
		if err != nil {
			continue
		}
		for _, e := range entries {
			name := e.Name()
			if e.IsDir() || !strings.HasSuffix(name, ".part") {
				continue
			}
			id, ok := fileToModel[strings.TrimSuffix(name, ".part")]
			if !ok || triggered[id] {
				continue
			}
			triggered[id] = true
			go func(modelID string) {
				if _, err := manager.DownloadModel(context.Background(), localruntime.DownloadRequest{
					Runtime: "llama_server",
					ModelID: modelID,
				}); err != nil {
					manager.WriteLog(localruntime.LogEntry{
						Source:  "cercano.runtime.download",
						Level:   "warn",
						ModelID: modelID,
						Message: "startup resume failed: " + err.Error(),
					})
				}
			}(id)
		}
	}
	if len(triggered) > 0 {
		manager.WriteLog(localruntime.LogEntry{
			Source:  "cercano.runtime.download",
			Level:   "info",
			Message: fmt.Sprintf("resuming %d interrupted download(s) on startup", len(triggered)),
		})
	}
}

// loadSetupConfig fails closed before setup can install runtimes or write defaults.
// Parser errors can contain YAML values; expose only this actionable diagnostic.
func loadSetupConfig(path string) (config.Config, error) {
	c, err := config.Load(path)
	if err != nil {
		return config.Config{}, fmt.Errorf("setup refused configuration %q: cannot read or validate existing configuration; check file permissions and YAML syntax, then reload. No defaults were written", path)
	}
	return c, nil
}
