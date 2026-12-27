using System;
using System.Collections.Generic;
using System.IO;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Cercano.Desktop;

/// <summary>
/// Setup wizard progress, persisted with the same on-disk shape as the CLI
/// wizard (source/server/pkg/setupstate/state.go) so an interrupted run
/// started in either client resumes in the other. Credentials are never
/// stored here: API keys are committed agent-side immediately and device-code
/// sign-in lives in the agent; only choices remain.
/// </summary>
internal sealed class SetupWizardState
{
    public const int CurrentFlowVersion = 2;

    public bool ReplaceTaskOverrides { get; set; }
    public List<string> ExcludedProfiles { get; set; } = new();
    public int FlowVersion { get; set; } = CurrentFlowVersion;
    public int ResourcePage { get; set; }
    public string Preference { get; set; } = "";
    public string SecondaryProfile { get; set; } = "";
    public bool UseLocal { get; set; }
    public Dictionary<string, bool> CloudPicksEdited { get; set; } = new();
    public string Step { get; set; } = StepResources;
    public string CloudProfile { get; set; } = "";
    public string CloudProvider { get; set; } = "";
    public string AuthMethod { get; set; } = "";
    public Dictionary<string, string> TierPicks { get; set; } = new();

    public const string StepResources = "resources";
    public const string StepPreference = "preference";
    public const string StepCloud = "cloud";
    public const string StepOpen = "open";
    public const string StepDone = "done";

    public static SetupWizardState Fresh() => new();

    public static bool IsKnownStep(string step) =>
        step is StepResources or StepPreference or StepCloud or StepOpen or StepDone;

    /// <summary>
    /// Mirrors CLI resume normalization: an older or unknown flow restarts at
    /// resources; a valid progress file resumes in place, including one at
    /// the done step (the run is only complete after apply and Clear).
    /// </summary>
    public void NormalizeForResume()
    {
        if (FlowVersion != CurrentFlowVersion || !IsKnownStep(Step))
            Step = StepResources;
        if (Step == StepResources && ResourcePage == 2)
            Step = StepPreference; // Legacy v1 resource page 2 became the preference step.
        FlowVersion = CurrentFlowVersion;
    }

    /// <summary>Step sequencing mirrors the CLI wizard: preference/cloud/open
    /// advance to done; cloud/open/done step back to preference.</summary>
    public bool Advance()
    {
        switch (Step)
        {
            case StepResources:
                Step = StepPreference;
                return true;
            case StepPreference:
                if (Preference.Length == 0) return false;
                Step = StepDone;
                return true;
            case StepCloud:
                if (CloudProvider.Length == 0 || AuthMethod.Length == 0) return false;
                Step = StepDone;
                return true;
            case StepOpen:
                Step = StepDone;
                return true;
            default:
                return false;
        }
    }

    public bool Previous()
    {
        switch (Step)
        {
            case StepCloud:
            case StepOpen:
            case StepDone:
                Step = StepPreference;
                return true;
            case StepPreference:
                Step = StepResources;
                return true;
            default:
                return false;
        }
    }
}

internal sealed class SetupWizardStore
{
    private readonly string path;

    public SetupWizardStore(string? path = null) => this.path = path ?? DefaultStatePath();

    public string Path => path;

    public static string DefaultStatePath()
    {
        var overridePath = Environment.GetEnvironmentVariable("CERCANO_WIZARD_STATE");
        if (!string.IsNullOrWhiteSpace(overridePath)) return overridePath;
        var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrWhiteSpace(configHome) || !System.IO.Path.IsPathRooted(configHome))
            configHome = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return System.IO.Path.Combine(configHome, "cercano", "wizard_state.yaml");
    }

    public bool Exists => File.Exists(path);

    /// <summary>Returns null when there is no resumable progress (missing,
    /// unreadable, or no recorded step), matching CLI Load semantics.</summary>
    public SetupWizardState? Load()
    {
        try
        {
            if (!File.Exists(path)) return null;
            var yaml = File.ReadAllText(path);
            if (yaml.Trim().Length == 0) return null;
            var state = new DeserializerBuilder()
                .WithNamingConvention(UnderscoredNamingConvention.Instance)
                .IgnoreUnmatchedProperties()
                .Build()
                .Deserialize<SetupWizardState?>(yaml);
            if (state is null || string.IsNullOrEmpty(state.Step)) return null;
            return state;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (YamlDotNet.Core.YamlException)
        {
            return null;
        }
    }

    public void Save(SetupWizardState state)
    {
        var yaml = new SerializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .Build()
            .Serialize(state);
        var destination = System.IO.Path.GetFullPath(path);
        var directory = System.IO.Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = System.IO.Path.Combine(directory, $".wizard-state-{Guid.NewGuid():N}.tmp");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        var ownsTemporaryFile = false;
        try
        {
            using (var stream = new FileStream(temporaryPath, options))
            {
                ownsTemporaryFile = true;
                using var writer = new StreamWriter(stream);
                writer.Write(yaml);
            }

            // A same-directory rename replaces the destination entry, not a symlink's target.
            File.Move(temporaryPath, destination, overwrite: true);
            ownsTemporaryFile = false;
        }
        finally
        {
            if (ownsTemporaryFile)
            {
                try { File.Delete(temporaryPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    public void Clear()
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
