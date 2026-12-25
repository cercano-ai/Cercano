using Grpc.Core;

namespace Cercano.Desktop;

public sealed record ModelSlot(int Number, string Role, string Model, bool First)
{
    public string NumberText => $"{Number}:";
    public string ToolTip => $"{Role} · {Model}";
}

public sealed partial class WorkspaceViewModel
{
    // Study footer: "ctx ▰▰▰▱▱▱▱▱  27.8k / 128k" at the left and
    // "1: gpt-6-astra │ 2: glm-4.5-air │ 3: qwen3:8b" at the right.

    private string contextMeter = "";
    private string contextUsed = "";
    private string contextMax = "";
    private IReadOnlyList<ModelSlot> modelSlots = [];
    private long footerVersion;

    public bool HasContextMeter => contextMeter.Length != 0;
    public string ContextMeter => contextMeter;
    public string ContextUsed => contextUsed;
    public string ContextMax => contextMax;
    public IReadOnlyList<ModelSlot> ModelSlots => modelSlots;

    private void FooterChanged()
    {
        Changed(nameof(ContextMeter));
        Changed(nameof(ContextUsed));
        Changed(nameof(ContextMax));
        Changed(nameof(HasContextMeter));
        Changed(nameof(ModelSlots));
    }

    // Refreshed on load, selection change and after each completed turn; both
    // reads are best-effort, staleness-fenced and never surface raw errors.
    private async Task RefreshFooterAsync()
    {
        var version = ++footerVersion;
        var service = agent;
        var token = lifetime;
        var chatId = selected?.Id;

        if (service is IUsageSession usage && chatId is { } id && !Viewing && Owns(id))
        {
            try
            {
                var report = await usage.ReadContextUsageAsync(id, token);
                if (footerVersion == version && ReferenceEquals(agent, service) && selected?.Id == chatId)
                {
                    if (report.ModelMax > 0)
                    {
                        var pct = Math.Clamp((double)report.TokensUsed / report.ModelMax, 0, 1);
                        var fill = (int)Math.Round(pct * 8);
                        contextMeter = new string('▰', fill) + new string('▱', 8 - fill);
                        contextUsed = FormatTokens(report.TokensUsed);
                        contextMax = "/ " + FormatTokens(report.ModelMax);
                    }
                    else
                    {
                        contextMeter = ""; contextUsed = ""; contextMax = "";
                    }
                    FooterChanged();
                }
            }
            catch (Exception ex) when (ex is RpcException or OperationCanceledException
                or IOException or InvalidOperationException) { }
        }
        else if (contextMeter.Length != 0)
        {
            contextMeter = ""; contextUsed = ""; contextMax = "";
            FooterChanged();
        }

        if (service is IRoutingSession routing && service is IGeneralConfigSession config && !Viewing)
        {
            try
            {
                var snapshot = await routing.ReadRoutesAsync(token);
                var cfg = await config.ReadGeneralConfigAsync(token);
                if (footerVersion == version && ReferenceEquals(agent, service))
                {
                    modelSlots = HeaderSlots(snapshot, cfg);
                    FooterChanged();
                }
            }
            catch (Exception ex) when (ex is RpcException or OperationCanceledException
                or IOException or InvalidOperationException) { }
        }
    }

    // Port of configuredHeaderModels (source/clients/cli/internal/ui/
    // header_models.go): chips name resolved destination models — the chat
    // task's quality resolves the primary chip, the dispatch task's the
    // secondary chip, and the open model fills the local chip. Redirects
    // preserve quality; missing bindings stay missing ("—"). Slots show bare
    // model names, no vendor or transport namespace.
    internal static IReadOnlyList<ModelSlot> HeaderSlots(Agent.RoutingSnapshot snapshot, Agent.GetConfigResponse cfg)
    {
        var assignments = snapshot.Assignments ?? new Agent.RoutingAssignments();
        var chat = assignments.Tasks.TryGetValue("chat", out var c) ? c : null;
        var dispatch = assignments.Tasks.TryGetValue("dispatch", out var d) ? d : null;
        string ChatQuality() => chat?.Quality is { Length: > 0 } q ? q : "premium";
        string DispatchQuality() => dispatch?.Quality is { Length: > 0 } q ? q : "standard";
        string ChatDestination() => chat?.Destination is { Length: > 0 } ds ? ds : "primary";
        string DispatchDestination() => dispatch?.Destination is { Length: > 0 } ds ? ds : "secondary";

        string Resolve(string destination, string quality)
        {
            // Redirects are one hop (ValidateDestinationRedirects permits only
            // secondary→primary|local and local→primary|secondary); the final
            // destination decides cloud vs local resolution.
            var final = destination switch
            {
                "secondary" when assignments.SecondaryRedirect is { Length: > 0 } r => r,
                "local" when assignments.LocalRedirect is { Length: > 0 } r => r,
                _ => destination,
            };
            return final switch
            {
                "local" => LocalModel(quality),
                "secondary" => CloudModel("secondary", quality),
                _ => CloudModel("primary", quality),
            };
        }

        string CloudModel(string destination, string quality)
        {
            var name = destination == "secondary" ? assignments.Secondary : assignments.Primary;
            if (name.Length == 0) return "";
            foreach (var profile in snapshot.Profiles)
                if (profile.Name == name &&
                    profile.EffectiveQualityModels.TryGetValue(quality, out var model) &&
                    model.Length > 0)
                    return StripNamespace(model);
            return "";
        }

        string LocalModel(string quality)
        {
            var runtime = cfg.OpenRuntime is { Length: > 0 } r ? r : "llama_server";
            var capability = quality switch
            {
                "premium" => "most_capable",
                "standard" => "everyday",
                "economy" => "fast_light",
                _ => ""
            };
            if (capability.Length > 0 &&
                cfg.ModelTiers.TryGetValue($"{runtime}.{capability}", out var tier) &&
                tier.Length > 0)
                return StripNamespace(tier);
            return StripNamespace(cfg.OpenModel);
        }

        var slots = new List<ModelSlot>
        {
            new(1, "Primary", SlotLabel(Resolve(ChatDestination(), ChatQuality())), First: true),
            new(2, "Secondary", SlotLabel(Resolve(DispatchDestination(), DispatchQuality())), First: false),
        };
        if (cfg.OpenModel is { Length: > 0 } open)
            slots.Add(new ModelSlot(3, "Local", StripNamespace(open), First: false));
        return slots;

        static string SlotLabel(string model) => model.Length == 0 ? "—" : model;

        // Port of stripModelNamespace (clients/cli/internal/ui/model.go): bare
        // model names only — no paths, no catalog transport prefixes.
        static string StripNamespace(string name)
        {
            if (name.Contains('/')) name = name.Split('/', '\\')[^1];
            foreach (var prefix in new[] { "llama_server:catalog:", "mistralrs:catalog:" })
                if (name.StartsWith(prefix, StringComparison.Ordinal))
                    name = name[prefix.Length..];
            var at = name.IndexOf(":catalog:", StringComparison.Ordinal);
            if (at >= 0) name = name[(at + ":catalog:".Length)..];
            return name;
        }
    }

    internal static string FormatTokens(int tokens) =>
        tokens >= 1000 ? $"{tokens / 1000.0:0.#}k" : tokens.ToString();
}
