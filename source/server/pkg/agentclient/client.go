// Package agentclient wraps the gRPC AgentClient with channel-based streaming
// suitable for a Bubble Tea program. Provides hybrid transport: connect to an
// existing agent, or auto-launch one on the same host.
package agentclient

import (
	"context"
	"errors"
	"fmt"
	"io"
	"net"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"slices"
	"strconv"
	"strings"
	"sync"
	"time"

	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/credentials/insecure"
	"google.golang.org/grpc/status"

	"cercano/source/server/pkg/proto"
)

// cercanoBinaryName is the sibling server binary's filename: on Windows it
// carries the required .exe extension; elsewhere it's extension-less.
var cercanoBinaryName = func() string {
	if runtime.GOOS == "windows" {
		return "cercano.exe"
	}
	return "cercano"
}()

// grpcConnAlias is used by reconnect.go so its helpers can hold a
// package-scoped conn type without importing grpc directly. The value
// is always the same underlying *grpc.ClientConn we hold here.
type grpcConnAlias = grpc.ClientConn

// Client owns the gRPC connection and exposes a high-level streaming API.
//
// conn + agent are protected by connMu so the reconnect flow can swap
// them atomically when the underlying server dies and comes back. All
// SDK methods read c.conn / c.agent through readConn — never touch the
// fields directly outside that helper.
type Client struct {
	shutdownMu         sync.Mutex // serializes shutdown requests with replacement launch
	shutdownIncomplete bool

	observationMu sync.Mutex
	observedTurns map[string]turnVersion
	localRequests map[string][]*localRequest
	connMu        sync.Mutex
	conn          *grpc.ClientConn
	agent         proto.AgentClient
	AutoLaunched  bool   // true if Dial spawned a new cercano process
	ServerLog     string // path to the auto-launched server's log file, if any

	// addr is the dial target — kept so reconnect() can redial after a
	// crash without threading it through every callsite.
	connectOnly bool // explicit existing endpoint; reconnect must never launch locally
	addr        string
	pinned      *PinnedSessionIntent

	// Connection-state observation (see reconnect.go).
	stateMu         sync.Mutex
	state           ConnState
	stateBroker     *stateBroker
	pinnedWatchDone chan struct{}
	stopWatch       chan struct{} // closed by Close() to stop watchConn
	// reconnectMu single-flights recovery: watchConn and the
	// SubscribeEvents drain loop can both detect a dead transport and
	// call reconnect() concurrently; without this they'd run competing
	// retry loops, each spawning replacement servers.
	reconnectMu              sync.Mutex
	pinnedGate               chan struct{}
	pinnedRecoveryGeneration uint64
	pinnedRecoveryErr        error
}

// InlineImage is a user-attached image sent with a chat turn. Index matches the
// "[image <Index>]" marker in the input text.
type InlineImage struct {
	Index     int32
	Data      []byte
	MediaType string
}

// Dial connects to a cercano agent. If no listener exists at addr, auto-launches
// `cercano` (the agent binary) in the background and waits for it to come up.
// The spawned server outlives the CLI so VS Code / Zed / other clients can share it.
//
// After a successful dial, Dial starts a background goroutine that
// watches the underlying connection for TRANSIENT_FAILURE (server crash
// / network partition) and automatically reconnects — respawning the
// server if necessary. See reconnect.go for the recovery flow.
func Dial(ctx context.Context, addr string) (*Client, error) {
	// First try: short connect against an existing server.
	if c, err := connect(ctx, addr, 600*time.Millisecond); err == nil {
		c.addr = addr
		c.stopWatch = make(chan struct{})
		go c.watchConn(context.Background())
		return c, nil
	} else if errors.Is(err, ErrCredentialIsolation) {
		return nil, err
	}

	logPath, launched, err := ensureServerLaunched(ctx, addr, 8*time.Second)
	if err != nil {
		if logPath != "" {
			return nil, fmt.Errorf("no agent at %s and auto-launch failed (log: %s): %w", addr, logPath, err)
		}
		return nil, fmt.Errorf("no agent at %s and could not auto-launch: %w", addr, err)
	}
	c, err := connect(ctx, addr, 3*time.Second)
	if err != nil {
		if logPath != "" {
			return nil, fmt.Errorf("auto-launched cercano bound %s but gRPC dial failed (log: %s): %w", addr, logPath, err)
		}
		return nil, fmt.Errorf("agent became reachable at %s but gRPC dial failed: %w", addr, err)
	}
	c.AutoLaunched = launched
	c.ServerLog = logPath
	c.addr = addr
	c.stopWatch = make(chan struct{})
	go c.watchConn(context.Background())
	return c, nil
}

// DialExisting connects only to the supplied running server. It never launches
// or respawns a process, including on loopback. Recovery redials the same endpoint.
func DialExisting(ctx context.Context, addr string) (*Client, error) {
	c, err := connect(ctx, addr, 600*time.Millisecond)
	if err != nil {
		return nil, err
	}
	c.addr = addr
	c.connectOnly = true
	c.stopWatch = make(chan struct{})
	go c.watchConn(context.Background())
	return c, nil
}

func connect(ctx context.Context, addr string, timeout time.Duration) (*Client, error) {
	return connectIntent(ctx, addr, timeout, nil)
}

func connectIntent(ctx context.Context, addr string, timeout time.Duration, pin *PinnedSessionIntent) (*Client, error) {
	if err := validateCredentialEnvironment(); err != nil {
		return nil, err
	}
	isolate := credentialIsolationRequired()
	dialCtx, cancel := context.WithTimeout(ctx, timeout)
	defer cancel()
	// 64 MiB matches the server recv limit; also future-proofs large responses.
	const maxGRPCMsgBytes = 64 << 20
	opts := []grpc.DialOption{
		grpc.WithTransportCredentials(insecure.NewCredentials()),
		grpc.WithBlock(),
		grpc.WithDefaultCallOptions(
			grpc.MaxCallSendMsgSize(maxGRPCMsgBytes),
			grpc.MaxCallRecvMsgSize(maxGRPCMsgBytes),
		),
	}
	if pin != nil {
		opts = append(opts, pinnedMetadataOptions(*pin)...)
		if pin.auth != nil {
			opts = append(opts, pin.auth.DialOptions()...)
		}
	}
	if isolate || pin != nil {
		opts = append(opts, grpc.WithContextDialer(singleTransportDialer(func(ctx context.Context, addr string) (net.Conn, error) {
			return (&net.Dialer{}).DialContext(ctx, "tcp", addr)
		})))
	}
	conn, err := grpc.DialContext(dialCtx, addr, opts...)
	if err != nil {
		return nil, err
	}
	agent := proto.NewAgentClient(conn)
	if isolate {
		policy, err := agent.GetCredentialPolicy(dialCtx, &proto.GetCredentialPolicyRequest{})
		if err != nil || !policy.GetCredentialsDisabled() {
			_ = conn.Close()
			if err != nil {
				return nil, fmt.Errorf("%w: agent did not attest disabled credentials: %w", ErrCredentialIsolation, err)
			}
			return nil, fmt.Errorf("%w: agent did not attest disabled credentials", ErrCredentialIsolation)
		}
	}
	if pin != nil {
		if err := validatePinnedSession(dialCtx, agent, *pin); err != nil {
			_ = conn.Close()
			return nil, err
		}
	}
	return &Client{conn: conn, agent: agent, stateBroker: newStateBroker()}, nil
}

func ensureServerLaunched(ctx context.Context, addr string, timeout time.Duration) (string, bool, error) {
	if err := validateCredentialEnvironment(); err != nil {
		return "", false, err
	}
	lock, err := acquireAutoLaunchLock()
	if err != nil {
		return "", false, err
	}
	defer releaseAutoLaunchLock(lock)

	// Another client may have launched the server while this process waited for
	// the lock. Check again before spawning.
	if c, err := connect(ctx, addr, 600*time.Millisecond); err == nil {
		_ = c.Close()
		return "", false, nil
	} else if errors.Is(err, ErrCredentialIsolation) {
		return "", false, err
	}

	logPath, err := launchServerProcess(addr)
	if err != nil {
		return "", false, err
	}
	if err := waitForPort(addr, timeout); err != nil {
		return logPath, true, err
	}
	return logPath, true, nil
}

// launchServerProcess is a package-local test seam; production uses autoLaunchServer.
var launchServerProcess = autoLaunchServer

// autoLaunchServer spawns `cercano` (the agent server binary) in the background.
// Looks for the binary next to the running cercano-cli executable first, then $PATH.
// Output is redirected to a log file under $TMPDIR; the process is detached via setsid
// so it survives a CLI crash and remains available to other clients.
func autoLaunchServer(addr string) (string, error) {
	if err := validateCredentialEnvironment(); err != nil {
		return "", err
	}
	bin, err := findCercanoBinary()
	if err != nil {
		return "", err
	}
	logPath := filepath.Join(os.TempDir(), "cercano-server.log")
	logFile, err := os.OpenFile(logPath, os.O_CREATE|os.O_WRONLY|os.O_APPEND, 0644)
	if err != nil {
		return "", fmt.Errorf("open log %s: %w", logPath, err)
	}
	cmd := exec.Command(bin, "agent")
	cmd.Stdout = logFile
	cmd.Stderr = logFile
	// Mark CLI-spawned background agents so the server can shut itself down
	// when the last client disconnects. Manually started `cercano agent` and
	// dev/MCP servers do not get this marker and keep their current long-lived
	// singleton behavior.
	cmd.Env = append(os.Environ(), "CERCANO_AUTOLAUNCHED=1")
	cmd.SysProcAttr = detachSysProcAttr() // detach from CLI's tty/process group
	if err := cmd.Start(); err != nil {
		logFile.Close()
		return "", fmt.Errorf("start %s: %w", bin, err)
	}
	// Release; don't reap. Server lives independently.
	_ = cmd.Process.Release()
	return logPath, nil
}

func findCercanoBinary() (string, error) {
	// 1. Sibling to the running cercano-cli executable (dev build, brew install).
	if exe, err := os.Executable(); err == nil {
		candidate := filepath.Join(filepath.Dir(exe), cercanoBinaryName)
		if info, err := os.Stat(candidate); err == nil && !info.IsDir() {
			return candidate, nil
		}
	}
	// 2. $PATH.
	if p, err := exec.LookPath("cercano"); err == nil {
		return p, nil
	}
	return "", errors.New("`cercano` binary not found (looked next to cercano-cli and in $PATH)")
}

func waitForPort(addr string, timeout time.Duration) error {
	deadline := time.Now().Add(timeout)
	for time.Now().Before(deadline) {
		conn, err := net.DialTimeout("tcp", addr, 200*time.Millisecond)
		if err == nil {
			_ = conn.Close()
			// Brief sip to let the gRPC server finish registering services.
			time.Sleep(200 * time.Millisecond)
			return nil
		}
		time.Sleep(150 * time.Millisecond)
	}
	return fmt.Errorf("port did not become listenable within %s", timeout)
}

// Close releases the gRPC connection and stops the background
// connection-state watcher. Safe to call on a nil / never-Dialed client.
func (c *Client) Close() error {
	if c == nil {
		return nil
	}
	c.connMu.Lock()
	if c.stopWatch != nil {
		select {
		case <-c.stopWatch:
			// already closed
		default:
			close(c.stopWatch)
		}
	}
	conn := c.conn
	done := c.pinnedWatchDone
	c.connMu.Unlock()
	if done != nil {
		<-done
	}
	if conn == nil {
		return nil
	}
	return conn.Close()
}

// Config is the current runtime config reported by the agent.
type Config struct {
	OllamaURL             string
	OpenRuntime           string
	OpenModel             string
	EmbeddingModel        string
	CloudProvider         string
	CloudModel            string
	CloudBaseURL          string
	CloudAPIKeySet        bool
	CloudState            string // "ok" | "absent" | "error"
	Port                  string
	WatchdogEnabled       bool
	WatchdogEcho          bool
	WatchdogMode          string
	WatchdogChecks        []string
	WatchdogEscalateAfter int
	// ElideToolResults: mechanical superseded-tool-result dedup on the
	// assembled history. Development Tools section in the settings UI.
	ElideToolResults bool
	// LossyToolElision: recency-window elision — stub older tool_results,
	// keep only the last N in full. Wider savings than ElideToolResults but
	// not byte-preserving.
	LossyToolElision bool
	// Retention horizons in days; KeepForever gates any aging.
	RawRetentionDays       int
	CompactedRetentionDays int
	KeepForever            bool
	// CompactionEnabled is the master switch for the summarization pass.
	CompactionEnabled bool
	// ToolElisionOnly makes compaction passes advance the elision floor
	// instead of calling the summarizer (LLM-free).
	ToolElisionOnly bool
	// ToolLoopMaxIterations caps LLM round-trips per turn; -1 means unlimited.
	ToolLoopMaxIterations int
	// ModelTiers is the open override taxonomy's non-empty slots keyed
	// "<runtime>.<tier>".
	ModelTiers map[string]string
	// Agent lifecycle.
	AgentShutdownOnLastClient bool
	// mistral.rs runtime settings (Runtime tab).
	MistralRSISQ              string
	MistralRSPagedAttn        string
	MistralRSPAMemoryFraction string
	MistralRSPAMemoryMB       string
	// EditRestricted limits edits to EditableFields (UpdateConfigRequest field
	// names). See CanEdit.
	EditRestricted bool
	EditableFields []string
}

// CanEdit reports whether the host accepts changes to an UpdateConfigRequest
// field. The host still checks ownership and values on each update.
func (c *Config) CanEdit(field string) bool {
	return !c.EditRestricted || slices.Contains(c.EditableFields, field)
}

// legacyPinnedFields are the settings that every writable pinned host accepts. A
// pinned host that does not report its permissions may be a limited one.
var legacyPinnedFields = []string{"tool_loop_max_iterations", "elide_tool_results", "lossy_tool_elision"}

func editPermissions(p *proto.ConfigEditPermissions, pinned bool) (restricted bool, fields []string) {
	switch {
	case p != nil:
		return !p.GetAllFields(), p.GetEditableFields()
	case pinned:
		return true, legacyPinnedFields
	default:
		return false, nil
	}
}

