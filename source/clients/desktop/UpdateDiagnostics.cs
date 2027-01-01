using System.ComponentModel;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Cercano.Desktop;

internal enum UpdateStep { Preflight, DesktopBuild, Agent, Validation, Relaunch }

// The updater process operation in flight when an I/O error was raised, if known.
internal enum UpdateOperation { None, StartProcess, CloseInput, ReadProgress, ReadResult, WaitForExit }

// Reason is always fixed text, optionally with a compiler code and a source file
// name and line. Raw output, paths and exception messages never get here.
internal sealed class UpdateFailure(UpdateStep step, string reason, int? exitCode = null) : Exception(reason)
{
    internal const string ChatChanged = "The chat changed or this client lost control of it during the update.";

    internal UpdateStep Step => step;
    internal string Reason => reason;
    internal int? ExitCode => exitCode;
    internal DateTimeOffset Utc { get; } = DateTimeOffset.UtcNow;

    internal string StepName => step switch
    {
        UpdateStep.Preflight => "preflight checks",
        UpdateStep.DesktopBuild => "desktop app build",
        UpdateStep.Agent => "agent build and start",
        UpdateStep.Validation => "agent session validation",
        _ => "app relaunch"
    };

    // Safe to copy or share: the same fields as the log entry.
    internal string Details => $"Cercano update failed\nTime (UTC): {Utc:yyyy-MM-dd HH:mm:ss}\nStep: {StepName}\nReason: {reason}" +
        (exitCode is { } code ? $"\nExit status: {code}" : "");

    internal static UpdateFailure From(Exception error, UpdateStep step, UpdateOperation operation = UpdateOperation.None) =>
        error as UpdateFailure ?? new(step, error switch
    {
        Win32Exception when step == UpdateStep.Preflight => "Python 3 could not be started. Check that python3 is installed.",
        Win32Exception => "A required program could not be started.",
        UnauthorizedAccessException => "Permission was denied for a required file.",
        InvalidDataException or JsonException => "A required file had unexpected content.",
        IOException io => Io(io, operation),
        _ => $"Unexpected error ({error.GetType().Name})."
    });

    // Fixed wording per operation plus, at most, a numeric OS error code.
    private static string Io(IOException error, UpdateOperation operation)
    {
        var missing = error is FileNotFoundException or DirectoryNotFoundException;
        var action = operation switch
        {
            UpdateOperation.StartProcess => "The updater process could not be started",
            UpdateOperation.CloseInput => "The updater input could not be closed",
            UpdateOperation.ReadProgress => "The updater progress output could not be read",
            UpdateOperation.ReadResult => "The updater result could not be read",
            UpdateOperation.WaitForExit => "The updater process could not be waited for",
            _ => null
        };
        if (action == null)
            return missing ? "A required file or folder was not found." : "A required file could not be read or written.";
        if (missing) return action + " because a required file or folder was not found.";
        return ErrorCode(error.HResult) is { } code ? $"{action} (error {code})." : action + ".";
    }

    // Keeps Unix errno values and Win32 codes wrapped in an HRESULT. Managed
    // HRESULTs such as the generic COR_E_IO say nothing beyond the type.
    private static int? ErrorCode(int hresult) => hresult switch
    {
        > 0 and < 4096 => hresult,
        _ when ((uint)hresult & 0xFFFF0000u) == 0x80070000u && (hresult & 0xFFFF) != 0 => hresult & 0xFFFF,
        _ => null
    };
}

// Classifies updater output as it streams. Only allowlisted facts are retained.
internal sealed partial class UpdateOutput
{
    private const int MaxReasons = 3;
    private readonly List<string> reasons = [];
    private int? childExit;

    internal UpdateStep Step { get; set; } = UpdateStep.Preflight;
    internal UpdateOperation Operation { get; set; }

    internal UpdateFailure Failure(int exitCode) => new(Step, reasons.Count > 0 ? string.Join(" ", reasons)
        : "The step failed without a recognized error. Run the build in a terminal to see its full output.", childExit ?? exitCode);

