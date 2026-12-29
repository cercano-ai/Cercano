using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Grpc.Core;

namespace Cercano.Desktop;

// One explicitly selected owner and terminal, retained across transport changes.
internal sealed class PinnedHost
{
    private sealed class Selection
    {
        public string? Endpoint { get; init; }
        public string? TokenFile { get; init; }
        public Agent.LifecycleIdentity? Identity { get; init; }
        public string? Conversation { get; init; }
        public string? Epoch { get; init; }
        public string? LaunchOperation { get; init; }
        public string? OperationFile { get; init; }
        public string? ConfigAuthority { get; init; }
        public bool? Fixture { get; init; }
    }

    private readonly Agent.LifecycleIdentity identity;
    private readonly Agent.LifecycleOwner owner;
    private readonly string secret;
    private readonly bool installed;
    internal Agent.LifecycleIdentity Requester => identity.Clone();
    private readonly string terminal = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    private readonly SemaphoreSlim deliveryGate = new(1, 1);
    private string? launchOperation, operationFile;

    private PinnedHost(string address, string secret, Agent.LifecycleIdentity identity, Agent.LifecycleOwner owner,
        string? launchOperation = null, string? operationFile = null, bool installed = false)
    {
        Address = address;
        this.secret = secret;
        this.installed = installed;
        this.identity = identity;
        this.owner = owner;
        this.launchOperation = launchOperation;
        this.operationFile = operationFile;
    }

    public string Address { get; }
    // Another client may have left work running under this existing ownership.
    internal bool LiveOwner { get; set; }
    private bool ExactBuild { get; init; }
    internal string StoreIdentity => identity.Store;
    public string Conversation => owner.Conversation;
    internal DraftTarget DesktopDraftTarget => new(identity.Store, identity.Host, owner.Conversation, owner.Epoch);

    // The delivery control uses only the two development authentication headers.
    public Metadata Authentication => new()
    {
        { "x-cercano-development-host", identity.Host },
        { "x-cercano-development-token", secret }
    };

    public Metadata Headers => new()
    {
        { "x-cercano-development-host", identity.Host },
        { "x-cercano-development-token", secret },
        { "cercano-host-instance", identity.Host },
        { "cercano-conversation-id", owner.Conversation },
        { "cercano-ownership-epoch", owner.Epoch },
        { "cercano-terminal-attachment", terminal }
    };