// GetConfig fetches the agent's current runtime config.
func (c *Client) GetConfig(ctx context.Context) (*Config, error) {
	resp, err := c.readAgent().GetConfig(ctx, &proto.GetConfigRequest{})
	if err != nil {
		return nil, err
	}
	restricted, editable := editPermissions(resp.GetEditPermissions(), c.pinned != nil)
	return &Config{
		EditRestricted:            restricted,
		EditableFields:            editable,
		OllamaURL:                 resp.GetOllamaUrl(),
		OpenRuntime:               resp.GetOpenRuntime(),
		OpenModel:                 resp.GetOpenModel(),
		EmbeddingModel:            resp.GetEmbeddingModel(),
		CloudProvider:             resp.GetCloudProvider(),
		CloudModel:                resp.GetCloudModel(),
		CloudBaseURL:              resp.GetCloudBaseUrl(),
		CloudAPIKeySet:            resp.GetCloudApiKeySet(),
		CloudState:                resp.GetCloudState(),
		Port:                      resp.GetPort(),
		WatchdogEnabled:           resp.GetWatchdogEnabled(),
		WatchdogEcho:              resp.GetWatchdogEcho(),
		WatchdogMode:              resp.GetWatchdogMode(),
		WatchdogChecks:            splitChecks(resp.GetWatchdogChecks()),
		WatchdogEscalateAfter:     atoiOr(resp.GetWatchdogEscalateAfter(), 0),
		ElideToolResults:          resp.GetElideToolResults(),
		LossyToolElision:          resp.GetLossyToolElision(),
		RawRetentionDays:          int(resp.GetRawRetentionDays()),
		CompactedRetentionDays:    int(resp.GetCompactedRetentionDays()),
		KeepForever:               resp.GetKeepForever(),
		CompactionEnabled:         resp.GetCompactionEnabled(),
		ToolElisionOnly:           resp.GetToolElisionOnly(),
		ToolLoopMaxIterations:     int(resp.GetToolLoopMaxIterations()),
		ModelTiers:                resp.GetModelTiers(),
		AgentShutdownOnLastClient: resp.GetAgentShutdownOnLastClient(),
		MistralRSISQ:              resp.GetMistralrsIsq(),
		MistralRSPagedAttn:        resp.GetMistralrsPagedAttn(),
		MistralRSPAMemoryFraction: resp.GetMistralrsPaMemoryFraction(),
		MistralRSPAMemoryMB:       resp.GetMistralrsPaMemoryMb(),
	}, nil
}

// ConfigUpdate is a sparse patch sent to UpdateConfig — only non-empty fields
// are applied. Use SetCloudAPIKey to explicitly send an empty key when the
// proxy handles auth.
type ConfigUpdate struct {
	OllamaURL   string
	OpenRuntime string
	OpenModel   string
	// OpenDefaultModel sets llama_server.default_model — the GGUF the managed
	// runtime loads. Distinct from OpenModel so a GGUF pick never clobbers
	// the user's ollama tag.
	OpenDefaultModel      string
	CloudProvider         string
	CloudModel            string
	CloudAPIKey           string
	CloudBaseURL          string
	WatchdogEnabled       string // "" = unchanged, "true"/"false"
	WatchdogEcho          string // "" = unchanged, "true"/"false"
	WatchdogMode          string // "" = unchanged, "challenge-and-justify"/"strict"
	WatchdogChecks        string // "" = unchanged, "-" = empty list, else comma-separated
	WatchdogEscalateAfter string // "" = unchanged, else integer >= 1
	// ElideToolResults is string-encoded to preserve the sparse-patch
	// convention: "" = leave unchanged, "true" / "false" = apply.
	ElideToolResults string
	// LossyToolElision — same encoding as ElideToolResults.
	LossyToolElision string
	// Retention — string-encoded to preserve sparse-patch semantics. Days
	// must parse as non-negative integers; KeepForever is "true" / "false".
	RawRetentionDays       string
	CompactedRetentionDays string
	KeepForever            string
	// CompactionEnabled — sparse-patch bool. "" | "true" | "false".
	CompactionEnabled string
	// ToolElisionOnly — sparse-patch bool. "" | "true" | "false".
	ToolElisionOnly string
	// ToolLoopMaxIterations — sparse-patch int. "" = unchanged, -1 = unlimited.
	ToolLoopMaxIterations string
	// Model taxonomy sparse-patch: ModelTierKey is "<runtime>.<tier>";
	// ModelTierValue is the model id ("-" clears). Empty key = unchanged.
	// The server also accepts the legacy UI compatibility key "embedding.open"
	// for the active runtime's embedding override.
	ModelTierKey   string
	ModelTierValue string
	// Agent lifecycle. Sparse-patch: "" = unchanged, "true" / "false" = apply.
	AgentShutdownOnLastClient string
	// mistral.rs runtime settings (Runtime tab). Sparse-patch: "" = unchanged,
	// "-" clears.
	MistralRSISQ              string
	MistralRSPagedAttn        string
	MistralRSPAMemoryFraction string
	MistralRSPAMemoryMB       string
}

// RuntimeStatus is the provider-neutral model/runtime dashboard snapshot.
type RuntimeStatus struct {
	Models    []RuntimeModel
	Instances []RuntimeInstance
	Endpoints []RuntimeEndpoint
	Logs      []RuntimeLogEntry
}

type RuntimeModel struct {
	ID                 string
	DisplayName        string
	Runtime            string
	Source             string
	Path               string
	Format             string
	Family             string
	Quantization       string
	SizeBytes          int64
	ModifiedAt         time.Time
	DownloadState      string
	DownloadURL        string
	DownloadedBytes    int64
	DownloadTotalBytes int64
	DownloadError      string
	RuntimeState       string
	SupportsChat       bool
	SupportsEmbed      bool
	SupportsTools      bool
	CatalogID          string
	// CatalogSource names the catalog source that issued CatalogID. A catalog
	// id is only meaningful within its source, so callers pass the pair back
	// (via CatalogRef) rather than letting the server guess.
	CatalogSource string
	Active        bool
	// KVBytesPerToken/MaxContextTokens are pre-warmed RAM-estimation
	// numbers embedded by the server (0 = not warmed yet; callers fall
	// back to GetModelRAMEstimate).
	KVBytesPerToken  int64
	MaxContextTokens int64

	// Acquisition is how the model is obtained: AcquisitionDownload (bytes
	// fetched to disk, run by a local runtime) or AcquisitionServe (run on a
	// provider's hardware, reached over the network). Empty from a server
	// predating the field; use Downloadable rather than comparing directly,
	// so that empty keeps meaning "download" as it always did.
	Acquisition string
	// Publisher is who released the model; Kind is what it does
	// ("text-generation", "embedding", …). Empty when the source says nothing.
	Publisher string
	Kind      string
	// Deprecated marks a model its source has retired, and ReplacedBy names
	// the successor. Retired models are filtered out of browse, so these
	// matter for explaining a config-pinned model that has since died.
	Deprecated bool
	ReplacedBy string
	// PriceIn/PriceOut are per-million-token costs in micro-USD for a served
	// model; 0 for a downloadable one, whose cost is hardware not per-token.
	PriceIn  int64
	PriceOut int64
	// ContextLength is the model's window when browse exposes it; 0 =
	// unknown from the list alone.
	ContextLength int64
	// Metadata contains catalog metadata for the model
	Metadata *CatalogMetadata
	// AccountObservations contains per-account observations of this model
	AccountObservations []CatalogAccountObservation
}

// CatalogCapability represents the support status of a model feature
type CatalogCapability int

const (
	CatalogCapabilityUnknown     CatalogCapability = 0
	CatalogCapabilitySupported   CatalogCapability = 1
	CatalogCapabilityUnsupported CatalogCapability = 2
)

// CatalogMetadata contains metadata about a model's capabilities and pricing
type CatalogMetadata struct {
	// DisplayName is the human-readable name of the model
	DisplayName string
	// ContextLength is the model's context window size
	ContextLength int64
	// Chat is the capability for chat/completion functionality
	Chat CatalogCapability
	// Tools is the capability for function/tool calling
	Tools CatalogCapability
	// Vision is the capability for image input
	Vision CatalogCapability
	// Reasoning is the capability for reasoning features
	Reasoning CatalogCapability
	// Aliases are alternative names for the model
	Aliases []string
	// Deprecated marks whether the model has been retired
	Deprecated bool
	// RetirementAt is when the model will be retired (RFC3339 string; empty means unknown)
	RetirementAt string
	// ReplacedBy names the successor model when Deprecated is set
	ReplacedBy string
	// PriceIn is the per-million-token cost in micro-USD for input tokens
	// 0 means known free, absent means unknown
	PriceIn *int64
	// PriceOut is the per-million-token cost in micro-USD for output tokens
	// 0 means known free, absent means unknown
	PriceOut *int64
}

// CatalogAccountObservation contains metadata about a model as observed by a specific account
type CatalogAccountObservation struct {
	// Profile is the account profile that made this observation
	Profile string
	// BaseURL is the endpoint URL used for this observation
	BaseURL string
	// Metadata is the model metadata as observed by this account
	Metadata *CatalogMetadata
}

// CatalogAccountStatus contains credential-free sanitized status for a catalog account
type CatalogAccountStatus struct {
	// Profile is the account profile name
	Profile string
	// Error is the last error encountered (empty means no error)
	Error string
	// RefreshedAt is when the account status was last refreshed (RFC3339 string)
	RefreshedAt string
}

// Acquisition values for RuntimeModel.Acquisition.
const (
	AcquisitionDownload = "download"
	AcquisitionServe    = "serve"
)

// Downloadable reports whether this model is obtained by fetching bytes.
//
// Empty Acquisition counts as downloadable: that is what a server predating
// the field means, and it is what every model was before hosted sources
// existed. Callers gate download affordances on this rather than on the raw
// string so the compatibility case stays in one place.
func (m RuntimeModel) Downloadable() bool {
	return m.Acquisition != AcquisitionServe
}

// Served reports whether this model runs on a provider's hardware.
func (m RuntimeModel) Served() bool { return m.Acquisition == AcquisitionServe }

type RuntimeInstance struct {
	PlannedContextTokens   int
	PlannedContextSource   string
	ConfirmedContextTokens int
	ContextConfirmedAt     time.Time
	ID                     string
	Runtime                string
	ModelID                string
	State                  string
	PID                    int
	Address                string
	Port                   int
	Endpoint               string
	StartedAt              time.Time
	ReadyAt                time.Time
	RestartCount           int
	LastExitCode           int
	LastError              string
	LogPath                string
}

type RuntimeEndpoint struct {
	ID            string
	Kind          string
	DisplayName   string
	BaseURL       string
	Scope         string
	State         string
	ActiveRoles   []string
	Models        []string
	LastCheckedAt time.Time
	LatencyMS     int64
	LastError     string
	AuthState     string
}

type RuntimeLogEntry struct {
	Timestamp time.Time
	Source    string
	Level     string
	RuntimeID string
	ModelID   string
	Message   string
}

type RuntimeLogMsg struct {
	Entry RuntimeLogEntry
	Err   error
}

// ConversationInfo is a persisted conversation summary returned by ListConversations.
type ConversationInfo struct {
	DevWorkDir     string
	ID             string
	Title          string
	ProjectDir     string
	Model          string
	StartedAt      time.Time
	LastTurnAt     time.Time
	TurnCount      int
	Recap          string
	RecapUpdatedAt time.Time
}

// PersistedTurn is one stored role-emission returned by ResumeConversation.
type PersistedTurn struct {
	ID             string
	ConversationID string
	Role           string
	Content        string
	TokensIn       int
	TokensOut      int
	LatencyMs      int
	CreatedAt      time.Time
	ContentJSON    string
}

// ResumeViewportEventKind identifies one progressive viewport-first resume event.
type ResumeViewportEventKind int

const (
	ResumeViewportEventUnspecified ResumeViewportEventKind = iota
	ResumeViewportEventTail
	ResumeViewportEventOlder
	ResumeViewportEventHydrationComplete
	ResumeViewportEventBackfillComplete
)

// ResumeViewportEvent is one tail-first resume page or progress marker. Tail and
// older pages carry chronological turns with StartIndex/TotalTurns describing
// their logical position in the full persisted transcript.
type ResumeViewportEvent struct {
	// MessagesOnly means the host left out tool data because this client did not
	// control the chat when the read began.
	MessagesOnly   bool
	DevWorkDir     string
	Kind           ResumeViewportEventKind
	ConversationID string
	Turns          []PersistedTurn
	StartIndex     int
	TotalTurns     int
	Error          string
}

// ListConversations returns the persisted conversation history.
func (c *Client) ListConversations(ctx context.Context, projectDir string, limit int) ([]ConversationInfo, error) {
	resp, err := c.readAgent().ListConversations(ctx, &proto.ListConversationsRequest{
		ProjectDir: projectDir,
		Limit:      int32(limit),
	})
	if err != nil {
		return nil, err
	}
	out := make([]ConversationInfo, 0, len(resp.GetConversations()))
	for _, c := range resp.GetConversations() {
		out = append(out, ConversationInfo{
			ID:             c.GetId(),
			Title:          c.GetTitle(),
			ProjectDir:     c.GetProjectDir(),
			DevWorkDir:     c.GetDevWorkDir(),
			Model:          c.GetModel(),
			StartedAt:      time.Unix(c.GetStartedAt(), 0),
			LastTurnAt:     time.Unix(c.GetLastTurnAt(), 0),
			TurnCount:      int(c.GetTurnCount()),
			Recap:          c.GetRecap(),
			RecapUpdatedAt: time.Unix(c.GetRecapUpdatedAt(), 0),
		})
	}
	return out, nil
}

// StreamResumeConversationViewportFirst delivers tail-first resume events as
// they arrive. Unlike ResumeConversation, it does not collect the full stream
// before returning data to the caller.
func (c *Client) StreamResumeConversationViewportFirst(ctx context.Context, conversationID string, tailTurns, olderChunkTurns int, handle func(ResumeViewportEvent) error) error {
	if handle == nil {
		return errors.New("resume viewport handler required")
	}
	stream, err := c.readAgent().StreamResumeConversationViewportFirst(ctx, &proto.ResumeConversationViewportFirstRequest{
		ConversationId:  conversationID,
		TailTurns:       int32(tailTurns),
		OlderChunkTurns: int32(olderChunkTurns),
	})
	if err != nil {
		return err
	}
	for {
		ev, err := stream.Recv()
		if errors.Is(err, io.EOF) {
			return nil
		}
		if err != nil {
			return err
		}
		event := resumeViewportEventFromProto(ev)
		if header, err := stream.Header(); err == nil { // already received
			event.MessagesOnly = slices.Equal(header.Get(HistoryAccessMetadata), []string{HistoryMessagesOnly})
		}
		if err := handle(event); err != nil {
			return err
		}
	}
}

func resumeViewportEventFromProto(ev *proto.ResumeConversationViewportFirstEvent) ResumeViewportEvent {
	out := ResumeViewportEvent{DevWorkDir: ev.GetDevWorkDir(),
		Kind:           resumeViewportKindFromProto(ev.GetKind()),
		ConversationID: ev.GetConversationId(),
		StartIndex:     int(ev.GetStartIndex()),
		TotalTurns:     int(ev.GetTotalTurns()),
		Error:          ev.GetError(),
	}
	if turns := ev.GetTurns(); len(turns) > 0 {
		out.Turns = appendPersistedTurns(nil, turns)
	}
	return out
}

func resumeViewportKindFromProto(kind proto.ResumeConversationViewportFirstEvent_Kind) ResumeViewportEventKind {
	switch kind {
	case proto.ResumeConversationViewportFirstEvent_TAIL:
		return ResumeViewportEventTail
	case proto.ResumeConversationViewportFirstEvent_OLDER:
		return ResumeViewportEventOlder
	case proto.ResumeConversationViewportFirstEvent_HYDRATION_COMPLETE:
		return ResumeViewportEventHydrationComplete
	case proto.ResumeConversationViewportFirstEvent_BACKFILL_COMPLETE:
		return ResumeViewportEventBackfillComplete
	default:
		return ResumeViewportEventUnspecified
	}
}