    internal void Observe(string line)
    {
        UpdateStep? next = line switch
        {
            "cercano-update:desktop" => UpdateStep.DesktopBuild,
            "cercano-update:agent" => UpdateStep.Agent,
            "cercano-update:validate" => UpdateStep.Validation,
            _ => null
        };
        if (next is { } step)
        {
            Step = step;
            reasons.Clear(); // noise from a step that succeeded is not the cause
            childExit = null;
            return;
        }
        if (line.Length > 4096) line = line[..4096];
        if (ChildExit().Match(line) is { Success: true } exit) childExit = int.Parse(exit.Groups[1].Value);
        else if (reasons.Count < MaxReasons && Classify(line) is { } reason && !reasons.Contains(reason)) reasons.Add(reason);
    }

    private static string? Classify(string line)
    {
        if (DotnetError().Match(line) is { Success: true } dotnet)
        {
            var code = dotnet.Groups["code"].Value;
            var meaning = Meanings.TryGetValue(code, out var known) ? $" ({known})" : "";
            var place = dotnet.Groups["file"].Success ? $" at {dotnet.Groups["file"].Value}:{dotnet.Groups["line"].Value}" : "";
            return $"Build error {code}{meaning}{place}.";
        }
        if (NativeError().Match(line) is { Success: true } native)
            return $"Compile error at {native.Groups["file"].Value}:{native.Groups["line"].Value}.";
        foreach (var (phrase, reason) in Known)
            if (line.Contains(phrase, StringComparison.Ordinal)) return reason;
        return null;
    }

    // Compiler messages can quote source text, so only the code is used, with our own wording.
    private static readonly Dictionary<string, string> Meanings = new()
    {
        ["CS0029"] = "incompatible types", ["CS0103"] = "unknown name", ["CS0117"] = "unknown member",
        ["CS0234"] = "unknown namespace or type", ["CS0246"] = "unknown type", ["CS0535"] = "interface member not implemented",
        ["CS1002"] = "missing semicolon", ["CS1061"] = "unknown member", ["CS1501"] = "wrong number of arguments",
        ["CS1503"] = "wrong argument type", ["CS1513"] = "missing closing brace", ["CS7036"] = "missing argument",
        ["MSB3073"] = "a build command failed", ["NETSDK1045"] = "this .NET SDK is too old",
        ["NU1101"] = "package not found", ["NU1301"] = "package source unreachable"
    };

    private const string Launcher = "The installed Cercano launcher could not be used. Reinstall it.";
    private const string Changed = "Source files changed during the build. Wait for edits to finish.";
    private const string Selection = "The launcher returned an invalid agent session.";
    private const string NoDotnet = "The .NET SDK was not found. Check that dotnet is on PATH.";
    private const string NoGo = "The Go toolchain was not found. Check that go is on PATH.";
    private const string Xcode = "Xcode command line tools are unavailable. Install or select them.";
    private const string Host = "The new agent host did not become ready.";
    private const string NotPrepared = "Agent state is not prepared. Run cercano in a terminal first.";

    // Phrases printed by update-desktop.py, the build scripts and the agent launcher.
    private static readonly (string Phrase, string Reason)[] Known =
    [
        ("another desktop update is already running", "Another desktop update is already running."),
        ("CERCANO_DEVELOPMENT_STATE must be", "The agent state folder is unavailable."),
        ("installed launcher", Launcher),
        ("agent repository", "The agent source folder is unavailable."),
        ("can't open file", "The update script could not be opened."),
        ("embeds Chromium but the local Chromium build is missing", "The local Chromium build is missing."),
        ("error: missing input", "A Chromium build input is missing."),
        ("error: missing built helpers", "A Chromium build input is missing."),
        ("CEF_CHECK_SIGN_ID is set", "CEF_CHECK_SIGN_ID is set. Unset it."),
        ("Unsupported Mac architecture", "This Mac architecture is not supported."),
        ("dotnet: command not found", NoDotnet), ("dotnet: not found", NoDotnet),
        ("go: command not found", NoGo), ("No such file or directory: 'go'", NoGo),
        ("Go build tool must resolve", NoGo),
        ("xcrun: error", Xcode), ("invalid active developer path", Xcode),
        ("desktop update requires existing prepared state", NotPrepared),
        ("prepared database and explicit config.yaml required", NotPrepared),
        ("desktop update requires compatible store", "The conversation database needs an upgrade. Run cercano in a terminal first."),
        ("directory must be private and owned", "Agent state permissions are too open."),
        ("compatible database and config must be private", "Agent state permissions are too open."),
        ("source changed while taking build snapshot", Changed),
        ("source/build inputs changed during build", Changed),
        ("source/build fingerprint changed", Changed),
        ("requested Darwin signing unavailable", "Code signing is unavailable."),
        ("host not ready", Host), ("replacement host unavailable", Host),
        ("replacement attempt did not become ready", Host),
        ("launcher did not report exactly one selection", Selection), ("launcher selection", Selection),
        ("No space left on device", "The disk is full."),
        ("Permission denied", "Permission was denied for a required file.")
    ];

