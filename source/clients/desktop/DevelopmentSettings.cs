using System.Globalization;
using Avalonia.Controls;
using Wire = global::Agent;
using static Cercano.Desktop.SettingsUi;

namespace Cercano.Desktop;

// The terminal's Development Tools fields. Checks holds a canonical comma-separated list.
internal sealed record DevelopmentSettings(decimal? ToolSteps, bool Compaction, bool ElisionOnly, bool ElideResults,
    bool LossyElision, decimal? RawDays, decimal? CompactedDays, bool KeepForever, string Checks)
{
    // Keep in sync with knownWatchdogChecks in cli/internal/ui/settings_build.go.
    internal static readonly string[] KnownChecks = ["systematic-debugging", "design-decisions", "verification-strategy",
        "compute-before-simulate", "commit-checkpoint", "plain-english", "worktree-first", "follow-through"];

    // Proto3 omits false and zero. Field 34 is newer than all of these fields, so only an agent
    // that sets it proves that an omitted value is a real setting and not missing support.
    internal static DevelopmentSettings? Read(Wire.GetConfigResponse config) => !config.SupportsLlamaSettings ? null :
        new(config.ToolLoopMaxIterations, config.CompactionEnabled, config.ToolElisionOnly, config.ElideToolResults,
            config.LossyToolElision, config.RawRetentionDays, config.CompactedRetentionDays, config.KeepForever,
            Canonical(config.WatchdogChecks.Split(',')));

    // Known checks in terminal order, then checks this client does not know, so a save keeps them.
    internal static string Canonical(IEnumerable<string> checks)
    {
        var names = checks.Select(name => name.Trim()).Where(name => name != "").Distinct().ToArray();
        return string.Join(',', KnownChecks.Where(names.Contains).Concat(names.Except(KnownChecks)));
    }

    private Wire.UpdateConfigRequest Encode() => new()
    {
        ToolLoopMaxIterations = Number(ToolSteps), CompactionEnabled = Flag(Compaction), ToolElisionOnly = Flag(ElisionOnly),
        ElideToolResults = Flag(ElideResults), LossyToolElision = Flag(LossyElision), RawRetentionDays = Number(RawDays),
        CompactedRetentionDays = Number(CompactedDays), KeepForever = Flag(KeepForever),
        WatchdogChecks = Checks == "" ? "-" : Checks
    };

    internal void AddChanges(DevelopmentSettings draft, Wire.UpdateConfigRequest patch)
    {
        if (ToolSteps != draft.ToolSteps && !Whole(draft.ToolSteps, -1))
            throw new ArgumentException("Enter a whole number of tool steps, or -1 for no limit.");
        if (RawDays != draft.RawDays && !Whole(draft.RawDays, 0) || CompactedDays != draft.CompactedDays && !Whole(draft.CompactedDays, 0))
            throw new ArgumentException("Enter retention as a whole number of days, 0 or more.");
        Wire.UpdateConfigRequest before = Encode(), after = draft.Encode();
        foreach (var field in Wire.UpdateConfigRequest.Descriptor.Fields.InDeclarationOrder())
            if (field.Accessor.GetValue(after) is string value && value != (string)field.Accessor.GetValue(before))
                field.Accessor.SetValue(patch, value);
    }

    private static readonly Google.Protobuf.Reflection.FieldDescriptor[] Fields =
        Wire.UpdateConfigRequest.Descriptor.Fields.InDeclarationOrder().Where(field => field.Accessor.GetValue(
            new DevelopmentSettings(0, false, false, false, false, 0, 0, false, "").Encode()) is string { Length: > 0 }).ToArray();

    internal static bool Confirms(DevelopmentSettings? saved, Wire.UpdateConfigRequest patch)
    {
        var actual = saved?.Encode();
        return Fields.All(field => field.Accessor.GetValue(patch) is "" ||
            actual != null && Equals(field.Accessor.GetValue(patch), field.Accessor.GetValue(actual)));
    }

    private static bool Whole(decimal? value, int minimum) =>
        value >= minimum && value <= int.MaxValue && value == decimal.Truncate(value.Value);
    private static string Number(decimal? value) => value?.ToString("0", CultureInfo.InvariantCulture) ?? "";
    private static string Flag(bool value) => value ? "true" : "false";
}