// ResumeConversation loads the turns of a persisted conversation and
// rehydrates the in-memory session store on the agent. It uses the streaming
// resume RPC and collects chunks so callers keep a simple full-transcript API
// without forcing the transport to carry one giant response message.
func (c *Client) ResumeConversation(ctx context.Context, conversationID string) ([]PersistedTurn, error) {
	stream, err := c.readAgent().StreamResumeConversation(ctx, &proto.ResumeConversationRequest{ConversationId: conversationID})
	if err != nil {
		if status.Code(err) == codes.Unimplemented {
			return c.resumeConversationUnary(ctx, conversationID)
		}
		return nil, err
	}
	var out []PersistedTurn
	for {
		chunk, err := stream.Recv()
		if errors.Is(err, io.EOF) {
			return out, nil
		}
		if err != nil {
			if len(out) == 0 && status.Code(err) == codes.Unimplemented {
				return c.resumeConversationUnary(ctx, conversationID)
			}
			return nil, fmt.Errorf("stream resume conversation %s: %w", conversationID, err)
		}
		out = appendPersistedTurns(out, chunk.GetTurns())
	}
}

func (c *Client) resumeConversationUnary(ctx context.Context, conversationID string) ([]PersistedTurn, error) {
	resp, err := c.readAgent().ResumeConversation(ctx, &proto.ResumeConversationRequest{ConversationId: conversationID})
	if err != nil {
		return nil, err
	}
	return appendPersistedTurns(nil, resp.GetTurns()), nil
}

func appendPersistedTurns(out []PersistedTurn, turns []*proto.PersistedTurn) []PersistedTurn {
	for _, t := range turns {
		out = append(out, PersistedTurn{
			ID:             t.GetId(),
			ConversationID: t.GetConversationId(),
			Role:           t.GetRole(),
			Content:        t.GetContent(),
			TokensIn:       int(t.GetTokensIn()),
			TokensOut:      int(t.GetTokensOut()),
			LatencyMs:      int(t.GetLatencyMs()),
			CreatedAt:      time.Unix(t.GetCreatedAt(), 0),
			ContentJSON:    t.GetContentJson(),
		})
	}
	return out
}

// SubAgentInfo is one persisted sub-agent (dispatch) conversation spawned
// under a parent conversation. Enough for the CLI to recreate its chat tab
// (title + granted tools); the transcript is fetched separately by id via
// ResumeConversation.
type SubAgentInfo struct {
	ID           string
	ParentID     string
	Title        string
	GrantedTools []string
	TaskID       string
	TaskStatus   string
}

// ListSubAgents returns the persisted sub-agent conversations spawned under a
// parent conversation, in spawn order. The CLI calls this on resume to reopen
// each sub-agent chat tab, then fetches each transcript via ResumeConversation.
func (c *Client) ListSubAgents(ctx context.Context, parentID string) ([]SubAgentInfo, error) {
	resp, err := c.readAgent().ListSubAgents(ctx, &proto.ListSubAgentsRequest{ParentId: parentID})
	if err != nil {
		return nil, err
	}
	out := make([]SubAgentInfo, 0, len(resp.GetSubagents()))
	for _, sa := range resp.GetSubagents() {
		out = append(out, SubAgentInfo{
			ID:           sa.GetId(),
			ParentID:     sa.GetParentId(),
			Title:        sa.GetTitle(),
			GrantedTools: sa.GetGrantedTools(),
			TaskID:       sa.GetTaskId(),
			TaskStatus:   sa.GetTaskStatus(),
		})
	}
	return out, nil
}

// DismissSubAgent marks a sub-agent conversation dismissed so a resumed CLI
// does not reopen its tab. Best-effort from the caller's side.
func (c *Client) DismissSubAgent(ctx context.Context, conversationID string) error {
	_, err := c.readAgent().DismissSubAgent(ctx, &proto.DismissSubAgentRequest{ConversationId: conversationID})
	return err
}

// ReopenSubAgent persists explicit history-open intent. Transcript reads alone
// deliberately do not change visibility. Reject servers predating this contract.
func (c *Client) ReopenSubAgent(ctx context.Context, conversationID string) error {
	_, err := c.readAgent().ReopenSubAgent(ctx, &proto.ReopenSubAgentRequest{ConversationId: conversationID})
	return err
}

// DeleteConversation removes a persisted conversation.
func (c *Client) DeleteConversation(ctx context.Context, conversationID string) error {
	_, err := c.readAgent().DeleteConversation(ctx, &proto.DeleteConversationRequest{ConversationId: conversationID})
	return err
}

// RenameConversation sets a custom title on a persisted conversation.
func (c *Client) RenameConversation(ctx context.Context, conversationID, title string) error {
	_, err := c.readAgent().RenameConversation(ctx, &proto.RenameConversationRequest{
		ConversationId: conversationID,
		Title:          title,
	})
	return err
}

// GetConversation fetches a single conversation's metadata including its recap.
func (c *Client) GetConversation(ctx context.Context, conversationID string) (ConversationInfo, error) {
	resp, err := c.readAgent().GetConversation(ctx, &proto.GetConversationRequest{ConversationId: conversationID})
	if err != nil {
		return ConversationInfo{}, err
	}
	return ConversationInfo{
		ID:             resp.GetId(),
		Title:          resp.GetTitle(),
		ProjectDir:     resp.GetProjectDir(),
		DevWorkDir:     resp.GetDevWorkDir(),
		Model:          resp.GetModel(),
		StartedAt:      time.Unix(resp.GetStartedAt(), 0),
		LastTurnAt:     time.Unix(resp.GetLastTurnAt(), 0),
		TurnCount:      int(resp.GetTurnCount()),
		Recap:          resp.GetRecap(),
		RecapUpdatedAt: time.Unix(resp.GetRecapUpdatedAt(), 0),
	}, nil
}

// ToolInfo is the registry summary returned by ListTools.
type ToolInfo struct {
	Name        string
	Description string
	Permission  string // "R" | "W" | "X"
	Schema      string // JSON Schema
	Destructive bool   // display-only ⚠ hint (MCP destructiveHint)
}

// ListTools enumerates the agent's registered tools.
func (c *Client) ListTools(ctx context.Context) ([]ToolInfo, error) {
	resp, err := c.readAgent().ListTools(ctx, &proto.ListToolsRequest{})
	if err != nil {
		return nil, err
	}
	out := make([]ToolInfo, 0, len(resp.GetTools()))
	for _, t := range resp.GetTools() {
		out = append(out, ToolInfo{
			Name:        t.GetName(),
			Description: t.GetDescription(),
			Permission:  t.GetPermission(),
			Schema:      t.GetSchema(),
			Destructive: t.GetDestructive(),
		})
	}
	return out, nil
}

// ToolResult mirrors the agent-side Result, shaped for the CLI's renderer.
type ToolResult struct {
	Type      string // "rows" | "text" | "json"
	Text      string
	RowsJSON  string // marshalled []map[string]any
	JSON      string
	Truncated bool
	Note      string
	Error     string
}

// InvokeTool runs the named tool with JSON args.
func (c *Client) InvokeTool(ctx context.Context, name, argsJSON string) (*ToolResult, error) {
	resp, err := c.readAgent().InvokeTool(ctx, &proto.InvokeToolRequest{Name: name, ArgsJson: argsJSON})
	if err != nil {
		return nil, err
	}
	return &ToolResult{
		Type:      resp.GetResultType(),
		Text:      resp.GetText(),
		RowsJSON:  resp.GetRowsJson(),
		JSON:      resp.GetJson(),
		Truncated: resp.GetTruncated(),
		Note:      resp.GetNote(),
		Error:     resp.GetError(),
	}, nil
}

// ContextUsage is the cumulative token usage for a conversation against the
// active model's context-window size.
type ContextUsage struct {
	TokensUsed             int
	ModelMax               int
	Percent                float64
	RawTokens              int
	Compacting             bool
	MessageTokens          int
	SystemTokens           int
	ToolSchemaTokens       int
	OutputReserveTokens    int
	EstimatedRequestTokens int
	ContextWindowKnown     bool

	// UsageSource reports where the accounting came from, so the UI can be
	// honest about precision instead of implying a fresh exact measurement:
	//
	//	"live"         accounting from a turn served by the running agent
	//	"snapshot"     durable cache; survives restarts
	//	"raw_estimate" cold-start storage estimate; a lower bound
	//	"none"         not computed yet — unknown, NOT zero usage
	UsageSource string
	// UsageComputedAt is when the accounting was measured (zero if unknown).
	UsageComputedAt time.Time
	// UsageStale marks a snapshot that predates newer turns, so its numbers
	// are a lower bound on current usage.
	UsageStale bool
}

// Known reports whether the meter has any real reading to show. False means
// "not computed yet" — the UI must not render that as 0 tokens used.
//
// An explicit "none" is the only negative answer. An empty UsageSource is
// treated as known when there are numbers to show, so a client still renders
// correctly against an agent that predates the provenance fields.
func (u *ContextUsage) Known() bool {
	if u == nil {
		return false
	}
	if u.UsageSource == "none" {
		return false
	}
	if u.UsageSource != "" {
		return true
	}
	return u.TokensUsed > 0 || u.EstimatedRequestTokens > 0 || u.RawTokens > 0
}

// Approximate reports whether the reading is a lower bound rather than a
// current, complete measurement.
func (u *ContextUsage) Approximate() bool {
	return u != nil && (u.UsageStale || u.UsageSource == "raw_estimate")
}

// GetContextUsage fetches the live context-window meter for a conversation.
func (c *Client) GetContextUsage(ctx context.Context, conversationID string) (*ContextUsage, error) {
	resp, err := c.readAgent().GetContextUsage(ctx, &proto.GetContextUsageRequest{ConversationId: conversationID})
	if err != nil {
		return nil, err
	}
	return &ContextUsage{
		TokensUsed:             int(resp.GetTokensUsed()),
		ModelMax:               int(resp.GetModelMax()),
		Percent:                resp.GetPercent(),
		RawTokens:              int(resp.GetRawTokens()),
		Compacting:             resp.GetCompacting(),
		MessageTokens:          int(resp.GetMessageTokens()),
		SystemTokens:           int(resp.GetSystemTokens()),
		ToolSchemaTokens:       int(resp.GetToolSchemaTokens()),
		OutputReserveTokens:    int(resp.GetOutputReserveTokens()),
		EstimatedRequestTokens: int(resp.GetEstimatedRequestTokens()),
		ContextWindowKnown:     resp.GetContextWindowKnown(),
		UsageSource:            resp.GetUsageSource(),
		UsageComputedAt:        unixOrZero(resp.GetUsageComputedAt()),
		UsageStale:             resp.GetUsageStale(),
	}, nil
}

// unixOrZero converts unix seconds to a time, mapping 0 to the zero time so
// "unknown" stays distinguishable from the epoch.
func unixOrZero(sec int64) time.Time {
	if sec <= 0 {
		return time.Time{}
	}
	return time.Unix(sec, 0)
}

// ToolCallDetail is the full args + result body for one tool call, fetched
// lazily when the CLI expands a scrollback tool entry. Found reports whether
// the tool_use block was located; Result may be empty when the call is still
// in flight.
type ToolCallDetail struct {
	Found     bool
	ToolName  string
	ArgsJSON  string
	Result    string
	IsError   bool
	StartLine int // 1-based first line of an edit/write (0 = n/a)
}

// GetToolCall fetches the full args and result body for a single tool call in
// a conversation, by tool_use_id. Backs the CLI's expand-on-click of a folded
// scrollback tool entry.
func (c *Client) GetToolCall(ctx context.Context, conversationID, toolUseID string) (*ToolCallDetail, error) {
	resp, err := c.readAgent().GetToolCall(ctx, &proto.GetToolCallRequest{ConversationId: conversationID, ToolUseId: toolUseID})
	if err != nil {
		return nil, err
	}
	return &ToolCallDetail{
		Found:     resp.GetFound(),
		ToolName:  resp.GetToolName(),
		ArgsJSON:  resp.GetArgsJson(),
		Result:    resp.GetResult(),
		IsError:   resp.GetIsError(),
		StartLine: int(resp.GetStartLine()),
	}, nil
}

// CompactionState mirrors GetCompactionStateResponse for the /c viewer.
type CompactionState struct {
	FrozenThrough       int64
	FrozenTurns         int
	LiveTurns           int
	CompactedSegments   int
	RawTokens           int
	SentTokens          int
	ConsolidatedSummary string
	Compacting          bool
}

// ElideContext stubs every tool-result body in the conversation's context up
// to now (the /elide-context command). In-memory and send-view only: stored
// raw turns are untouched and the effect resets on agent restart. Returns
// sent-view token counts before/after and how many results were stubbed.
func (c *Client) ElideContext(ctx context.Context, conversationID string) (pre, post, stubbed int, err error) {
	resp, err := c.readAgent().ElideContext(ctx, &proto.ElideContextRequest{ConversationId: conversationID})
	if err != nil {
		return 0, 0, 0, err
	}
	return int(resp.GetPreTokens()), int(resp.GetPostTokens()), int(resp.GetStubbed()), nil
}

func (c *Client) GetCompactionState(ctx context.Context, conversationID string) (*CompactionState, error) {
	resp, err := c.readAgent().GetCompactionState(ctx, &proto.GetCompactionStateRequest{ConversationId: conversationID})
	if err != nil {
		return nil, err
	}
	return &CompactionState{
		FrozenThrough:       resp.GetFrozenThrough(),
		FrozenTurns:         int(resp.GetFrozenTurns()),
		LiveTurns:           int(resp.GetLiveTurns()),
		CompactedSegments:   int(resp.GetCompactedSegments()),
		RawTokens:           int(resp.GetRawTokens()),
		SentTokens:          int(resp.GetSentTokens()),
		ConsolidatedSummary: resp.GetConsolidatedSummary(),
		Compacting:          resp.GetCompacting(),
	}, nil
}

// SuggestNextPrompt asks the local co-processor for a one-line follow-up the
// user might send next, given the conversation so far. Returns "" on any
// failure — the CLI treats empty as "no suggestion" and hides the ghost text.
func (c *Client) SuggestNextPrompt(ctx context.Context, conversationID string) (string, error) {
	resp, err := c.readAgent().SuggestNextPrompt(ctx, &proto.SuggestNextPromptRequest{ConversationId: conversationID})
	if err != nil {
		return "", err
	}
	return resp.GetSuggestion(), nil
}

// ExportContext returns the full uncapped raw history as a JSON []llm.Message.
func (c *Client) ExportContext(ctx context.Context, conversationID string) (string, error) {
	resp, err := c.readAgent().ExportContext(ctx, &proto.ExportContextRequest{ConversationId: conversationID})
	if err != nil {
		return "", err
	}
	return resp.GetJson(), nil
}