    private static Selection ReadSelection(string path, bool installed)
    {
        var selection = JsonSerializer.Deserialize<Selection>(File.ReadAllBytes(path),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (installed && selection?.Fixture == true)
            throw new InvalidDataException("Installed sessions cannot use fixture hosts.");
        if (selection?.Identity is not { Host.Length: > 0, Build.Length: > 0, Contract.Length: > 0,
                Schema: > 0, Store.Length: > 0 })
            throw new InvalidDataException("Complete exact development host identity required.");
        return selection;
    }

    public static PinnedHost Load(string path, bool installed = false)
    {
        var selection = ReadSelection(path, installed);
        if (string.IsNullOrEmpty(selection.Conversation) || string.IsNullOrEmpty(selection.Epoch))
            throw new InvalidDataException("Incomplete pinned session; preserve any launch receipt.");
        if (string.IsNullOrEmpty(selection.TokenFile) || selection.TokenFile.Contains('\0'))
            throw new InvalidDataException("Development token file required.");
        var address = LoopbackAddress(selection.Endpoint ?? "");
        return new(address, ReadToken(selection.TokenFile), selection.Identity!,
            new() { Host = selection.Identity!.Host, Conversation = selection.Conversation, Epoch = selection.Epoch },
            selection.LaunchOperation, selection.OperationFile, installed);
    }

    // The latest published target (the launcher's current-target.json) names a
    // host and a launch operation but never a conversation or epoch. Resolves
    // the state directory from CERCANO_DEVELOPMENT_STATE, else the shared
    // config home, matching the terminal's latest-selection discovery.
    public static PinnedHost FromLatest()
    {
        var state = Environment.GetEnvironmentVariable("CERCANO_DEVELOPMENT_STATE");
        string directory;
        if (!string.IsNullOrEmpty(state) && Path.IsPathFullyQualified(state))
            directory = state;
        else
        {
            var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (string.IsNullOrEmpty(configHome) || !Path.IsPathFullyQualified(configHome))
                configHome = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            directory = Path.Combine(configHome, "cercano");
        }
        var latest = ReadSelection(Path.Combine(directory, "current-target.json"), installed: false);
        if (latest.Identity is not { } target ||
            string.IsNullOrEmpty(latest.TokenFile) || latest.TokenFile.Contains('\0'))
            throw new InvalidDataException("No published development host found; launch the agent first.");
        return new(LoopbackAddress(latest.Endpoint ?? ""), ReadToken(latest.TokenFile), target.Clone(),
            new() { Host = target.Host });
    }

    // Publication selects a coordinator, never a conversation or launch receipt.
    internal Agent.LifecycleRecoverySelection LatestDestination()
    {
        if (!Path.IsPathFullyQualified(identity.Store))
            throw new InvalidOperationException("Reopen requires an absolute store path.");
        var directory = Path.GetDirectoryName(Path.GetFullPath(identity.Store)) ?? Path.GetPathRoot(identity.Store)!;
        var latest = ReadSelection(Path.Combine(directory, "current-target.json"), installed);
        var target = latest.Identity!;
        if (target.Store != identity.Store || target.Contract != identity.Contract || target.Schema != identity.Schema)
            throw new InvalidDataException("Latest host has incompatible store or contract.");
        if (string.IsNullOrEmpty(latest.TokenFile) || latest.TokenFile.Contains('\0'))
            throw new InvalidDataException("Development token file required.");
        _ = LoopbackAddress(latest.Endpoint ?? "");
        return new() { Identity = target, Endpoint = latest.Endpoint!, TokenFile = latest.TokenFile };
    }

    internal PinnedHost Destination(Agent.LifecycleRecoverySelection target, Agent.LifecycleOwner owner) =>
        new(LoopbackAddress(target.Endpoint), ReadToken(target.TokenFile), target.Identity.Clone(), owner.Clone(), installed: installed);

    // Routes only to the exact owner named by a validated offer, using the same
    // private host records as the coordinator. Null means no record is published;
    // an unsafe, ambiguous or different record is an error, never a missing owner.
    internal PinnedHost? FindLiveOwner(Agent.LifecycleIdentity source, Agent.LifecycleOwner owner)
    {
        var directory = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(identity.Store))!, "hosts");
        if (!Directory.Exists(directory)) return null;
        RequirePrivate(directory, 0x4000, "Host records");
        Selection? found = null;
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            RequirePrivate(path, 0x8000, "Host record");
            var record = JsonSerializer.Deserialize<Selection>(File.ReadAllBytes(path),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (record?.Identity?.Host != source.Host) continue;
            if (found != null) throw new InvalidDataException("Ambiguous live owner record.");
            found = record;
        }
        if (found == null) return null;
        if (!source.Equals(found.Identity) || source.Store != identity.Store || source.Contract != identity.Contract ||
            source.Schema != identity.Schema || owner.Host != source.Host || installed && found.Fixture == true ||
            string.IsNullOrEmpty(found.TokenFile) || found.TokenFile.Contains('\0'))
            throw new InvalidDataException("Live owner record does not match the verified owner.");
        return new(LoopbackAddress(found.Endpoint ?? ""), ReadToken(found.TokenFile), source.Clone(), owner.Clone(),
            installed: installed) { LiveOwner = true, ExactBuild = true };
    }

    // This session's own host already has the chat; keep its address and credentials.
    // Not marked live: a running reply holds its client's terminal attachment, so an
    // attach without takeover proves none is running. A takeover marks it live.
    internal PinnedHost OwnLiveOwner(Agent.LifecycleIdentity source, Agent.LifecycleOwner owner)
    {
        if (!identity.Equals(source) || owner.Host != identity.Host)
            throw new InvalidDataException("Live owner does not match this session's host.");
        return new(Address, secret, identity.Clone(), owner.Clone(), installed: installed) { ExactBuild = true };
    }

    internal static Metadata ControlAuthentication(Agent.LifecycleRecoverySelection target) => new()
    {
        { "x-cercano-development-host", target.Identity.Host },
        { "x-cercano-development-token", ReadToken(target.TokenFile) }
    };

    internal static string LoopbackAddress(string endpoint)
    {
        var split = endpoint.LastIndexOf(':');
        var host = split > 0 ? endpoint[..split] : "";
        bool bracketed = host.StartsWith('[') && host.EndsWith(']');
        if (bracketed) host = host[1..^1];
        // IPAddress also accepts abbreviated, octal and integer IPv4 literals;
        // Go's net.ParseIP does not. Never pass unparsed authority text to HTTP.
        if (endpoint.Contains('\0') || host.Contains('%') || host.Contains('[') || host.Contains(']') ||
            (!bracketed && host.Contains(':')) || !IPAddress.TryParse(host, out var ip) ||
            (!host.Contains(':') && host != ip.ToString()) || !IPAddress.IsLoopback(ip) ||
            !ushort.TryParse(endpoint.AsSpan(split + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port == 0)
            throw new InvalidDataException("Authenticated development endpoint must be literal loopback TCP.");
        return new IPEndPoint(ip, port).ToString();
    }

    // File.GetUnixFileMode omits the file type. Check type and permissions
    // together without following links or opening a FIFO/device for reading.
    // Darwin struct stat and Linux struct statx have different mode offsets.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct FileStatus
    {
        [FieldOffset(4)] public ushort DarwinMode;
        [FieldOffset(0)] public uint LinuxMask;
        [FieldOffset(28)] public ushort LinuxMode;
    }

    [DllImport("libc", EntryPoint = "lstat")]
    private static extern int DarwinLStat(string path, out FileStatus status);
    [DllImport("libc", EntryPoint = "lstat$INODE64")]
    private static extern int DarwinLStat64(string path, out FileStatus status);
    [DllImport("libc", EntryPoint = "statx")]
    private static extern int LinuxStatX(int directory, string path, int flags, uint mask, out FileStatus status);

    private static void RequirePrivate(string path, int type, string description)
    {
        ushort mode;
        if (OperatingSystem.IsMacOS())
        {
            FileStatus status;
            var result = RuntimeInformation.ProcessArchitecture == Architecture.X64
                ? DarwinLStat64(path, out status) : DarwinLStat(path, out status);
            if (result != 0) throw new IOException("Cannot inspect private file.");
            mode = status.DarwinMode;
        }
        else if (OperatingSystem.IsLinux())
        {
            const int atCurrentDirectory = -100, noFollow = 0x100;
            const uint typeAndMode = 3;
            if (LinuxStatX(atCurrentDirectory, path, noFollow, typeAndMode, out var status) != 0 ||
                (status.LinuxMask & typeAndMode) != typeAndMode)
                throw new IOException("Cannot inspect private file.");
            mode = status.LinuxMode;
        }
        else throw new PlatformNotSupportedException("Cannot verify private Unix file permissions.");

        if ((mode & 0xf000) != type || (mode & 0x3f) != 0)
            throw new InvalidDataException($"{description} must be private and must not be a link.");
    }

    private static string ReadToken(string path)
    {
        // Inspect the same normalized path used by File.ReadAllBytes.
        path = Path.GetFullPath(path);
        RequirePrivate(path, 0x8000, "Development token");
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length != 64 || !bytes.All(b => char.IsAsciiHexDigit((char)b)))
            throw new InvalidDataException("Invalid development token file.");
        return Encoding.ASCII.GetString(bytes);
    }

    public async Task DeliverAsync(Agent.Agent.AgentClient client, CancellationToken token)
    {
        await deliveryGate.WaitAsync(token);
        try
        {
            if (string.IsNullOrEmpty(launchOperation)) return;
            using var call = client.LifecycleAcquireAsync(new()
            {
                Target = identity.Clone(), Owner = owner.Clone(), LaunchOperation = launchOperation, LaunchAction = "deliver"
            }, deadline: DateTime.UtcNow.AddSeconds(10), cancellationToken: token);
            var reply = await call.ResponseAsync;
            if (reply is null || !identity.Equals(reply.Identity) || !owner.Equals(reply.Owner) ||
                reply.Receipt != launchOperation || reply.Pending)
                throw new InvalidOperationException($"Ambiguous launch delivery; preserve {operationFile}; do not abort.");
            // Even if subsequent validation fails, never redeliver an acknowledged launch.
            launchOperation = operationFile = null;
        }
        catch (RpcException error)
        {
            error.Data["LaunchDelivery"] = $"Unresolved; preserve {operationFile}; do not abort.";
            throw;
        }
        finally { deliveryGate.Release(); }
    }

    public Task<PinnedHost> AcquireFreshAsync(Agent.Agent.AgentClient control, CancellationToken token) =>
        AcquireConversationAsync(control, Guid.NewGuid().ToString(), token);

    // Ordinary acquisition on this exact host; no resume, transfer, or recovery.
    internal async Task<PinnedHost> AcquireConversationAsync(Agent.Agent.AgentClient control, string conversation,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var call = control.LifecycleAcquireAsync(new()
        {
            Target = identity.Clone(), Owner = new() { Conversation = conversation }
        }, deadline: DateTime.UtcNow.AddSeconds(10), cancellationToken: token);
        var reply = await call.ResponseAsync.ConfigureAwait(false);
        if (reply is null || reply.Pending || !identity.Equals(reply.Identity) ||
            reply.Owner is not { Epoch.Length: > 0 } acquired ||
            acquired.Conversation != conversation || acquired.Host != identity.Host)
            throw new InvalidOperationException("Fresh acquisition returned invalid ownership.");

        // New owner and terminal, but the same in-memory authority; no launch receipt to deliver.
        return new(Address, secret, identity.Clone(), acquired.Clone(), installed: installed);
    }

    public async Task ValidateAsync(Agent.Agent.AgentClient client, CancellationToken token)
    {

        var deadline = DateTime.UtcNow.AddSeconds(2);
        using var lookup = client.GetDevelopmentHostIdentityAsync(new(), deadline: deadline, cancellationToken: token);
        var host = await lookup.ResponseAsync;
        if (host.HostInstance != identity.Host || host.Contract != identity.Contract || host.SchemaVersion != identity.Schema ||
            ExactBuild && host.Build != identity.Build)
            throw new InvalidOperationException("Pinned host identity/contract/schema mismatch; explicit resume required.");
        if (host.Retired) throw Refused(Agent.RetainedSessionState.Retired);
        using var check = client.CheckRetainedSessionAsync(new()
        {
            HostInstance = identity.Host, ConversationId = owner.Conversation, OwnershipEpoch = owner.Epoch
        }, deadline: deadline, cancellationToken: token);
        var state = (await check.ResponseAsync).State;
        if (state != Agent.RetainedSessionState.Retained)
            throw Refused(state);
    }

    private static InvalidOperationException Refused(Agent.RetainedSessionState state) =>
        new($"Pinned session refused ({state}); explicit resume required.") { Data = { ["RetainedState"] = state } };

    // Deliberate quit only. Transport disposal/loss must leave ownership intact.
    public async Task ReleaseAsync(Agent.Agent.AgentClient client, CancellationToken token)
    {
        using var call = client.LifecycleReleaseAsync(new()
        {
            Target = identity.Clone(), Source = identity.Clone(), Owner = owner.Clone()
        }, deadline: DateTime.UtcNow.AddSeconds(10), cancellationToken: token);
        var reply = await call.ResponseAsync ?? throw new InvalidOperationException("Session release incomplete.");
        if (reply.Pending)
            Console.Error.WriteLine("cercano: release accepted; in-flight writes still draining in the host");
    }
}
