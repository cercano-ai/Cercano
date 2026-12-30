using System.Runtime.CompilerServices;

namespace Cercano.Desktop.WindowTests;

// Deterministic, offline agent fixture for the populated Settings captures. It feeds every
// production Settings page the read-side data it asks for, so the captures show populated
// pages that can be compared against the design study. All values are generic examples:
// no personal names, emails, keys, real hosts or file paths. Every write path refuses.
internal sealed class SettingsFixtureSession : IAgentSession, ITurnSession, IUsageSession, IRoutingSession,
    IGeneralConfigSession, IApprovalSession, ICloudLoginSession, ICloudInventory, ICloudActivation, ICloudRemoval,
    ICloudModelCatalogSession, ICloudAccountEdit, ILocalModelsSession, ILocalEmbeddingModelsSession, IRuntimeControlSession, IMcpSession,
    IOllamaEndpoint, IRuntimeProbe, IRuntimeInstaller, IContextMaintenanceSession, IContextEditSession, IContextReview
{
    internal static readonly ChatSummary[] Chats =
    [
        new("c1", "Desktop workspace", "Cercano", "Checked the layout against the TUI."),
        new("c2", "Attachment lifecycle", "Cercano", "Restore screenshots by attachment ID when resuming."),
        new("c3", "Keyboard shortcuts", "Cercano", ""),
        new("c4", "Model routing", "Cercano", "Review the primary, secondary, and local model routes."),
        new("c5", "Image input guide", "Developer docs", "Document supported image formats."),
        new("c6", "CLI reference", "Developer docs", "Update the command reference."),
    ];

    private static NotSupportedException Refused() => new("Visual fixture is read-only.");

    public string Address => "localhost:50051";
    public bool IsPinned => false;
    public bool CanLogin => true;
    public string? PinnedConversation => "c1";

    // ---- Workspace ---------------------------------------------------------------------
    public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
        Task.FromResult<IReadOnlyList<ChatSummary>>(Chats);

    public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
    {
        await Task.Yield();
        if (id != "c1") yield break;
        yield return new HistoryPage(false,
        [
            new Agent.PersistedTurn { Id = "t1", Role = "user", Content = "Check the desktop layout against the TUI." },
            new Agent.PersistedTurn { Id = "t2", Role = "assistant", Content = "The colors and spacing match." },
        ]);
    }

    public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) => throw Refused();
    public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw Refused();

    // ---- General / Runtime -------------------------------------------------------------
    public Task<Agent.GetConfigResponse> ReadGeneralConfigAsync(CancellationToken token) => Task.FromResult(new Agent.GetConfigResponse
    {
        OllamaUrl = "http://localhost:11434",
        OpenModel = "qwen3:8b",
        EmbeddingModel = "Nomic Embed Text",
        Port = "50051",
        OpenRuntime = "llama_server",
        WatchdogEnabled = true,
        WatchdogEcho = false,
        WatchdogMode = "challenge-and-justify",
        WatchdogEscalateAfter = "3",
        AgentShutdownOnLastClient = false,
        ToolLoopMaxIterations = 25,
        CompactionEnabled = true,
        ElideToolResults = true,
        RawRetentionDays = 30,
        CompactedRetentionDays = 90,
        LlamaContextSize = "32768",
        LlamaGpuLayers = "all",
        SupportsLlamaSettings = true,
        MistralrsPagedAttn = "auto",
        ModelTiers =
        {
            { "llama_server.most_capable", "Qwen3 Coder 30B" },
            { "llama_server.everyday", "Qwen3 8B" },
            { "llama_server.fast_light", "Qwen3 4B" },
            { "llama_server.fast_light_text", "Qwen3 4B" },
            { "llama_server.vision", "Qwen3 VL 8B" },
            { "llama_server.embedding", "Nomic Embed Text" },
        },
    });

    public Task<Agent.UpdateConfigResponse> UpdateGeneralConfigAsync(Agent.UpdateConfigRequest patch, CancellationToken token) => throw Refused();
    public Task<string> ReadApprovalAsync(CancellationToken token) => Task.FromResult("strict");
    public Task<bool> WriteApprovalAsync(string mode, CancellationToken token) => throw Refused();
    public Task<bool> ReadyAsync(string runtime, CancellationToken token) => Task.FromResult(true);
    public Task<bool> InstallLlamaAsync(IProgress<int> progress, CancellationToken token) => throw Refused();

    // ---- Cloud accounts ----------------------------------------------------------------
    public Task<IReadOnlyList<CloudAccount>> AccountsAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<CloudAccount>>(
    [
        new("work", "OpenAI", Active: true, AcceptsKey: true,
            Quality: new(new("", "gpt-6-astra"), new("gpt-5.5", "gpt-5.5"), new("", "gpt-5-mini"))),
        new("studio", "Anthropic", Active: false, AcceptsKey: false),
        new("research", "DeepInfra", Active: false, AcceptsKey: true),
    ]);

    public IAsyncEnumerable<LoginStep> LoginAsync(bool claude, string profile, bool setActive, CancellationToken token) => throw Refused();
    public Task<bool> SubmitCodeAsync(string id, string code, CancellationToken token) => throw Refused();
    public Task<bool> ActivateAsync(string name, CancellationToken token) => throw Refused();
    public Task<bool> RemoveAccountAsync(string name, CancellationToken token) => throw Refused();
    public Task<CloudEditResult> RenameAccountAsync(string name, string label, CancellationToken token) => throw Refused();
    public Task<CloudEditResult> SaveQualityAsync(string name, CloudQuality expected, CloudQuality draft, CancellationToken token) => throw Refused();

    public Task<CloudModelCatalogResult> ModelsAsync(string profile, CancellationToken token) => Task.FromResult(
        new CloudModelCatalogResult(
        [
            new("gpt-6-astra", "GPT-6 Astra", 400000, CloudModelCapability.Supported, CloudModelCapability.Supported,
                CloudModelCapability.Supported, CloudModelCapability.Supported, [], false, "", "", 1250000, 10000000),
        ], false));

    // ---- Routing -----------------------------------------------------------------------
    public Task<Agent.RoutingSnapshot> ReadRoutesAsync(CancellationToken token)
    {
        var assignments = new Agent.RoutingAssignments
        {
            Primary = "work", PrimaryBackup = "research", Secondary = "studio",
            PrimaryBackups = { "research" },
        };
        assignments.Tasks.Add("chat", new Agent.TaskModelAssignment { Destination = "primary", Quality = "premium" });
        assignments.Tasks.Add("compaction", new Agent.TaskModelAssignment { Destination = "local", Quality = "economy" });
        assignments.Tasks.Add("review", new Agent.TaskModelAssignment { Destination = "secondary", Quality = "standard" });
        assignments.Tasks.Add("research", new Agent.TaskModelAssignment { Destination = "primary", Quality = "standard" });
        return Task.FromResult(new Agent.RoutingSnapshot
        {
            Assignments = assignments,
            Profiles =
            {
                Profile("work", "openai", "gpt-6-astra", "gpt-6-astra-mini"),
                Profile("studio", "anthropic", "Claude Opus 4", "Claude Sonnet 4"),
                Profile("research", "deepinfra", "glm-4.5-air", "glm-4.5-air"),
            },
        });

        static Agent.CloudProfileInfo Profile(string name, string provider, string premium, string standard) => new()
        {
            Name = name, Provider = provider, HasKey = true,
            EffectiveQualityModels = { { "premium", premium }, { "standard", standard }, { "economy", standard } },
        };
    }

    public Task<string> SaveRoutesAsync(Agent.RoutingAssignments expected, Agent.RoutingAssignments draft, CancellationToken token) => throw Refused();

    // ---- Local models ------------------------------------------------------------------
    private static Agent.RuntimeModel Model(string bare, string name, long gib10, bool active = false, string state = "downloaded") => new()
    {
        Id = $"llama_server:catalog:{bare}", DisplayName = name, Runtime = "llama_server", Acquisition = "download",
        DownloadState = state, SizeBytes = gib10 * 1073741824L / 10, Active = active, SupportsChat = true,
    };

    public Task<Agent.ListRuntimeModelsResponse> ListRuntimeModelsAsync(CancellationToken token) => Task.FromResult(new Agent.ListRuntimeModelsResponse
    {
        SystemRamBytes = 32L * 1073741824L,
        Models =
        {
            Model("qwen3-8b", "Qwen3 8B", 52, active: true),
            Model("qwen3-4b", "Qwen3 4B", 26),
            Model("qwen3-coder-30b", "Qwen3 Coder 30B", 186),
            Model("qwen3-vl-8b", "Qwen3 VL 8B", 61),
            Model("qwen3-vl-4b", "Qwen3 VL 4B", 33, state: "not_downloaded"),
            Model("nomic-embed-text", "Nomic Embed Text", 3),
            Model("qwen3-embedding", "Qwen3 Embedding", 6, state: "not_downloaded"),
        },
        RecommendedOpenModels = { { "everyday", "llama_server:catalog:qwen3-8b" }, { "fast_light", "llama_server:catalog:qwen3-4b" } },
    });

    Task<Agent.ListModelsResponse> ILocalEmbeddingModelsSession.ListEmbeddingCandidatesAsync(CancellationToken token) =>
        Task.FromResult(new Agent.ListModelsResponse());

    public Task<Agent.GetRuntimeStatusResponse> RuntimeStatusAsync(CancellationToken token) => Task.FromResult(new Agent.GetRuntimeStatusResponse
    {
        Instances = { new Agent.RuntimeInstance { Id = "instance-1", Runtime = "llama_server", ModelId = "llama_server:catalog:qwen3-8b", State = "ready" } },
    });

    public Task<Agent.RuntimeInstance> StartModelAsync(string runtime, string modelId, CancellationToken token) => throw Refused();
    public Task<bool> StopModelAsync(string instanceId, CancellationToken token) => throw Refused();
    public Task<Agent.RuntimeInstance> RestartModelAsync(string instanceId, string runtime, string modelId, CancellationToken token) => throw Refused();
    public Task<bool> RefreshCatalogAsync(CancellationToken token) => throw Refused();
    public Task<Agent.GetModelRAMEstimateResponse> EstimateRamAsync(Agent.RuntimeModel model, CancellationToken token) => throw Refused();

    // ---- MCP ---------------------------------------------------------------------------
    public Task<IReadOnlyList<McpEntry>> ListServersAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<McpEntry>>(
    [
        new("Filesystem", "ready", 11, "fixture-filesystem", true, "stdio"),
        new("Documentation", "warming", 4, "fixture-documentation", true, "stdio"),
    ]);

    public Task<McpOutcome> ChangeServerAsync(McpEntry entry, McpAction action, CancellationToken token) => throw Refused();
    public Task<McpOutcome> CreateServerAsync(Agent.AddMcpServerRequest request, CancellationToken token) => throw Refused();

    // ---- Token metrics / Context -------------------------------------------------------
    private static readonly DateTimeOffset MetricsStart = new(2026, 12, 21, 0, 0, 0, TimeSpan.Zero);

    private static Agent.TokenMetricTotals Totals(long records, long input, long output) => new()
    {
        Records = records,
        Input = new Agent.TokenMetricCount { Tokens = input, KnownRecords = records },
        Output = new Agent.TokenMetricCount { Tokens = output, KnownRecords = records },
    };

    public Task<Agent.GetTokenMetricsResponse> ReadTokenMetricsAsync(string preset, CancellationToken token)
    {
        long factor = preset switch { "today" => 1, "30d" => 30, "all" => 90, _ => 7 };
        var report = new Agent.GetTokenMetricsResponse
        {
            Population = "attempts", Timezone = "UTC",
            Totals = Totals(48 * factor, 182400 * factor, 24600 * factor),
            Breakdowns =
            {
                new Agent.TokenMetricBreakdown { Dimension = "model", Value = "gpt-6-astra", Totals = Totals(20 * factor, 104000 * factor, 14200 * factor) },
                new Agent.TokenMetricBreakdown { Dimension = "model", Value = "Qwen3 8B", Totals = Totals(22 * factor, 52400 * factor, 6900 * factor) },
                new Agent.TokenMetricBreakdown { Dimension = "model", Value = "glm-4.5-air", Totals = Totals(6 * factor, 26000 * factor, 3500 * factor) },
                new Agent.TokenMetricBreakdown { Dimension = "source", Value = "chat", Totals = Totals(30 * factor, 130000 * factor, 18000 * factor) },
                new Agent.TokenMetricBreakdown { Dimension = "source", Value = "compaction", Totals = Totals(18 * factor, 52400 * factor, 6600 * factor) },
                new Agent.TokenMetricBreakdown { Dimension = "provider", Value = "openai", Totals = Totals(20 * factor, 104000 * factor, 14200 * factor) },
                new Agent.TokenMetricBreakdown { Dimension = "provider", Value = "local", Totals = Totals(28 * factor, 78400 * factor, 10400 * factor) },
            },
        };
        var days = (int)Math.Min(factor, 7);
        for (var day = 0; day < days; day++)
        {
            var start = MetricsStart.AddDays(day);
            report.Buckets.Add(new Agent.TokenMetricBucket
            {
                StartUnixMicros = start.ToUnixTimeMilliseconds() * 1000,
                EndUnixMicros = start.AddDays(1).ToUnixTimeMilliseconds() * 1000,
                Totals = Totals(6 + day, 21000 + 2400 * day, 2800 + 300 * day),
            });
        }
        return Task.FromResult(report);
    }

    public Task<Agent.GetContextUsageResponse> ReadContextUsageAsync(string conversationId, CancellationToken token) =>
        Task.FromResult(new Agent.GetContextUsageResponse
        {
            TokensUsed = 24500, ModelMax = 128000, ContextWindowKnown = true, Percent = 21.7, RawTokens = 41200,
            MessageTokens = 19400, SystemTokens = 3200, ToolSchemaTokens = 1900, OutputReserveTokens = 3300,
            EstimatedRequestTokens = 27800, UsageSource = "snapshot",
        });

    public Task<CompactionState> ReadCompactionAsync(string chat, CancellationToken token) =>
        Task.FromResult(new CompactionState(0, 0, 6, 0, 41200, 24500, "", false));

    public Task<(int Pre, int Post, int Stubbed)> ElideAsync(string chat, CancellationToken token) => throw Refused();
    public IAsyncEnumerable<ContextProgress> RebuildAsync(string chat, ContextRebuild mode, CancellationToken token) => throw Refused();
    public Task<Agent.ProposeContextEditResponse> ProposeAsync(string chat, string instruction, CancellationToken token) => throw Refused();
    public Task<int> RemoveTurnsAsync(string chat, IReadOnlyList<string> ids, CancellationToken token) => throw Refused();
    public Task<IReadOnlyList<Agent.ContextTurn>> ReviewTurnsAsync(string chat, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<Agent.ContextTurn>>([]);

    public void Dispose() { }
}