// ExportTrajectoryOptions controls the agent-owned ATIF trajectory bundle export.
type ExportTrajectoryOptions struct {
	ConversationID string
	OutPath        string
	Format         string // infer|directory|zip
	RedactionMode  string // default|none
	IncludeLogs    bool
	Overwrite      bool
}

// ExportTrajectoryEvent is a simplified progress/completion event from the
// streaming ExportTrajectory RPC.
type ExportTrajectoryEvent struct {
	Kind          string // progress|warning|completed|failed
	Phase         string
	Message       string
	Code          string
	OutputPath    string
	ManifestPath  string
	ArtifactCount int
	SubagentCount int
}

// ExportTrajectory streams an agent-owned trajectory bundle export. The CLI
// should use this rather than reading conversations.db or writing bundles.
func (c *Client) ExportTrajectory(ctx context.Context, opts ExportTrajectoryOptions) (<-chan ExportTrajectoryEvent, <-chan error) {
	events := make(chan ExportTrajectoryEvent, 16)
	errs := make(chan error, 1)
	go func() {
		defer close(events)
		defer close(errs)
		stream, err := c.readAgent().ExportTrajectory(ctx, &proto.ExportTrajectoryRequest{
			ConversationId: opts.ConversationID,
			OutPath:        opts.OutPath,
			Format:         opts.Format,
			RedactionMode:  opts.RedactionMode,
			IncludeLogs:    opts.IncludeLogs,
			Overwrite:      opts.Overwrite,
		})
		if err != nil {
			errs <- err
			return
		}
		for {
			ev, err := stream.Recv()
			if errors.Is(err, io.EOF) {
				return
			}
			if err != nil {
				errs <- err
				return
			}
			switch p := ev.GetPayload().(type) {
			case *proto.ExportTrajectoryEvent_Progress:
				events <- ExportTrajectoryEvent{Kind: "progress", Phase: p.Progress.GetPhase(), Message: p.Progress.GetMessage()}
			case *proto.ExportTrajectoryEvent_Warning:
				events <- ExportTrajectoryEvent{Kind: "warning", Code: p.Warning.GetCode(), Message: p.Warning.GetMessage()}
			case *proto.ExportTrajectoryEvent_Completed:
				events <- ExportTrajectoryEvent{Kind: "completed", OutputPath: p.Completed.GetOutputPath(), ManifestPath: p.Completed.GetManifestPath(), ArtifactCount: int(p.Completed.GetArtifactCount()), SubagentCount: int(p.Completed.GetSubagentCount())}
			case *proto.ExportTrajectoryEvent_Failed:
				events <- ExportTrajectoryEvent{Kind: "failed", Code: p.Failed.GetCode(), Message: p.Failed.GetMessage()}
			}
		}
	}()
	return events, errs
}

// ContextTurn is one display-ready turn summary from GetConversationTurns.
type ContextTurn struct {
	ID        string
	Role      string
	Kind      string
	Preview   string
	Body      string
	Truncated bool
	EstTokens int
	// Tool metadata from the turn's first tool block (see ContextTurn proto):
	// lets the /c viewer reuse the main chat's rich tool renderers.
	ToolName   string // tool_use turns: the tool's name
	ToolUseID  string // tool_use turns: the call's correlation id
	ToolArgs   string // tool_use turns: input JSON, capped at 4 KB
	ToolUseRef string // tool_result turns: originating call's id
	// ToolStartLine (tool_result turns): 1-based first line of an edit/write
	// in the target file, recorded at execute time. 0 = not applicable.
	ToolStartLine int
}

// GetConversationTurns returns side-effect-free turn summaries for the /c viewer.
func (c *Client) GetConversationTurns(ctx context.Context, conversationID string) ([]ContextTurn, error) {
	resp, err := c.readAgent().GetConversationTurns(ctx, &proto.GetConversationTurnsRequest{ConversationId: conversationID})
	if err != nil {
		return nil, err
	}
	out := make([]ContextTurn, 0, len(resp.GetTurns()))
	for _, t := range resp.GetTurns() {
		out = append(out, ContextTurn{
			ID:            t.GetId(),
			Role:          t.GetRole(),
			Kind:          t.GetKind(),
			Preview:       t.GetPreview(),
			Body:          t.GetBody(),
			Truncated:     t.GetTruncated(),
			EstTokens:     int(t.GetEstTokens()),
			ToolName:      t.GetToolName(),
			ToolUseID:     t.GetToolUseId(),
			ToolArgs:      t.GetToolArgs(),
			ToolUseRef:    t.GetToolUseRef(),
			ToolStartLine: int(t.GetToolStartLine()),
		})
	}
	return out, nil
}

// Proposal is the set of turn IDs proposed for deletion and the model's rationale.
type Proposal struct {
	DeleteIDs []string
	Rationale string
}

// ProposeContextEdit asks the agent to analyse a conversation and propose turns
// to delete based on the given instruction. Read-only — no turns are deleted.
func (c *Client) ProposeContextEdit(ctx context.Context, conversationID, instruction string) (Proposal, error) {
	resp, err := c.readAgent().ProposeContextEdit(ctx, &proto.ProposeContextEditRequest{
		ConversationId: conversationID, Instruction: instruction,
	})
	if err != nil {
		return Proposal{}, err
	}
	return Proposal{DeleteIDs: resp.GetDeleteIds(), Rationale: resp.GetRationale()}, nil
}

// ExportedImage is one image attachment exported from the live agent's
// in-memory store.
type ExportedImage struct {
	Found     bool
	MediaType string
	Data      []byte
}

// ExportImage returns the raw bytes for an image the user attached to a live
// conversation. Found is false when the attachment is no longer present (for
// example after an agent restart) or the ID is unknown. Pass an empty
// conversationID to search all live conversations; that succeeds only when the
// image ID is unique across the live in-memory store.
func (c *Client) ExportImage(ctx context.Context, conversationID, imageID string) (ExportedImage, error) {
	resp, err := c.readAgent().ExportImage(ctx, &proto.ExportImageRequest{
		ConversationId: conversationID,
		ImageId:        imageID,
	})
	if err != nil {
		return ExportedImage{}, err
	}
	return ExportedImage{
		Found:     resp.GetFound(),
		MediaType: resp.GetMediaType(),
		Data:      resp.GetData(),
	}, nil
}

// DeleteConversationTurns hard-deletes the named turns from a conversation and
// returns the number of turns deleted.
func (c *Client) DeleteConversationTurns(ctx context.Context, conversationID string, ids []string) (int, error) {
	resp, err := c.readAgent().DeleteConversationTurns(ctx, &proto.DeleteConversationTurnsRequest{
		ConversationId: conversationID, TurnId: ids,
	})
	if err != nil {
		return 0, err
	}
	return int(resp.GetDeleted()), nil
}

func (c *Client) GetRuntimeStatus(ctx context.Context) (*RuntimeStatus, error) {
	resp, err := c.readAgent().GetRuntimeStatus(ctx, &proto.GetRuntimeStatusRequest{})
	if err != nil {
		return nil, err
	}
	return &RuntimeStatus{
		Models:    mapRuntimeModels(resp.GetModels()),
		Instances: mapRuntimeInstances(resp.GetInstances()),
		Endpoints: mapRuntimeEndpoints(resp.GetEndpoints()),
		Logs:      mapRuntimeLogs(resp.GetLogs()),
	}, nil
}

// RuntimeModelCatalog is the full downloadable-model catalog: locally
// enrolled models, the hardcoded llama-server catalog, and (when the
// online catalog manager is attached server-side) Ollama's public
// library. CatalogUpdatedAt is zero when no online fetch has ever
// succeeded.
type RuntimeModelCatalog struct {
	Models               []RuntimeModel
	CatalogAccountStatus []CatalogAccountStatus
	CatalogUpdatedAt     time.Time
	// SystemRAMBytes is the server machine's total physical memory,
	// for rendering fit verdicts against embedded estimates. 0 when
	// the platform probe failed.
	SystemRAMBytes int64
	// RecommendedOpenModels maps each capability tier to the curated
	// open model the server recommends for this machine's RAM, keyed by
	// the stable inventory id "llama_server:catalog:<bareID>". Empty when
	// the curated catalog failed to load. The setup wizard autofills its
	// open tier picks from this so every pick is gate-compatible.
	RecommendedOpenModels map[string]string
	// HardwareOK reports that both server-side hardware probes (system
	// RAM and memory topology) succeeded; false for an older server that
	// predates the topology fields. Hardware carries the probed
	// topology. See HardwareTopology.
	HardwareOK bool
	Hardware   HardwareTopology
}

func (c *Client) ListRuntimeModelsForProfile(ctx context.Context, profileName string) (RuntimeModelCatalog, error) {
	resp, err := c.readAgent().ListRuntimeModels(ctx, &proto.ListRuntimeModelsRequest{ProfileName: profileName})
	if err != nil {
		return RuntimeModelCatalog{}, err
	}
	out := RuntimeModelCatalog{
		Models:                mapRuntimeModels(resp.GetModels()),
		CatalogAccountStatus:  mapCatalogAccountStatus(resp.GetCatalogAccountStatus()),
		SystemRAMBytes:        resp.GetSystemRamBytes(),
		RecommendedOpenModels: resp.GetRecommendedOpenModels(),
		HardwareOK:            resp.GetHardwareOk(),
		Hardware:              mapHardwareTopology(resp),
	}
	if s := resp.GetCatalogUpdatedAt(); s != "" {
		if t, terr := time.Parse(time.RFC3339, s); terr == nil {
			out.CatalogUpdatedAt = t
		}
	}
	return out, nil
}

func (c *Client) ListRuntimeModels(ctx context.Context) (RuntimeModelCatalog, error) {
	return c.ListRuntimeModelsForProfile(ctx, "")
}

func (c *Client) ListRuntimeEndpoints(ctx context.Context) ([]RuntimeEndpoint, error) {
	resp, err := c.readAgent().ListRuntimeEndpoints(ctx, &proto.ListRuntimeEndpointsRequest{})
	if err != nil {
		return nil, err
	}
	return mapRuntimeEndpoints(resp.GetEndpoints()), nil
}

func (c *Client) StartRuntimeModel(ctx context.Context, runtimeName, modelID string) (*RuntimeInstance, error) {
	resp, err := c.readAgent().StartRuntimeModel(ctx, &proto.StartRuntimeModelRequest{
		Runtime: runtimeName,
		ModelId: modelID,
	})
	if err != nil {
		return nil, err
	}
	if !resp.GetOk() {
		return nil, fmt.Errorf("%s", resp.GetError())
	}
	instance := mapRuntimeInstance(resp.GetInstance())
	return &instance, nil
}

func (c *Client) StopRuntimeModel(ctx context.Context, instanceID string) error {
	resp, err := c.readAgent().StopRuntimeModel(ctx, &proto.StopRuntimeModelRequest{InstanceId: instanceID})
	if err != nil {
		return err
	}
	if !resp.GetOk() {
		return fmt.Errorf("%s", resp.GetError())
	}
	return nil
}

func (c *Client) RestartRuntime(ctx context.Context, instanceID, runtimeName, modelID string) (*RuntimeInstance, error) {
	resp, err := c.readAgent().RestartRuntime(ctx, &proto.RestartRuntimeRequest{
		InstanceId: instanceID,
		Runtime:    runtimeName,
		ModelId:    modelID,
	})
	if err != nil {
		return nil, err
	}
	if !resp.GetOk() {
		return nil, fmt.Errorf("%s", resp.GetError())
	}
	instance := mapRuntimeInstance(resp.GetInstance())
	return &instance, nil
}

// CatalogRef identifies an online-catalog model: the source that issued the
// id, plus the id. Both halves travel together because an id only means
// something within its source ("qwen2.5-coder:7b" is an Ollama name). Build
// one with CatalogRefOf from the browse entry the user picked.
//
// File optionally names one specific quant variant file within the entry
// (e.g. "Model-UD-Q8_K_XL-00001-of-00002.gguf"), overriding the server's
// default-quant pick. For a sharded quant, any shard of the group names the
// group. Zero File keeps the default pick.
type CatalogRef struct {
	Source string
	ID     string
	File   string
}

// CatalogRefOf returns the catalog ref for a browse entry, or the zero ref
// when the entry is not catalog-backed (a curated or on-disk model).
func CatalogRefOf(m RuntimeModel) CatalogRef {
	return CatalogRef{Source: m.CatalogSource, ID: m.CatalogID}
}

// Empty reports whether the ref names no catalog model at all.
func (r CatalogRef) Empty() bool { return r.ID == "" }

// String renders the ref as "source/id", or a bare id when the source is
// unknown. Stable enough to use as a cache key: two ids that are equal but
// come from different sources render differently, because they are different
// models.
func (r CatalogRef) String() string {
	if r.Source == "" {
		return r.ID
	}
	return r.Source + "/" + r.ID
}

// DownloadRuntimeModel starts (or resumes) a model download. ref is only
// needed for online-catalog entries that aren't enrolled with the runtime
// manager yet (e.g. "qwen2.5-coder:7b" or a bare family name, which the
// server defaults to the :latest tag); pass the zero CatalogRef for
// already-enrolled models.
func (c *Client) DownloadRuntimeModel(ctx context.Context, runtimeName, modelID string, ref CatalogRef) (*RuntimeModel, error) {
	resp, err := c.readAgent().DownloadRuntimeModel(ctx, &proto.DownloadRuntimeModelRequest{
		Runtime:       runtimeName,
		ModelId:       modelID,
		CatalogId:     ref.ID,
		CatalogSource: ref.Source,
		File:          ref.File,
	})
	if err != nil {
		return nil, err
	}
	if !resp.GetOk() {
		return nil, fmt.Errorf("%s", resp.GetError())
	}
	model := mapRuntimeModel(resp.GetModel())
	return &model, nil
}

func (c *Client) CancelRuntimeModelDownload(ctx context.Context, runtimeName, modelID string) (*RuntimeModel, error) {
	resp, err := c.readAgent().CancelRuntimeModelDownload(ctx, &proto.CancelRuntimeModelDownloadRequest{
		Runtime: runtimeName,
		ModelId: modelID,
	})
	if err != nil {
		return nil, err
	}
	if !resp.GetOk() {
		return nil, fmt.Errorf("%s", resp.GetError())
	}
	model := mapRuntimeModel(resp.GetModel())
	return &model, nil
}

func (c *Client) DeleteRuntimeModel(ctx context.Context, runtimeName, modelID string) error {
	resp, err := c.readAgent().DeleteRuntimeModel(ctx, &proto.DeleteRuntimeModelRequest{
		Runtime: runtimeName,
		ModelId: modelID,
	})
	if err != nil {
		return err
	}
	if !resp.GetOk() {
		return fmt.Errorf("%s", resp.GetError())
	}
	return nil
}

