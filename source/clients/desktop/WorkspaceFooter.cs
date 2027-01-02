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
    private string contextToolTip = "";
    private (IAgentSession Session, string Chat)? contextOwner;
    private CancellationTokenSource? contextRead;
    private IReadOnlyList<ModelSlot> modelSlots = [];
    private long footerVersion;

    public bool HasContextMeter => contextUsed.Length != 0;
    public string ContextMeter => contextMeter;
    public bool HasContextBar => contextMeter.Length != 0;
    public string ContextUsed => contextUsed;
    public string ContextMax => contextMax;
    public string ContextToolTip => contextToolTip;
    public string? ContextTip => contextToolTip.Length != 0 ? contextToolTip : null; // no empty popup
    public IReadOnlyList<ModelSlot> ModelSlots => modelSlots;

    // Whole-group descriptions for assistive tech and the footer's overflow tooltip.
    public string ContextSummary => !HasContextMeter ? ""
        : $"Context · {string.Join(" ", new[] { contextUsed, contextMax }.Where(s => s.Length != 0))}" +
          (contextToolTip.Length != 0 ? $" · {contextToolTip}" : "");
    public string ModelSummary => string.Join("\n", modelSlots.Select(slot => slot.ToolTip));

    private void FooterChanged()
    {
        Changed(nameof(ContextMeter));
        Changed(nameof(HasContextBar));
        Changed(nameof(ContextUsed));
        Changed(nameof(ContextMax));
        Changed(nameof(ContextToolTip));
        Changed(nameof(ContextTip));
        Changed(nameof(HasContextMeter));
        Changed(nameof(ContextSummary));
        Changed(nameof(ModelSlots));
        Changed(nameof(ModelSummary));
    }

    private void ShowContext(FooterContext value, (IAgentSession, string)? owner)
    {
        contextOwner = owner;
        if (value == new FooterContext(contextMeter, contextUsed, contextMax, contextToolTip)) return;
        (contextMeter, contextUsed, contextMax, contextToolTip) = (value.Meter, value.Used, value.Max, value.ToolTip);
        FooterChanged();
    }

    // Maps GetContextUsageResponse (source/proto/agent.proto) to footer text.
    //   live / snapshot: request accounting; the bar needs a known window.
    //   none + raw_tokens: the host's history-only measurement (persistence
    //     GetContextUsage returns raw_tokens with source "none" for raw and
    //     compaction snapshots) — an approximate count, never a percentage.
    //   raw_estimate: the same estimate as named by agentclient/older hosts.
    //   none without raw_tokens: nothing measured — nothing shown, never 0.
    // An empty source predates provenance fields; numbers are trusted as before.
    // Owned chats keep the live footer's presentation: durable accounting for
    // this window's own turns is not labeled "saved", and model_max is trusted.
    internal static FooterContext DescribeContext(Agent.GetContextUsageResponse report, bool owned = false,
        DateTimeOffset? now = null)
    {
        var source = report.UsageSource;
        var used = report.EstimatedRequestTokens > 0 ? report.EstimatedRequestTokens : report.TokensUsed;
        if (source is "none" or "raw_estimate")
        {
            var raw = report.RawTokens > 0 ? report.RawTokens : source == "raw_estimate" ? report.TokensUsed : 0;
            if (raw <= 0) return FooterContext.None;
            return new("", "~" + FormatTokens(raw), "tokens (approx.)",
                "Approximate · estimated from saved history, not a request measurement" + At(report, now));
        }
        if (source is not ("live" or "snapshot" or "")) return FooterContext.None;
        if (used < 0 || (source == "" && used == 0)) return FooterContext.None;
        var tip = source switch
        {
            "snapshot" when report.UsageStale => "Saved reading · stale, predates newer turns (lower bound)" + At(report, now),
            "snapshot" when !owned => "Saved reading" + At(report, now),
            "live" when report.UsageStale => "Live reading · stale (lower bound)" + At(report, now),
            _ => "",
        };
        // A saved reading with context_window_known=false carries a fallback
        // model_max; show its count only. Owned, live and legacy readings keep
        // the footer's previous behavior of trusting any reported model_max.
        var windowKnown = report.ModelMax > 0 && (report.ContextWindowKnown || owned || source is "live" or "");
        if (!windowKnown)
            return new("", FormatTokens(used), "tokens", tip.Length != 0 ? tip + " · context window unknown" : "Context window unknown");
        var pct = Math.Clamp((double)used / report.ModelMax, 0, 1);
        var fill = (int)Math.Round(pct * 8);
        return new(new string('▰', fill) + new string('▱', 8 - fill), FormatTokens(used),
            "/ " + FormatTokens(report.ModelMax), tip);
    }

    private static string At(Agent.GetContextUsageResponse report, DateTimeOffset? now)
    {
        if (report.UsageComputedAt <= 0) return "";
        try
        {
            var when = DateTimeOffset.FromUnixTimeSeconds(report.UsageComputedAt);
            return " · recorded " + (now is { } fixedNow
                ? when.ToOffset(fixedNow.Offset)
                : when.ToLocalTime()).ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (ArgumentOutOfRangeException) { return ""; }
    }

    // Refreshed on load, selection change and after each completed turn; both
    // reads are best-effort, staleness-fenced and never surface raw errors.
    // The context read is a recorded-usage query: it works for saved chats this
    // window does not own, never resumes or takes control, and is skipped in
    // read-only viewer mode. Values never outlive their chat or session.
    private async Task RefreshFooterAsync()
    {
        var version = ++footerVersion;
        var service = agent;
        var token = lifetime;
        var chatId = selected?.Id;

        contextRead?.Cancel();
        contextRead = null;
        var target = service != null && chatId != null && !Viewing ? (service, chatId) : ((IAgentSession, string)?)null;
        // A different chat, session or viewer scope never shows the previous reading.
        if (target == null || contextOwner is not { } shown || !ReferenceEquals(shown.Session, service) || shown.Chat != chatId)
            ShowContext(FooterContext.None, null);

        if (service is IUsageSession usage && target is { } scope && !token.IsCancellationRequested)
        {
            var read = contextRead = CancellationTokenSource.CreateLinkedTokenSource(token);
            try
            {
                var report = await usage.ReadContextUsageAsync(scope.Item2, read.Token);
                if (footerVersion == version && !read.IsCancellationRequested && ReferenceEquals(agent, service) &&
                    selected?.Id == chatId && !Viewing)
                    ShowContext(DescribeContext(report, Owns(scope.Item2)), scope);
            }
            catch (Exception ex) when (ex is RpcException or OperationCanceledException
                or IOException or InvalidOperationException or NotSupportedException) { }
            finally
            {
                if (ReferenceEquals(contextRead, read)) contextRead = null;
                read.Dispose();
            }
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
    // header_models.go): chips name resolved destination models — chip 1
    // always resolves the primary destination and chip 2 the secondary; the
    // chat and dispatch tasks only supply each destination's quality, as in
    // profilechain. Explicit redirects preserve that quality and may chain;
    // invalid redirects or cycles fail closed. Missing bindings stay missing
    // ("—"). Slots show bare model names, no vendor or transport namespace.
    internal static IReadOnlyList<ModelSlot> HeaderSlots(Agent.RoutingSnapshot snapshot, Agent.GetConfigResponse cfg)
    {
        var assignments = snapshot.Assignments ?? new Agent.RoutingAssignments();
        var chat = assignments.Tasks.TryGetValue("chat", out var c) ? c : null;
        var dispatch = assignments.Tasks.TryGetValue("dispatch", out var d) ? d : null;
        string ChatQuality() => chat?.Quality is { Length: > 0 } q ? q : "premium";
        string DispatchQuality() => dispatch?.Quality is { Length: > 0 } q ? q : "standard";

        string Resolve(string destination, string quality)
        {
            // Port of config.Config.ResolveDestination plus
            // ValidateDestinationRedirects (source/server/pkg/config/
            // routing.go): unknown destinations and invalid redirect edges or
            // cycles fail closed; valid edges are followed in a loop, and the
            // task's quality is preserved across hops.
            if (destination is not ("primary" or "secondary" or "local")) return "";
            var secondaryRedirect = assignments.SecondaryRedirect;
            var localRedirect = assignments.LocalRedirect;
            if (secondaryRedirect.Length > 0 && secondaryRedirect is not ("primary" or "local")) return "";
            if (localRedirect.Length > 0 && localRedirect is not ("primary" or "secondary")) return "";
            if (secondaryRedirect == "local" && localRedirect == "secondary") return "";
            while (true)
            {
                var next = destination switch
                {
                    "secondary" => secondaryRedirect,
                    "local" => localRedirect,
                    _ => "",
                };
                if (next.Length == 0) break;
                destination = next;
            }
            // DestinationProfiles (routing.go): primary binds the active cloud
            // profile and secondary the secondary cloud profile; the local
            // destination has no profile case and binds the reserved local
            // member (header_models.go). The backup name is intentionally not
            // consulted for header chips.
            var member = destination switch
            {
                "local" => "local",
                "primary" => assignments.Primary,
                _ => assignments.Secondary,
            };
            return MemberModel(member, quality);
        }

        // Port of resolveMemberModel (source/clients/cli/internal/ui/
        // tier_model.go): the reserved "local" member binds a destination to
        // the open runtime (no cloud profile ever carries that name); any
        // other member is a cloud profile resolved by effective quality.
        string MemberModel(string member, string quality) =>
            member == "local" ? LocalModel(quality) : CloudModel(member, quality);

        string CloudModel(string member, string quality)
        {
            if (member.Length == 0) return "";
            foreach (var profile in snapshot.Profiles)
            {
                if (profile.Name != member) continue;
                if (profile.EffectiveQualityModels.TryGetValue(quality, out var model) &&
                    model.Length > 0) return StripNamespace(model);
                return "";
            }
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
            new(1, "Primary", SlotLabel(Resolve("primary", ChatQuality())), First: true),
            new(2, "Secondary", SlotLabel(Resolve("secondary", DispatchQuality())), First: false),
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

    internal readonly record struct FooterContext(string Meter, string Used, string Max, string ToolTip)
    {
        internal static FooterContext None => new("", "", "", "");
    }

    internal static string FormatTokens(int tokens) =>
        tokens >= 1000 ? $"{tokens / 1000.0:0.#}k" : tokens.ToString();
}