public sealed partial class GeneralSettings
{
    private readonly ToggleSwitch compaction = Switch(), elisionOnly = Switch(), elideResults = Switch(),
        lossyElision = Switch(), keepForever = Switch();
    private readonly NumericUpDown toolSteps = Number(-1), rawDays = Number(0), compactedDays = Number(0);
    private readonly ToggleSwitch[] checks = [.. DevelopmentSettings.KnownChecks.Select(_ => Switch())];
    private readonly TextBlock developmentSupport = Text("");

    private IEnumerable<ToggleSwitch> DevelopmentSwitches => [compaction, elisionOnly, elideResults, lossyElision, keepForever, .. checks];
    private NumericUpDown[] DevelopmentNumbers => [toolSteps, rawDays, compactedDays];

    private Control DevelopmentGroups() => Stack(24,
        Group("Watchdog checks", [.. DevelopmentSettings.KnownChecks.Select((name, i) =>
            Row(char.ToUpperInvariant(name[0]) + name[1..].Replace('-', ' '), "", checks[i]))]),
        Group("Agent loop", Row("Maximum tool steps", "Model requests per turn. Use -1 for no limit.", toolSteps)),
        Group("Context management",
            Row("Compact conversations", "Summarize older turns when a conversation grows.", compaction),
            Row("Elide tool results only", "Shorten old tool results instead of summarizing turns.", elisionOnly),
            Row("Remove superseded tool results", "Drop results that a later call replaced.", elideResults),
            Row("Keep recent tool results only", "Replace older results with a short note.", lossyElision)),
        Group("Data retention",
            Row("Keep forever", "Do not delete old conversation data.", keepForever),
            Row("Raw data retention", "Days to keep raw conversation data.", rawDays),
            Row("Compacted data retention", "Days to keep compacted conversation data.", compactedDays)),
        developmentSupport);

    private DevelopmentSettings? DraftDevelopment()
    {
        if (config.State.Values?.Development is not { } saved) return null;
        var unknown = saved.Checks.Split(',').Except(DevelopmentSettings.KnownChecks);
        return new(toolSteps.Value, compaction.IsChecked == true, elisionOnly.IsChecked == true, elideResults.IsChecked == true,
            lossyElision.IsChecked == true, rawDays.Value, compactedDays.Value, keepForever.IsChecked == true,
            DevelopmentSettings.Canonical(DevelopmentSettings.KnownChecks.Where((_, i) => checks[i].IsChecked == true).Concat(unknown)));
    }

    private void RenderDevelopment(GeneralState state)
    {
        var saved = state.Values?.Development;
        toolSteps.Value = saved?.ToolSteps;
        rawDays.Value = saved?.RawDays;
        compactedDays.Value = saved?.CompactedDays;
        compaction.IsChecked = saved?.Compaction;
        elisionOnly.IsChecked = saved?.ElisionOnly;
        elideResults.IsChecked = saved?.ElideResults;
        lossyElision.IsChecked = saved?.LossyElision;
        keepForever.IsChecked = saved?.KeepForever;
        var active = saved?.Checks.Split(',') ?? [];
        for (var i = 0; i < checks.Length; i++) checks[i].IsChecked = active.Contains(DevelopmentSettings.KnownChecks[i]);
        void Enable(string name, params Control[] fields)
        {
            foreach (var field in fields) field.IsEnabled = saved != null && state.CanEdit(name);
        }
        Enable("tool_loop_max_iterations", toolSteps);
        Enable("compaction_enabled", compaction);
        Enable("tool_elision_only", elisionOnly);
        Enable("elide_tool_results", elideResults);
        Enable("lossy_tool_elision", lossyElision);
        Enable("raw_retention_days", rawDays);
        Enable("compacted_retention_days", compactedDays);
        Enable("keep_forever", keepForever);
        Enable("watchdog_checks", checks);
        developmentSupport.Text = "Update the agent to edit these settings.";
        developmentSupport.IsVisible = state.Values is { Development: null };
    }

    private static NumericUpDown Number(int minimum)
    {
        var field = new NumericUpDown { Minimum = minimum, Maximum = int.MaxValue, Width = 140, FormatString = "0", Increment = 1 };
        field.Bind(NumericUpDown.BackgroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Deep"));
        return field;
    }
}