func (c *Client) StreamRuntimeLogs(ctx context.Context, tail int, source string) (<-chan RuntimeLogMsg, error) {
	stream, err := c.readAgent().StreamRuntimeLogs(ctx, &proto.StreamRuntimeLogsRequest{
		Tail:   int32(tail),
		Source: source,
	})
	if err != nil {
		return nil, err
	}
	out := make(chan RuntimeLogMsg, 16)
	go func() {
		defer close(out)
		for {
			entry, err := stream.Recv()
			if errors.Is(err, io.EOF) {
				return
			}
			if err != nil {
				out <- RuntimeLogMsg{Err: err}
				return
			}
			out <- RuntimeLogMsg{Entry: mapRuntimeLog(entry)}
		}
	}()
	return out, nil
}

// AgentEvent is one item from the standing server->client SubscribeEvents
// stream. Exactly one of the typed fields is populated per event (the rest are
// zero / nil). Err is set if the stream itself failed and is the terminal
// event on this channel.
type AgentEvent struct {
	Mode              string                 // populated by PermissionModeChanged events
	OpenRuntimeStatus *OpenRuntimeStatus     // populated by OpenRuntimeStatusChanged events
	ConfigChanged     *ConfigChanged         // populated by ConfigChanged events
	SessionProfile    *SessionProfileChanged // populated by SessionProfileChanged events
	Err               error
}

// ConfigChanged mirrors proto.ConfigChanged in the client SDK.
type ConfigChanged struct {
	Field string
	Value string
}

// SessionProfileChanged mirrors proto.SessionProfileChanged in the client SDK.
// ConversationID scopes the change — clients update their footer chip only when
// it matches their active conversation. Profile is "" / "default" for the
// unrestricted posture, or a named profile such as "plan".
type SessionProfileChanged struct {
	ConversationID string
	Profile        string
}

// OpenRuntimeStatus mirrors proto.OpenRuntimeStatus in the client SDK.
// Ok=true means the runtime is ready; ok=false + Missing tells the CLI what
// recovery flow to offer (install, model picker). SuggestedCommand is the
// shell command that would resolve Missing (e.g. "brew install llama.cpp").
type OpenRuntimeStatus struct {
	Ok               bool
	Runtime          string
	Missing          string
	Message          string
	SuggestedCommand string
	BinaryPath       string
	DefaultModel     string
	// Downloading is true when the runtime is not ready ONLY because its
	// default model is actively downloading. Distinct chip state from Missing:
	// the CLI renders "o: downloading" with no F1 prompt.
	Downloading bool
}

// SubscribeEvents opens the standing server->client event stream and returns a
// channel of agent events. The client holds this open for its whole session
// so the agent can push state changes instead of the client polling. The
// channel closes when the stream ends (server shutdown / disconnect).
func (c *Client) SubscribeEvents(ctx context.Context) (<-chan AgentEvent, error) {
	// Open the initial stream synchronously so callers get an error at
	// setup time if the very first attempt fails. Subsequent stream
	// errors during the drain loop route through the reconnect path.
	c.connMu.Lock()
	agent := c.agent
	failedConn := c.conn
	c.connMu.Unlock()
	stream, err := agent.SubscribeEvents(ctx, &proto.SubscribeEventsRequest{})
	if err != nil {
		return nil, err
	}
	out := make(chan AgentEvent, 8)
	go c.drainSubscribeEvents(ctx, stream, out, failedConn)
	return out, nil
}

// drainSubscribeEvents runs the event-drain loop for the whole client
// lifetime. On a transport error (server crash mid-stream) it waits for
// the background reconnect goroutine to restore the connection and then
// re-opens the SubscribeEvents stream. Only permanent failures (context
// cancelled, terminal ConnStateFailed, or a non-Unavailable RPC error)
// close the channel.
func (c *Client) drainSubscribeEvents(ctx context.Context, stream proto.Agent_SubscribeEventsClient, out chan<- AgentEvent, failedConn *grpcConn) {
	defer close(out)
	recoverTransport := func() error {
		if c.pinned != nil {
			return c.reconnectPinnedTransport(ctx, failedConn)
		}
		return c.reconnect(ctx)
	}
	for {
		if stream == nil {
			// Re-open after a reconnect. If reconnect ultimately
			// failed, currentState() will be Failed and we bail here.
			if c.currentState() == ConnStateFailed {
				out <- AgentEvent{Err: fmt.Errorf("agentclient: reconnect failed; event stream terminated")}
				return
			}
			c.connMu.Lock()
			agent := c.agent
			failedConn = c.conn
			c.connMu.Unlock()
			s, err := agent.SubscribeEvents(ctx, &proto.SubscribeEventsRequest{})
			if err != nil {
				if isUnavailable(err) || (c.pinned != nil && pinnedTransportLost(err, failedConn)) {
					// Still bad — trigger a reconnect and try again.
					if rErr := recoverTransport(); rErr != nil {
						out <- AgentEvent{Err: rErr}
						return
					}
					continue
				}
				out <- AgentEvent{Err: err}
				return
			}
			stream = s
		}
		ev, err := stream.Recv()
		if errors.Is(err, io.EOF) {
			return
		}
		if err != nil {
			if ctx.Err() != nil {
				return
			}
			if isUnavailable(err) || (c.pinned != nil && pinnedTransportLost(err, failedConn)) {
				// Server death mid-stream. Ask the reconnector to
				// bring us back and loop to re-open the stream.
				stream = nil
				if rErr := recoverTransport(); rErr != nil {
					out <- AgentEvent{Err: rErr}
					return
				}
				continue
			}
			out <- AgentEvent{Err: err}
			return
		}
		if pm := ev.GetPermissionModeChanged(); pm != nil {
			out <- AgentEvent{Mode: pm.GetMode()}
			continue
		}
		if lr := ev.GetOpenRuntimeStatusChanged(); lr != nil {
			out <- AgentEvent{OpenRuntimeStatus: openRuntimeStatusFromProto(lr.GetStatus())}
			continue
		}
		if cc := ev.GetConfigChanged(); cc != nil {
			out <- AgentEvent{ConfigChanged: &ConfigChanged{Field: cc.GetField(), Value: cc.GetValue()}}
			continue
		}
		if sp := ev.GetSessionProfileChanged(); sp != nil {
			out <- AgentEvent{SessionProfile: &SessionProfileChanged{
				ConversationID: sp.GetConversationId(),
				Profile:        sp.GetProfile(),
			}}
			continue
		}
		// Unknown event types are silently dropped — clients that don't
		// recognise them should not error on forward-compat additions.
	}
}

// openRuntimeStatusFromProto converts the wire proto into the client-side
// struct. Nil-safe so callers can invoke unconditionally.
func openRuntimeStatusFromProto(p *proto.OpenRuntimeStatus) *OpenRuntimeStatus {
	if p == nil {
		return nil
	}
	return &OpenRuntimeStatus{
		Ok:               p.GetOk(),
		Runtime:          p.GetRuntime(),
		Missing:          p.GetMissing(),
		Message:          p.GetMessage(),
		SuggestedCommand: p.GetSuggestedCommand(),
		BinaryPath:       p.GetBinaryPath(),
		DefaultModel:     p.GetDefaultModel(),
		Downloading:      p.GetDownloading(),
	}
}

// InstallProgress is one frame from an InstallOpenRuntime stream. Frames
// with Done=false carry a Line of subprocess output. The stream terminates
// with a single Done=true frame carrying Ok+Error (Err populated only when
// the stream itself failed, distinct from a subprocess non-zero exit).
type InstallProgress struct {
	Line  string
	Done  bool
	Ok    bool
	Error string
	Err   error
}

// RegenProgress is one frame of a RegenerateContext stream. Err carries a
// transport-level failure; Error carries a server-reported one.
type RegenProgress struct {
	Line       string
	Done       bool
	Ok         bool
	Error      string
	PreTokens  int
	PostTokens int
	Err        error
}

// RegenerateContext runs compaction to completion on the server, streaming
// progress. incremental=false clears the derived state first (full rebuild
// from raw turns); incremental=true digests only the current backlog and
// keeps existing summaries (/compact). The returned channel closes after the
// terminal (Done) frame.
func (c *Client) RegenerateContext(ctx context.Context, conversationID string, incremental bool) (<-chan RegenProgress, error) {
	return c.regenContextStream(ctx, &proto.RegenerateContextRequest{ConversationId: conversationID, Incremental: incremental})
}

// ClearCompactedContext drops the conversation's derived compaction state
// without re-summarizing, so the next send-view is the full raw turn history
// (/clear-compacted-context — recovery when the compacted layer is bad). Same
// streaming contract as RegenerateContext.
func (c *Client) ClearCompactedContext(ctx context.Context, conversationID string) (<-chan RegenProgress, error) {
	return c.regenContextStream(ctx, &proto.RegenerateContextRequest{ConversationId: conversationID, ClearOnly: true})
}

func (c *Client) regenContextStream(ctx context.Context, req *proto.RegenerateContextRequest) (<-chan RegenProgress, error) {
	stream, err := c.readAgent().RegenerateContext(ctx, req)
	if err != nil {
		return nil, err
	}
	out := make(chan RegenProgress, 8)
	go func() {
		defer close(out)
		for {
			frame, err := stream.Recv()
			if errors.Is(err, io.EOF) {
				return
			}
			if err != nil {
				out <- RegenProgress{Err: err}
				return
			}
			out <- RegenProgress{
				Line:       frame.GetLine(),
				Done:       frame.GetDone(),
				Ok:         frame.GetOk(),
				Error:      frame.GetError(),
				PreTokens:  int(frame.GetPreTokens()),
				PostTokens: int(frame.GetPostTokens()),
			}
			if frame.GetDone() {
				return
			}
		}
	}()
	return out, nil
}

// GetOpenRuntimeStatus fetches the local-runtime detection snapshot. When
// runtime is empty, the server reports against its currently-selected
// runtime (used by the CLI startup fetch that renders the chip). When
// runtime is set explicitly ("ollama" | "llama_server"), the server probes
// THAT runtime — used by the settings-page gate to check whether a switch
// is safe before dispatching UpdateConfig.
func (c *Client) GetOpenRuntimeStatus(ctx context.Context, runtime string) (*OpenRuntimeStatus, error) {
	resp, err := c.readAgent().GetOpenRuntimeStatus(ctx, &proto.GetOpenRuntimeStatusRequest{Runtime: runtime})
	if err != nil {
		return nil, err
	}
	return openRuntimeStatusFromProto(resp.GetStatus()), nil
}

// CatalogRefreshResult carries the outcome of a RefreshOnlineCatalog
// call. On success, Err is nil and UpdatedAt names the fresh fetch
// time. On failure, Err is set and UpdatedAt reflects the last
// SUCCESSFUL fetch so the CLI can still render staleness.
type CatalogRefreshResult struct {
	UpdatedAt  time.Time
	ModelCount int
	Err        error
}

// RefreshOnlineCatalog forces a fresh fetch of the model catalog from
// Ollama's public library. Blocks until the fetch completes so callers
// (typically the CLI dashboard's "R" refresh key) can update their
// timestamp display immediately on return.
func (c *Client) RefreshOnlineCatalog(ctx context.Context) CatalogRefreshResult {
	resp, err := c.readAgent().RefreshOnlineCatalog(ctx, &proto.RefreshOnlineCatalogRequest{})
	if err != nil {
		return CatalogRefreshResult{Err: err}
	}
	out := CatalogRefreshResult{ModelCount: int(resp.GetModelCount())}
	if s := resp.GetCatalogUpdatedAt(); s != "" {
		if t, terr := time.Parse(time.RFC3339, s); terr == nil {
			out.UpdatedAt = t
		}
	}
	if s := resp.GetError(); s != "" {
		out.Err = fmt.Errorf("%s", s)
	}
	return out
}

// InstalledOpenModel is one model reported by the active open-runtime
// engine's own listing (e.g. ollama's /api/tags) — models the engine
// can serve directly, as opposed to the runtime manager's GGUF
// inventory.
type InstalledOpenModel struct {
	Name       string
	SizeBytes  int64
	ModifiedAt string
}

// ListModels returns the active open runtime engine's installed
// models. For the ollama runtime this is the daemon's /api/tags list.
func (c *Client) ListModels(ctx context.Context) ([]InstalledOpenModel, error) {
	resp, err := c.readAgent().ListModels(ctx, &proto.ListModelsRequest{})
	if err != nil {
		return nil, err
	}
	out := make([]InstalledOpenModel, 0, len(resp.GetModels()))
	for _, m := range resp.GetModels() {
		out = append(out, InstalledOpenModel{
			Name:       m.GetName(),
			SizeBytes:  m.GetSize(),
			ModifiedAt: m.GetModifiedAt(),
		})
	}
	return out, nil
}

// ModelRAMEstimate carries the numbers needed to predict a model's
// runtime memory: total(ctx) ~= WeightsBytes + ctx*KVBytesPerToken +
// overhead. SystemRAMBytes lets the caller render a fit verdict
// without a second RPC; 0 means the platform probe failed.
type ModelRAMEstimate struct {
	WeightsBytes     int64
	KVBytesPerToken  int64
	MaxContextTokens int64
	Architecture     string
	SystemRAMBytes   int64
	Err              error
}

// GetModelRAMEstimate resolves RAM-estimation numbers for either an
// online catalog entry (ref, "name:tag" or bare family) or a model in
// the local inventory (runtime + modelID, with the zero ref). Estimate
// failures come back in Err with SystemRAMBytes still populated;
// transport failures also land in Err.
func (c *Client) GetModelRAMEstimate(ctx context.Context, ref CatalogRef, runtime, modelID string) ModelRAMEstimate {
	resp, err := c.readAgent().GetModelRAMEstimate(ctx, &proto.GetModelRAMEstimateRequest{
		CatalogId:     ref.ID,
		CatalogSource: ref.Source,
		Runtime:       runtime,
		ModelId:       modelID,
	})
	if err != nil {
		return ModelRAMEstimate{Err: err}
	}
	out := ModelRAMEstimate{
		WeightsBytes:     resp.GetWeightsBytes(),
		KVBytesPerToken:  resp.GetKvBytesPerToken(),
		MaxContextTokens: resp.GetMaxContextTokens(),
		Architecture:     resp.GetArchitecture(),
		SystemRAMBytes:   resp.GetSystemRamBytes(),
	}
	if s := resp.GetError(); s != "" {
		out.Err = fmt.Errorf("%s", s)
	}
	return out
}

// InstallOpenRuntime opens the InstallOpenRuntime streaming RPC for the
// given runtime and returns a channel of progress frames. The channel closes
// after the terminal Done=true frame (or after a stream error). Cancelling
// ctx kills the install subprocess server-side.
func (c *Client) InstallOpenRuntime(ctx context.Context, runtime string) (<-chan InstallProgress, error) {
	stream, err := c.readAgent().InstallOpenRuntime(ctx, &proto.InstallOpenRuntimeRequest{Runtime: runtime})
	if err != nil {
		return nil, err
	}
	out := make(chan InstallProgress, 8)
	go func() {
		defer close(out)
		for {
			frame, err := stream.Recv()
			if errors.Is(err, io.EOF) {
				return
			}
			if err != nil {
				out <- InstallProgress{Err: err}
				return
			}
			out <- InstallProgress{
				Line:  frame.GetLine(),
				Done:  frame.GetDone(),
				Ok:    frame.GetOk(),
				Error: frame.GetError(),
			}
			if frame.GetDone() {
				return
			}
		}
	}()
	return out, nil
}