    [GeneratedRegex(@"\Aupdate-desktop: (?:desktop build|agent desktop update) failed \(exit (-?[0-9]{1,3})\)\z")]
    private static partial Regex ChildExit();

    [GeneratedRegex(@"(?:(?<file>[A-Za-z0-9_.-]{1,80}\.(?:cs|axaml|csproj|props|targets|proto))\((?<line>[0-9]{1,7})(?:,[0-9]{1,7}){0,3}\)\s?)?: error (?<code>(?:CS|CA|NU|NETSDK|MSB|AVLN)[0-9]{3,5})\b")]
    private static partial Regex DotnetError();

    [GeneratedRegex(@"(?<![A-Za-z0-9_.-])(?:(?<file>[A-Za-z0-9_.-]{1,80}\.go):(?<line>[0-9]{1,7}):[0-9]{1,7}: |(?<file>[A-Za-z0-9_.-]{1,80}\.(?:m|h|c)):(?<line>[0-9]{1,7}):[0-9]{1,7}: (?:fatal )?error: )")]
    private static partial Regex NativeError();
}

// Private, bounded, best-effort record of failed updates, one JSON object per line.
internal sealed class UpdateLog(Func<string> logRoot, int maxBytes = UpdateLog.MaxBytes)
{
    internal const int MaxBytes = 64 * 1024;
    internal const string FileName = "desktop-update.log";

    // Shown to the user without the account name.
    internal static string Location => (OperatingSystem.IsMacOS() ? "~/Library/Logs/" : "") + "Cercano/Diagnostics/" + FileName;

    private sealed record Entry(DateTimeOffset Utc, UpdateStep Step, string Reason, int? ExitStatus);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // A slow or unavailable disk must not keep the chat locked.
    internal async Task<bool> SaveAsync(UpdateFailure failure)
    {
        try { return await Task.Run(() => Save(failure)).WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (Exception) { return false; }
    }

    private bool Save(UpdateFailure failure)
    {
        var root = logRoot();
        if (!Path.IsPathFullyQualified(root)) return false;
        var directory = Path.Combine(root, "Cercano", "Diagnostics");
        var path = Path.Combine(directory, FileName);
        var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
        const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else
        {
            Directory.CreateDirectory(directory, owner | UnixFileMode.UserExecute);
            options.UnixCreateMode = owner;
        }
        if (new FileInfo(path).LinkTarget != null) return false;
        var line = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
            new Entry(failure.Utc, failure.Step, failure.Reason, failure.ExitCode), Json) + "\n");
        if (line.Length > maxBytes) return false;

        using var stream = new FileStream(path, options);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(stream.SafeFileHandle, owner);
        if (stream.Length + line.Length > maxBytes)
        {
            // Keep the newest whole entries, in at most half the limit.
            var keep = (int)Math.Min(stream.Length, Math.Min(maxBytes / 2, maxBytes - line.Length));
            var tail = new byte[keep];
            stream.Seek(-keep, SeekOrigin.End);
            stream.ReadExactly(tail);
            var start = Array.IndexOf(tail, (byte)'\n') + 1;
            stream.SetLength(0);
            if (start > 0) stream.Write(tail, start, keep - start);
        }
        stream.Seek(0, SeekOrigin.End);
        stream.Write(line);
        return true;
    }
}