// UpdateConfig sends a runtime config patch. Returns the agent's confirmation
// summary line (e.g. "updated: [local_model=qwen3-coder, cloud=anthropic/...]").
func (c *Client) UpdateConfig(ctx context.Context, u ConfigUpdate) (string, error) {
	c.connMu.Lock()
	ag := c.agent
	c.connMu.Unlock()
	if ag == nil {
		return "", errors.New("agent client is not connected")
	}
	resp, err := ag.UpdateConfig(ctx, &proto.UpdateConfigRequest{
		OllamaUrl:                 u.OllamaURL,
		OpenRuntime:               u.OpenRuntime,
		OpenModel:                 u.OpenModel,
		OpenDefaultModel:          u.OpenDefaultModel,
		CloudProvider:             u.CloudProvider,
		CloudModel:                u.CloudModel,
		CloudApiKey:               u.CloudAPIKey,
		CloudBaseUrl:              u.CloudBaseURL,
		WatchdogEnabled:           u.WatchdogEnabled,
		WatchdogEcho:              u.WatchdogEcho,
		WatchdogMode:              u.WatchdogMode,
		WatchdogChecks:            u.WatchdogChecks,
		WatchdogEscalateAfter:     u.WatchdogEscalateAfter,
		ElideToolResults:          u.ElideToolResults,
		LossyToolElision:          u.LossyToolElision,
		RawRetentionDays:          u.RawRetentionDays,
		CompactedRetentionDays:    u.CompactedRetentionDays,
		KeepForever:               u.KeepForever,
		CompactionEnabled:         u.CompactionEnabled,
		ToolElisionOnly:           u.ToolElisionOnly,
		ToolLoopMaxIterations:     u.ToolLoopMaxIterations,
		ModelTierKey:              u.ModelTierKey,
		ModelTierValue:            u.ModelTierValue,
		AgentShutdownOnLastClient: u.AgentShutdownOnLastClient,
		MistralrsIsq:              u.MistralRSISQ,
		MistralrsPagedAttn:        u.MistralRSPagedAttn,
		MistralrsPaMemoryFraction: u.MistralRSPAMemoryFraction,
		MistralrsPaMemoryMb:       u.MistralRSPAMemoryMB,
	})
	if err != nil {
		return "", err
	}
	if !resp.GetSuccess() {
		return "", fmt.Errorf("%s", resp.GetMessage())
	}
	return resp.GetMessage(), nil
}

func (c *Client) ShutdownAgent(ctx context.Context, reason string) error {
	resp, err := c.RequestShutdown(ctx, reason)
	if err != nil {
		// Transport errors can contain credentials or provider output.
		return errors.New("agent shutdown request failed; replacement not authorized")
	}
	if !resp.GetAccepted() {
		return errors.New("agent shutdown rejected; replacement not authorized")
	}
	if !ShutdownSucceeded(resp) {
		return ErrShutdownIncomplete
	}
	return nil
}

func mapRuntimeModels(models []*proto.RuntimeModel) []RuntimeModel {
	out := make([]RuntimeModel, 0, len(models))
	for _, model := range models {
		out = append(out, mapRuntimeModel(model))
	}
	return out
}

func mapRuntimeModel(model *proto.RuntimeModel) RuntimeModel {
	if model == nil {
		return RuntimeModel{}
	}
	return RuntimeModel{
		ID:                  model.GetId(),
		DisplayName:         model.GetDisplayName(),
		Runtime:             model.GetRuntime(),
		Source:              model.GetSource(),
		Path:                model.GetPath(),
		Format:              model.GetFormat(),
		Family:              model.GetFamily(),
		Quantization:        model.GetQuantization(),
		SizeBytes:           model.GetSizeBytes(),
		ModifiedAt:          parseRuntimeTime(model.GetModifiedAt()),
		DownloadState:       model.GetDownloadState(),
		DownloadURL:         model.GetDownloadUrl(),
		DownloadedBytes:     model.GetDownloadedBytes(),
		DownloadTotalBytes:  model.GetDownloadTotalBytes(),
		DownloadError:       model.GetDownloadError(),
		RuntimeState:        model.GetRuntimeState(),
		SupportsChat:        model.GetSupportsChat(),
		SupportsEmbed:       model.GetSupportsEmbed(),
		SupportsTools:       model.GetSupportsTools(),
		Active:              model.GetActive(),
		CatalogID:           model.GetCatalogId(),
		CatalogSource:       model.GetCatalogSource(),
		KVBytesPerToken:     model.GetKvBytesPerToken(),
		MaxContextTokens:    model.GetMaxContextTokens(),
		Acquisition:         model.GetAcquisition(),
		Publisher:           model.GetPublisher(),
		Kind:                model.GetKind(),
		Deprecated:          model.GetDeprecated(),
		ReplacedBy:          model.GetReplacedBy(),
		PriceIn:             model.GetPriceIn(),
		PriceOut:            model.GetPriceOut(),
		ContextLength:       model.GetContextLength(),
		Metadata:            catalogMetadataFromProto(model.GetMetadata()),
		AccountObservations: mapCatalogAccountObservations(model.GetAccountObservations()),
	}
}

func mapRuntimeInstances(instances []*proto.RuntimeInstance) []RuntimeInstance {
	out := make([]RuntimeInstance, 0, len(instances))
	for _, instance := range instances {
		out = append(out, mapRuntimeInstance(instance))
	}
	return out
}

func mapRuntimeInstance(instance *proto.RuntimeInstance) RuntimeInstance {
	if instance == nil {
		return RuntimeInstance{}
	}
	return RuntimeInstance{
		PlannedContextTokens:   int(instance.GetPlannedContextTokens()),
		PlannedContextSource:   instance.GetPlannedContextSource(),
		ConfirmedContextTokens: int(instance.GetConfirmedContextTokens()),
		ContextConfirmedAt:     parseRuntimeTime(instance.GetContextConfirmedAt()),
		ID:                     instance.GetId(),
		Runtime:                instance.GetRuntime(),
		ModelID:                instance.GetModelId(),
		State:                  instance.GetState(),
		PID:                    int(instance.GetPid()),
		Address:                instance.GetAddress(),
		Port:                   int(instance.GetPort()),
		Endpoint:               instance.GetEndpoint(),
		StartedAt:              parseRuntimeTime(instance.GetStartedAt()),
		ReadyAt:                parseRuntimeTime(instance.GetReadyAt()),
		RestartCount:           int(instance.GetRestartCount()),
		LastExitCode:           int(instance.GetLastExitCode()),
		LastError:              instance.GetLastError(),
		LogPath:                instance.GetLogPath(),
	}
}

func mapRuntimeEndpoints(endpoints []*proto.RuntimeEndpoint) []RuntimeEndpoint {
	out := make([]RuntimeEndpoint, 0, len(endpoints))
	for _, endpoint := range endpoints {
		out = append(out, RuntimeEndpoint{
			ID:            endpoint.GetId(),
			Kind:          endpoint.GetKind(),
			DisplayName:   endpoint.GetDisplayName(),
			BaseURL:       endpoint.GetBaseUrl(),
			Scope:         endpoint.GetScope(),
			State:         endpoint.GetState(),
			ActiveRoles:   append([]string(nil), endpoint.GetActiveRoles()...),
			Models:        append([]string(nil), endpoint.GetModels()...),
			LastCheckedAt: parseRuntimeTime(endpoint.GetLastCheckedAt()),
			LatencyMS:     endpoint.GetLatencyMs(),
			LastError:     endpoint.GetLastError(),
			AuthState:     endpoint.GetAuthState(),
		})
	}
	return out
}

func mapRuntimeLogs(logs []*proto.RuntimeLogEntry) []RuntimeLogEntry {
	out := make([]RuntimeLogEntry, 0, len(logs))
	for _, entry := range logs {
		out = append(out, mapRuntimeLog(entry))
	}
	return out
}

func mapRuntimeLog(entry *proto.RuntimeLogEntry) RuntimeLogEntry {
	if entry == nil {
		return RuntimeLogEntry{}
	}
	return RuntimeLogEntry{
		Timestamp: parseRuntimeTime(entry.GetTimestamp()),
		Source:    entry.GetSource(),
		Level:     entry.GetLevel(),
		RuntimeID: entry.GetRuntimeId(),
		ModelID:   entry.GetModelId(),
		Message:   entry.GetMessage(),
	}
}

func parseRuntimeTime(value string) time.Time {
	if value == "" {
		return time.Time{}
	}
	t, err := time.Parse(time.RFC3339, value)
	if err != nil {
		return time.Time{}
	}
	return t
}

// StreamMsg is a typed event produced by a streaming chat turn.
type StreamMsg struct {
	InputRequestID string
	Authentication *AuthenticationRequired
	Type           StreamMsgType
	Token          string             // for TypeToken
	Note           string             // for TypeProgress
	ProgressKind   proto.ProgressKind // semantic category, never inferred from Note
	Final          string             // for TypeDone (full response)
	Notice         string             // for TypeDone (agent informational note, e.g. cloud absent)
	Model          string             // for TypeDone
	TokIn          int                // for TypeDone
	TokOut         int                // for TypeDone
	Err            error              // for TypeError
	ToolUseID      string             // for TypeToolUseStart/Stop, TypeToolExecStart/Complete, TypePermissionRequired
	ToolName       string             // for TypeToolUseStart, TypePermissionRequired
	ArgsSummary    string             // for TypeToolUseStop
	ArgsJSON       string             // for TypePermissionRequired
	Summary        string             // for TypeToolExecComplete
	Detail         string             // for TypeToolExecComplete (clean outcome token)
	StartLine      int                // for TypeToolExecComplete (1-based first line of an edit/write; 0 = n/a)
	IsError        bool               // for TypeToolExecComplete
	RouteModel     string             // for TypeRouteSelected (engine handling the turn)
	RouteCloud     bool               // for TypeRouteSelected (true = cloud, false = local)
	Tier           string             // for TypePermissionRequired ("W" | "X")
	Disclosure     string             // canonical display-only invocation warning
	Destructive    bool               // for TypePermissionRequired (display-only ⚠ hint)
	WatchdogKind   string             // for TypeWatchdog ("challenge" | "block" | "echo")
	Protocol       string             // for TypeWatchdog (protocol name, empty for echo)
	Thread         string             // for TypeWatchdog echo only ("watchdog" | "main")

	SubAgentID       string   // for TypeSubAgent
	SubAgentParentID string   // for TypeSubAgent
	SubAgentTitle    string   // for TypeSubAgent
	SubAgentKind     string   // for TypeSubAgent
	GrantedTools     []string // for TypeSubAgent
	IgnoredTools     []string // for TypeSubAgent
	SubAgentText     string   // for TypeSubAgent
	SubAgentToolID   string   // for TypeSubAgent

	OfferID        string // for TypeRolloverOffered — correlates the Accept/Decline reply
	ConvID         string // for TypeRolloverOffered — the session being offered a rollover
	RolloverReason string // for TypeRolloverOffered — human-readable trigger
	RawTokens      int64  // for TypeRolloverOffered — cumulative raw tokens at the offer
	HandoffPreview string // for TypeRolloverOffered — summary + verbatim tail that would seed the new session

	TaskChangeKind string    // for TypeTaskChange ("added" | "updated" | "removed")
	Task           *TaskNode // for TypeTaskChange
}

// TaskNode is the client-side mirror of proto.TaskNode. It stays in
// agentclient so the CLI does not need to import generated proto types.
type TaskNode struct {
	ID       string
	Title    string
	Status   string
	Notes    string
	ParentID string
	Children []TaskNode
}

type StreamMsgType int

const (
	TypeToken StreamMsgType = iota
	TypeProgress
	TypeDone
	TypeError
	TypeToolUseStart
	TypeToolUseStop
	TypeToolExecStart
	TypeToolExecComplete
	TypePermissionRequired
	TypeRouteSelected
	TypeWatchdog
	TypeSubAgent
	TypeRolloverOffered
	TypeTaskChange
	TypeAuthentication
)

func toProtoImages(images []InlineImage) []*proto.InlineImage {
	if len(images) == 0 {
		return nil
	}
	out := make([]*proto.InlineImage, 0, len(images))
	for _, img := range images {
		out = append(out, &proto.InlineImage{
			Index:     img.Index,
			Data:      img.Data,
			MediaType: img.MediaType,
		})
	}
	return out
}

// StreamChat opens a streaming chat call and emits typed messages on the
// returned channel. workDir is the active project root; the agent uses it
// to prepend the project's .cercano/context.md to the prompt for project
// awareness. images are user-attached images spliced in at "[image N]" markers.
// The channel closes when the stream ends.
func (c *Client) StreamChat(ctx context.Context, conversationID, input, workDir string, images ...InlineImage) (<-chan StreamMsg, error) {
	return c.streamChat(ctx, conversationID, input, workDir, false, images...)
}
func (c *Client) streamChat(ctx context.Context, conversationID, input, workDir string, recovery bool, images ...InlineImage) (<-chan StreamMsg, error) {
	if err := c.preparePinnedDemand(ctx); err != nil {
		return nil, fmt.Errorf("request not sent; %s: %w", ConnectionFailureMessage(err), err)
	}
	local := c.beginLocalRequest(conversationID)
	c.connMu.Lock()
	agent, failedConn := c.agent, c.conn
	c.connMu.Unlock()
	stream, err := agent.StreamProcessRequest(ctx, &proto.ProcessRequestRequest{
		SupportsAuthRecovery: recovery,
		DebugMode:            debugAdvertisement(ctx),
		Input:                input,
		ConversationId:       conversationID,
		WorkDir:              workDir,
		Images:               toProtoImages(images),
	})
	if err != nil {
		c.resolveLocalRequest(local, nil)
		return nil, fmt.Errorf("stream open: %w", c.recoverChatTransport(ctx, failedConn, err))
	}

	out := make(chan StreamMsg, 16)
	go func() {
		defer close(out)
		defer c.resolveLocalRequest(local, nil)
		for {
			msg, err := stream.Recv()
			// FinalResponse may end only an intermediate autonomous turn.
			// Only EOF establishes normal request-stream completion.
			if errors.Is(err, io.EOF) {
				return
			}
			if err != nil {
				select {
				case out <- StreamMsg{Type: TypeError, Err: c.recoverChatTransport(ctx, failedConn, err)}:
				case <-ctx.Done():
				}
				return
			}
			c.resolveLocalRequest(local, msg)
			c.observeTurn(conversationID, msg)
			if decoded := decodeStreamResponse(msg); decoded != nil {
				select {
				case out <- *decoded:
				case <-ctx.Done():
					return
				}
			}
		}
	}()
	return out, nil
}

// streamMsgFromWatchdogEvent converts a proto WatchdogEvent into a StreamMsg.
// Summary carries proto.Text; Protocol and Thread carry their namesake fields.
func streamMsgFromWatchdogEvent(we *proto.WatchdogEvent) StreamMsg {
	return StreamMsg{
		Type:         TypeWatchdog,
		WatchdogKind: we.GetKind(),
		Protocol:     we.GetProtocol(),
		Summary:      we.GetText(),
		Thread:       we.GetThread(),
	}
}

func taskNodeFromProto(n *proto.TaskNode) *TaskNode {
	if n == nil {
		return nil
	}
	out := &TaskNode{
		ID:       n.GetId(),
		Title:    n.GetTitle(),
		Status:   n.GetStatus(),
		Notes:    n.GetNotes(),
		ParentID: n.GetParentId(),
		Children: make([]TaskNode, 0, len(n.GetChildren())),
	}
	for _, child := range n.GetChildren() {
		if c := taskNodeFromProto(child); c != nil {
			out.Children = append(out.Children, *c)
		}
	}
	return out
}

// SetPermissionMode changes the agent's session permission mode.
func (c *Client) SetPermissionMode(ctx context.Context, mode string) error {
	res, err := c.readAgent().SetPermissionMode(ctx, &proto.SetPermissionModeRequest{Mode: mode})
	if err != nil {
		return err
	}
	if !res.GetOk() {
		return fmt.Errorf("%s", res.GetError())
	}
	return nil
}

// GetPermissionMode reads the agent's current session permission mode.
func (c *Client) GetPermissionMode(ctx context.Context) (string, error) {
	res, err := c.readAgent().GetPermissionMode(ctx, &proto.GetPermissionModeRequest{})
	if err != nil {
		return "", err
	}
	return res.GetMode(), nil
}

// SetSessionProfile switches the active capability profile (the read-only
// planning fence and future named modes) for one conversation. name "" or
// "default" returns to the unrestricted posture. Orthogonal to
// SetPermissionMode. conversationID scopes the switch so planning mode is
// per-conversation and never leaks to another attached client.
func (c *Client) SetSessionProfile(ctx context.Context, conversationID, name string) error {
	res, err := c.readAgent().SetSessionProfile(ctx, &proto.SetSessionProfileRequest{Name: name, ConversationId: conversationID})
	if err != nil {
		return err
	}
	if !res.GetOk() {
		return fmt.Errorf("%s", res.GetError())
	}
	return nil
}

// GetSessionProfile reads the active profile name and the registered names for
// one conversation.
func (c *Client) GetSessionProfile(ctx context.Context, conversationID string) (active string, available []string, err error) {
	res, err := c.readAgent().GetSessionProfile(ctx, &proto.GetSessionProfileRequest{ConversationId: conversationID})
	if err != nil {
		return "", nil, err
	}
	return res.GetActive(), res.GetAvailable(), nil
}

// AllowToolCall approves a paused tool call awaiting permission. conversationID
// scopes the reply so it reaches the waiter in the right conversation.
func (c *Client) AllowToolCall(ctx context.Context, conversationID, toolUseID string) error {
	resp, err := c.readAgent().AllowToolCall(ctx, &proto.AllowToolCallRequest{ToolUseId: toolUseID, ConversationId: conversationID})
	if err == nil && !resp.GetOk() {
		return fmt.Errorf("permission decision was not accepted")
	}
	return err
}

// DenyToolCall rejects a paused tool call awaiting permission. conversationID
// scopes the reply so it reaches the waiter in the right conversation.
func (c *Client) DenyToolCall(ctx context.Context, conversationID, toolUseID string) error {
	resp, err := c.readAgent().DenyToolCall(ctx, &proto.DenyToolCallRequest{ToolUseId: toolUseID, ConversationId: conversationID})
	if err == nil && !resp.GetOk() {
		return fmt.Errorf("permission decision was not accepted")
	}
	return err
}

// DenyToolCallWithMessage denies a paused tool call and delivers a "chat about
// this" redirect: the server records message as the tool_result and continues
// the same turn so the model responds to it inline (no fresh turn).
func (c *Client) DenyToolCallWithMessage(ctx context.Context, conversationID, toolUseID, message string) error {
	resp, err := c.readAgent().DenyToolCall(ctx, &proto.DenyToolCallRequest{ToolUseId: toolUseID, ConversationId: conversationID, Message: message})
	if err == nil && !resp.GetOk() {
		return fmt.Errorf("permission decision was not accepted")
	}
	return err
}

// AcceptRollover confirms a RolloverOffered event: the agent mints a fresh
// conversation seeded by the handoff artifact and links it to conversationID via
// precursor_id. Returns the new conversation id to resume into. offerID must
// match the outstanding offer or the server rejects it (empty newID, non-nil
// error).
func (c *Client) AcceptRollover(ctx context.Context, conversationID, offerID string) (string, error) {
	resp, err := c.readAgent().AcceptRollover(ctx, &proto.AcceptRolloverRequest{OfferId: offerID, ConversationId: conversationID})
	if err != nil {
		return "", err
	}
	if !resp.GetOk() {
		return "", fmt.Errorf("rollover rejected: %s", resp.GetError())
	}
	return resp.GetNewConversationId(), nil
}

// DeclineRollover dismisses a RolloverOffered event. The agent re-arms the offer
// after further growth (hysteresis); no new conversation is created.
func (c *Client) DeclineRollover(ctx context.Context, conversationID, offerID string) error {
	_, err := c.readAgent().DeclineRollover(ctx, &proto.DeclineRolloverRequest{OfferId: offerID, ConversationId: conversationID})
	return err
}

// ProviderCaps is the capability set reported by the active provider.
type ProviderCaps struct {
	SupportsTools         bool
	SupportsParallelTools bool
	SupportsCaching       bool
	SupportsVision        bool
	MaxToolsPerCall       int32
}

// GetProviderCapabilities reports what the active provider supports.
func (c *Client) GetProviderCapabilities(ctx context.Context) (ProviderCaps, error) {
	res, err := c.readAgent().GetProviderCapabilities(ctx, &proto.GetProviderCapabilitiesRequest{})
	if err != nil {
		return ProviderCaps{}, err
	}
	return ProviderCaps{
		SupportsTools:         res.GetSupportsTools(),
		SupportsParallelTools: res.GetSupportsParallelTools(),
		SupportsCaching:       res.GetSupportsCaching(),
		SupportsVision:        res.GetSupportsVision(),
		MaxToolsPerCall:       res.GetMaxToolsPerCall(),
	}, nil
}

// McpServer is a point-in-time view of one hosted MCP server.
type McpServer struct {
	Name      string
	State     string
	ToolCount int
	Err       string
	// Launch config, surfaced for the details view. Only populated while the
	// MCP config tab is polling ListMcpServers.
	Command string
	Args    []string
	Env     map[string]string
}

// ListMcpServers returns a snapshot of all hosted MCP servers.
func (c *Client) ListMcpServers(ctx context.Context) ([]McpServer, error) {
	resp, err := c.readAgent().ListMcpServers(ctx, &proto.ListMcpServersRequest{})
	if err != nil {
		return nil, err
	}
	out := make([]McpServer, 0, len(resp.GetServers()))
	for _, s := range resp.GetServers() {
		out = append(out, McpServer{Name: s.GetName(), State: s.GetState(),
			ToolCount: int(s.GetToolCount()), Err: s.GetError(),
			Command: s.GetCommand(), Args: s.GetArgs(), Env: s.GetEnv()})
	}
	return out, nil
}

// AddMcpServer connects a new MCP server by name and persists it to mcp.yaml.
func (c *Client) AddMcpServer(ctx context.Context, name, command string, args []string, env map[string]string) error {
	resp, err := c.readAgent().AddMcpServer(ctx, &proto.AddMcpServerRequest{
		Name: name, Command: command, Args: args, Env: env})
	if err != nil {
		return err
	}
	if !resp.GetOk() {
		return fmt.Errorf("%s", resp.GetError())
	}
	return nil
}

// RemoveMcpServer stops a hosted MCP server and removes it from mcp.yaml.
func (c *Client) RemoveMcpServer(ctx context.Context, name string) error {
	resp, err := c.readAgent().RemoveMcpServer(ctx, &proto.RemoveMcpServerRequest{Name: name})
	if err != nil {
		return err
	}
	if !resp.GetOk() {
		return fmt.Errorf("%s", resp.GetError())
	}
	return nil
}

// RestartMcpServer tears down and reconnects a hosted MCP server.
func (c *Client) RestartMcpServer(ctx context.Context, name string) error {
	resp, err := c.readAgent().RestartMcpServer(ctx, &proto.RestartMcpServerRequest{Name: name})
	if err != nil {
		return err
	}
	if !resp.GetOk() {
		return fmt.Errorf("%s", resp.GetError())
	}
	return nil
}

// CloudModelInfo is one entry in a cloud profile's model catalog.
type CloudModelInfo struct {
	ID          string
	DisplayName string // human-friendly label; may equal ID
	// Metadata contains catalog metadata for cloud models
	Metadata *CatalogMetadata
	// AccountObservations contains per-account observations of this model
	AccountObservations []CatalogAccountObservation
}

// ListCloudProfileModels fetches the model catalog available to a specific
// cloud profile (through Meridian for meridian-routed profiles, or via a
// direct API-key request for others). Returns (models, "") on success. On
// failure the models slice is empty and the second return is a short
// human-readable reason so the caller can render a curated fallback list
// and surface why the live fetch didn't work.
func (c *Client) ListCloudProfileModels(ctx context.Context, profileName string) ([]CloudModelInfo, string, error) {
	resp, err := c.readAgent().ListCloudProfileModels(ctx, &proto.ListCloudProfileModelsRequest{ProfileName: profileName})
	if err != nil {
		return nil, "", err
	}
	out := make([]CloudModelInfo, 0, len(resp.GetModels()))
	for _, m := range resp.GetModels() {
		out = append(out, CloudModelInfo{
			ID:                  m.GetId(),
			DisplayName:         m.GetDisplayName(),
			Metadata:            catalogMetadataFromProto(m.GetMetadata()),
			AccountObservations: mapCatalogAccountObservations(m.GetAccountObservations()),
		})
	}
	return out, resp.GetError(), nil
}

// CloudProfileInfo is a point-in-time view of one cloud profile.
type CloudProfileInfo struct {
	ProfileLabel                     string // User-chosen display name; Name stays the key.
	AccountEmail, AccountDisplayName string // Optional sign-in display metadata.
	CreateOnly                       bool   // New-account saves reject existing names.
	ReplaceStructure                 bool   // Send a complete structural draft, including explicit clears.
	Choices                          *CloudModelChoices
	EffectiveQualityModels           map[string]string
	RecommendedQualityModels         map[string]string
	Provider, Region, AWSProfile     string
	Name                             string
	Flavor                           string
	BaseURL                          string
	Model                            string
	HasKey                           bool // a key exists in the keychain for this profile
	Backend                          string
	Route                            string // "direct" (default), "meridian", "ccr" (future) — selects adapter-specific auth
}

// GetCloudProfiles returns all configured cloud profiles and the name of the
// currently active profile.
func (c *Client) GetCloudProfiles(ctx context.Context) ([]CloudProfileInfo, string, error) {
	resp, err := c.readAgent().GetCloudProfiles(ctx, &proto.GetCloudProfilesRequest{})
	if err != nil {
		return nil, "", err
	}
	out := make([]CloudProfileInfo, 0, len(resp.GetProfiles()))
	for _, p := range resp.GetProfiles() {
		out = append(out, cloudProfileInfoFromProto(p))
	}
	return out, resp.GetActive(), nil
}

// SetActiveCloudProfile switches the active cloud profile to the named one.
func (c *Client) SetActiveCloudProfile(ctx context.Context, name string) error {
	resp, err := c.readAgent().SetActiveCloudProfile(ctx, &proto.SetActiveCloudProfileRequest{Name: name})
	if err != nil {
		return err
	}
	if !resp.GetOk() {
		return fmt.Errorf("%s", resp.GetError())
	}
	return nil
}

// SetCloudProfileKey stores an API key for the named cloud profile.
func (c *Client) SetCloudProfileKey(ctx context.Context, name, key string) error {
	resp, err := c.readAgent().SetCloudProfileKey(ctx, &proto.SetCloudProfileKeyRequest{Name: name, ApiKey: key})
	if err != nil {
		return err
	}
	if !resp.GetOk() {
		return fmt.Errorf("%s", resp.GetError())
	}
	return nil
}

// UpsertCloudProfile creates or updates a cloud profile's metadata.
func (c *Client) UpsertCloudProfile(ctx context.Context, p CloudProfileInfo) error {
	_, err := c.SaveCloudProfile(ctx, p)
	return err
}

func (c *Client) SaveCloudProfile(ctx context.Context, p CloudProfileInfo) (string, error) {
	resp, err := c.readAgent().UpsertCloudProfile(ctx, &proto.UpsertCloudProfileRequest{
		Name: p.Name, Flavor: p.Flavor, Backend: p.Backend, BaseUrl: p.BaseURL, Route: p.Route, CreateOnly: p.CreateOnly,
		ModelChoices: choicesToProto(p.Choices), Structure: profileStructureToProto(p), Provider: nonemptyProfileField(p.Provider), Region: nonemptyProfileField(p.Region), AwsProfile: nonemptyProfileField(p.AWSProfile),
	})
	if err != nil {
		return "", err
	}
	if !resp.GetOk() {
		return "", fmt.Errorf("%s", resp.GetError())
	}
	return resp.GetWarning(), nil
}

// RemoveCloudProfile deletes a cloud profile and its keychain key.
func (c *Client) RemoveCloudProfile(ctx context.Context, name string) error {
	resp, err := c.readAgent().RemoveCloudProfile(ctx, &proto.RemoveCloudProfileRequest{Name: name})
	if err != nil {
		return err
	}
	if !resp.GetOk() {
		return fmt.Errorf("%s", resp.GetError())
	}
	return nil
}

// AllowToolCallPersist approves a paused tool call and, when persist is true,
// asks the agent to allowlist it for silent future runs.
func (c *Client) AllowToolCallPersist(ctx context.Context, conversationID, toolUseID string, persist bool) error {
	resp, err := c.readAgent().AllowToolCall(ctx, &proto.AllowToolCallRequest{ConversationId: conversationID, ToolUseId: toolUseID, Persist: persist})
	if err == nil && !resp.GetOk() {
		return fmt.Errorf("permission decision was not accepted")
	}
	return err
}

// splitChecks splits a comma-separated watchdog checks string into a slice.
// Empty or whitespace-only input returns nil (no checks configured).
func splitChecks(s string) []string {
	if strings.TrimSpace(s) == "" {
		return nil
	}
	parts := strings.Split(s, ",")
	out := make([]string, 0, len(parts))
	for _, p := range parts {
		if t := strings.TrimSpace(p); t != "" {
			out = append(out, t)
		}
	}
	return out
}

// atoiOr parses s as an integer, returning def on failure.
func atoiOr(s string, def int) int {
	if n, err := strconv.Atoi(strings.TrimSpace(s)); err == nil {
		return n
	}
	return def
}

// ChatGPTLoginMsg is one frame of the ChatGPT sign-in stream. The first
// message carries VerificationURL + UserCode to display; the terminal message
// has Done=true with Ok/Error and (on success) the created ProfileName and
// AccountID. Err is set only on transport failure and is terminal.
type ChatGPTLoginMsg struct {
	VerificationURL string
	UserCode        string
	Done            bool
	Ok              bool
	Error           string
	ProfileName     string
	AccountID       string
	Err             error
}

// StartChatGPTLogin opens the ChatGPT subscription sign-in stream and returns
// a channel of frames. The caller shows the first frame's code + URL, then
// waits for the terminal (Done) frame. Cancel ctx to abort the sign-in.
func (c *Client) StartChatGPTLogin(ctx context.Context, profileName, model string, setActive bool, createOnly ...bool) (<-chan ChatGPTLoginMsg, error) {
	stream, err := c.readAgent().StartChatGPTLogin(ctx, &proto.StartChatGPTLoginRequest{
		ProfileName: profileName,
		Model:       model,
		SetActive:   setActive,
		CreateOnly:  len(createOnly) > 0 && createOnly[0],
	})
	if err != nil {
		return nil, err
	}
	out := make(chan ChatGPTLoginMsg, 8)
	go func() {
		defer close(out)
		for {
			ev, err := stream.Recv()
			if errors.Is(err, io.EOF) {
				return
			}
			if err != nil {
				out <- ChatGPTLoginMsg{Err: err}
				return
			}
			out <- ChatGPTLoginMsg{
				VerificationURL: ev.GetVerificationUrl(),
				UserCode:        ev.GetUserCode(),
				Done:            ev.GetDone(),
				Ok:              ev.GetOk(),
				Error:           ev.GetError(),
				ProfileName:     ev.GetProfileName(),
				AccountID:       ev.GetAccountId(),
			}
		}
	}()
	return out, nil
}

// ClaudeLoginMsg is one frame of the Claude subscription sign-in stream. The
// first message carries AuthorizeURL to open in a browser, ManualAuthorizeURL
// to show for a browser on another machine, and LoginID to submit a pasted
// code under (SubmitClaudeLoginCode); the terminal message has Done=true with
// Ok/Error and (on success) the created ProfileName. Err is set only on
// transport failure and is terminal.
type ClaudeLoginMsg struct {
	AuthorizeURL       string
	ManualAuthorizeURL string
	LoginID            string
	Done               bool
	Ok                 bool
	Error              string
	ProfileName        string
	Err                error
}

// StartClaudeLogin opens the Claude subscription sign-in stream and returns a
// channel of frames. The caller opens the first frame's authorize URL in a
// browser, then waits for the terminal (Done) frame. Cancel ctx to abort the
// sign-in.
func (c *Client) StartClaudeLogin(ctx context.Context, profileName, model string, setActive bool, createOnly ...bool) (<-chan ClaudeLoginMsg, error) {
	stream, err := c.readAgent().StartClaudeLogin(ctx, &proto.StartClaudeLoginRequest{
		ProfileName: profileName,
		Model:       model,
		SetActive:   setActive,
		CreateOnly:  len(createOnly) > 0 && createOnly[0],
	})
	if err != nil {
		return nil, err
	}
	out := make(chan ClaudeLoginMsg, 8)
	go func() {
		defer close(out)
		for {
			ev, err := stream.Recv()
			if errors.Is(err, io.EOF) {
				return
			}
			if err != nil {
				out <- ClaudeLoginMsg{Err: err}
				return
			}
			out <- ClaudeLoginMsg{
				AuthorizeURL:       ev.GetAuthorizeUrl(),
				ManualAuthorizeURL: ev.GetManualAuthorizeUrl(),
				LoginID:            ev.GetLoginId(),
				Done:               ev.GetDone(),
				Ok:                 ev.GetOk(),
				Error:              ev.GetError(),
				ProfileName:        ev.GetProfileName(),
			}
		}
	}()
	return out, nil
}

// SubmitClaudeLoginCode hands a pasted code to the Claude sign-in waiting
// under loginID. It returns nil once the code is accepted (the login stream
// then delivers its terminal frame). A rejected paste returns an error whose
// message is fit to show the user; the sign-in keeps waiting for another try.
func (c *Client) SubmitClaudeLoginCode(ctx context.Context, loginID, code string) error {
	resp, err := c.readAgent().SubmitClaudeLoginCode(ctx, &proto.SubmitClaudeLoginCodeRequest{LoginId: loginID, Code: code})
	if err != nil {
		return err
	}
	if !resp.GetAccepted() {
		msg := resp.GetError()
		if msg == "" {
			msg = "code not accepted"
		}
		return errors.New(msg)
	}
	return nil
}

// catalogMetadataFromProto converts proto.CatalogMetadata to client.CatalogMetadata
func catalogMetadataFromProto(p *proto.CatalogMetadata) *CatalogMetadata {
	if p == nil {
		return nil
	}
	return &CatalogMetadata{
		DisplayName:   p.GetDisplayName(),
		ContextLength: p.GetContextLength(),
		Chat:          CatalogCapability(p.GetChat()),
		Tools:         CatalogCapability(p.GetTools()),
		Vision:        CatalogCapability(p.GetVision()),
		Reasoning:     CatalogCapability(p.GetReasoning()),
		Aliases:       p.GetAliases(),
		Deprecated:    p.GetDeprecated(),
		RetirementAt:  p.GetRetirementAt(),
		ReplacedBy:    p.GetReplacedBy(),
		PriceIn:       p.PriceIn,
		PriceOut:      p.PriceOut,
	}
}

// catalogMetadataToProto converts client.CatalogMetadata to proto.CatalogMetadata
func catalogMetadataToProto(c *CatalogMetadata) *proto.CatalogMetadata {
	if c == nil {
		return nil
	}
	return &proto.CatalogMetadata{
		DisplayName:   c.DisplayName,
		ContextLength: c.ContextLength,
		Chat:          proto.CatalogCapability(c.Chat),
		Tools:         proto.CatalogCapability(c.Tools),
		Vision:        proto.CatalogCapability(c.Vision),
		Reasoning:     proto.CatalogCapability(c.Reasoning),
		Aliases:       c.Aliases,
		Deprecated:    c.Deprecated,
		RetirementAt:  c.RetirementAt,
		ReplacedBy:    c.ReplacedBy,
		PriceIn:       c.PriceIn,
		PriceOut:      c.PriceOut,
	}
}

// catalogAccountObservationFromProto converts proto.CatalogAccountObservation to client.CatalogAccountObservation
func catalogAccountObservationFromProto(p *proto.CatalogAccountObservation) *CatalogAccountObservation {
	if p == nil {
		return nil
	}
	return &CatalogAccountObservation{
		Profile:  p.GetProfile(),
		BaseURL:  p.GetBaseUrl(),
		Metadata: catalogMetadataFromProto(p.GetMetadata()),
	}
}

func mapCatalogAccountObservations(observations []*proto.CatalogAccountObservation) []CatalogAccountObservation {
	if observations == nil {
		return nil
	}
	out := make([]CatalogAccountObservation, 0, len(observations))
	for _, obs := range observations {
		out = append(out, *catalogAccountObservationFromProto(obs))
	}
	return out
}

func mapCatalogAccountStatus(statuses []*proto.CatalogAccountStatus) []CatalogAccountStatus {
	if statuses == nil {
		return nil
	}
	out := make([]CatalogAccountStatus, 0, len(statuses))
	for _, status := range statuses {
		out = append(out, *catalogAccountStatusFromProto(status))
	}
	return out
}

// cloudModelInfoFromProto converts proto.CloudModelInfo to client.CloudModelInfo
func cloudModelInfoFromProto(p *proto.CloudModelInfo) *CloudModelInfo {
	if p == nil {
		return nil
	}
	accountObs := make([]CatalogAccountObservation, 0, len(p.GetAccountObservations()))
	for _, obs := range p.GetAccountObservations() {
		accountObs = append(accountObs, *catalogAccountObservationFromProto(obs))
	}
	return &CloudModelInfo{
		ID:                  p.GetId(),
		DisplayName:         p.GetDisplayName(),
		Metadata:            catalogMetadataFromProto(p.GetMetadata()),
		AccountObservations: accountObs,
	}
}

// catalogAccountStatusFromProto converts proto.CatalogAccountStatus to client.CatalogAccountStatus
func catalogAccountStatusFromProto(p *proto.CatalogAccountStatus) *CatalogAccountStatus {
	if p == nil {
		return nil
	}
	return &CatalogAccountStatus{
		Profile:     p.GetProfile(),
		Error:       p.GetError(),
		RefreshedAt: p.GetRefreshedAt(),
	}
}

func decodeStreamResponse(msg *proto.StreamProcessResponse) *StreamMsg {
	if auth := msg.GetAuthenticationRequired(); auth != nil {
		return &StreamMsg{Type: TypeAuthentication, Authentication: &AuthenticationRequired{ConversationID: auth.GetConversationId(), RequestID: auth.GetRequestId(), Provider: auth.GetProvider(), Profile: auth.GetProfileName(), Reason: auth.GetReason(), Fallback: auth.GetFallback(), RetrySafe: auth.GetRetrySafe(), Resolved: auth.GetResolved()}}
	}

	if td := msg.GetTokenDelta(); td != nil {
		return &StreamMsg{Type: TypeToken, Token: td.GetContent()}
	}
	if pg := msg.GetProgress(); pg != nil {
		return &StreamMsg{Type: TypeProgress, Note: pg.GetMessage(), ProgressKind: pg.GetKind()}
	}
	if fr := msg.GetFinalResponse(); fr != nil {
		m := fr.GetRoutingMetadata()
		return &StreamMsg{
			Type:   TypeDone,
			Final:  fr.GetOutput(),
			Notice: fr.GetNotice(),
			Model:  m.GetModelName(),
			TokIn:  int(fr.GetInputTokens()),
			TokOut: int(fr.GetOutputTokens()),
		}
	}
	if tus := msg.GetToolUseStart(); tus != nil {
		return &StreamMsg{
			Type:      TypeToolUseStart,
			ToolUseID: tus.GetToolUseId(),
			ToolName:  tus.GetToolName(),
		}
	}
	if tup := msg.GetToolUseStop(); tup != nil {
		return &StreamMsg{
			Type:        TypeToolUseStop,
			ToolUseID:   tup.GetToolUseId(),
			ArgsSummary: tup.GetArgsSummary(),
		}
	}
	if tes := msg.GetToolExecStart(); tes != nil {
		return &StreamMsg{
			Type:      TypeToolExecStart,
			ToolUseID: tes.GetToolUseId(),
		}
	}
	if tec := msg.GetToolExecComplete(); tec != nil {
		return &StreamMsg{
			Type:      TypeToolExecComplete,
			ToolUseID: tec.GetToolUseId(),
			Summary:   tec.GetSummary(),
			Detail:    tec.GetDetail(),
			StartLine: int(tec.GetStartLine()),
			IsError:   tec.GetIsError(),
		}
	}
	if pr := msg.GetPermissionRequired(); pr != nil {
		return &StreamMsg{
			Type: TypePermissionRequired, InputRequestID: pr.GetInputRequestId(),
			ToolUseID:   pr.GetToolUseId(),
			ToolName:    pr.GetToolName(),
			ArgsJSON:    pr.GetArgsJson(),
			Tier:        pr.GetTier(),
			Destructive: pr.GetDestructive(),
			Disclosure:  pr.GetDisclosure(),
		}
	}
	if rs := msg.GetRouteSelected(); rs != nil {
		return &StreamMsg{
			Type:       TypeRouteSelected,
			RouteModel: rs.GetModel(),
			RouteCloud: rs.GetIsCloud(),
		}
	}
	if ro := msg.GetRolloverOffered(); ro != nil {
		return &StreamMsg{
			Type:           TypeRolloverOffered,
			OfferID:        ro.GetOfferId(),
			ConvID:         ro.GetConversationId(),
			RolloverReason: ro.GetReason(),
			RawTokens:      ro.GetRawTokens(),
			HandoffPreview: ro.GetHandoffPreview(),
		}
	}
	if we := msg.GetWatchdogEvent(); we != nil {
		decoded := streamMsgFromWatchdogEvent(we)
		return &decoded
	}
	if tc := msg.GetTaskChange(); tc != nil {
		return &StreamMsg{
			Type:           TypeTaskChange,
			TaskChangeKind: tc.GetKind(),
			Task:           taskNodeFromProto(tc.GetTask()),
		}
	}
	if se := msg.GetSubAgentEvent(); se != nil {
		return &StreamMsg{
			Type:             TypeSubAgent,
			SubAgentID:       se.GetId(),
			SubAgentParentID: se.GetParentId(),
			SubAgentTitle:    se.GetTitle(),
			SubAgentKind:     se.GetKind(),
			GrantedTools:     append([]string(nil), se.GetGrantedTools()...),
			IgnoredTools:     append([]string(nil), se.GetIgnoredTools()...),
			SubAgentText:     se.GetText(),
			SubAgentToolID:   se.GetToolUseId(),
			ToolUseID:        se.GetToolUseId(),
			ToolName:         se.GetToolName(),
			ArgsSummary:      se.GetArgsSummary(),
			Summary:          se.GetSummary(),
			Detail:           se.GetDetail(),
			StartLine:        int(se.GetStartLine()),
			IsError:          se.GetIsError(),
		}
	}
	return nil
}

// ShutdownStatus observes without requesting shutdown. Accepted is not retirement.
// A transport failure is unknown, never evidence of completion or safe replacement.
func (c *Client) ShutdownStatus(ctx context.Context) (*proto.ShutdownAgentResponse, error) {
	c.connMu.Lock()
	ag := c.agent
	c.connMu.Unlock()
	if ag == nil {
		return nil, errors.New("agent client is not connected")
	}
	return ag.ShutdownAgent(ctx, &proto.ShutdownAgentRequest{StatusOnly: true})
}

// ShutdownSucceeded requires the explicit successful lifecycle phase used by
// productionShutdown.Control. Complete alone can also describe failed disposal.
// Missing (legacy) and unknown phases cannot authorize replacement.
func ShutdownSucceeded(resp *proto.ShutdownAgentResponse) bool {
	return resp.GetAccepted() && resp.GetComplete() && resp.GetPhase() == "complete"
}

// RequestShutdown exposes the lifecycle outcome instead of treating acceptance as completion.
func (c *Client) RequestShutdown(ctx context.Context, reason string) (*proto.ShutdownAgentResponse, error) {
	c.shutdownMu.Lock()
	defer c.shutdownMu.Unlock()
	// Block before sending: timeout/disconnect cannot prove retirement.
	c.shutdownIncomplete = true
	c.connMu.Lock()
	ag := c.agent
	c.connMu.Unlock()
	if ag == nil {
		return nil, errors.New("agent client is not connected")
	}
	resp, err := ag.ShutdownAgent(ctx, &proto.ShutdownAgentRequest{Reason: reason})
	if err == nil && ShutdownSucceeded(resp) {
		c.shutdownIncomplete = false
	}
	return resp, err
}

// ErrShutdownIncomplete means successful retirement is unproven; do not replace the host.
var ErrShutdownIncomplete = errors.New("agent shutdown accepted but incomplete; replacement not authorized")
