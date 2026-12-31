using System.Collections.ObjectModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

[assembly: InternalsVisibleTo("Cercano.Desktop.Tests")]

namespace Cercano.Desktop;

/// Kind of request a native browser adapter asks the policy about.
internal enum PreviewRequestKind
{
    Document,
    Subresource,
    Fetch,
    Worker,
    Frame,
    WebSocket,
    Popup,
    Download,
    ExternalProtocol,
    DeviceAccess,
}

internal enum PreviewDecisionKind { ServeLocal, AllowNetwork, Deny }

internal sealed record PreviewDecision(PreviewDecisionKind Kind, string Reason, GeneratedPreviewResource? Resource = null)
{
    public bool Allowed => Kind != PreviewDecisionKind.Deny;
    internal static PreviewDecision Deny(string reason) => new(PreviewDecisionKind.Deny, reason);
}

/// One immutable in-memory resource served from the synthetic origin.
internal sealed class GeneratedPreviewResource
{
    private readonly byte[] content;
    internal GeneratedPreviewResource(string path, string mimeType, byte[] content)
    {
        Path = path;
        MimeType = mimeType;
        this.content = content;
    }
    public string Path { get; }
    public string MimeType { get; }
    public int Length => content.Length;
    /// Returns a copy so callers cannot mutate served content.
    public byte[] GetContent() => (byte[])content.Clone();
}

internal sealed record GeneratedPreviewLimits(int MaxResources = 256, int MaxResourceBytes = 8 * 1024 * 1024, long MaxTotalBytes = 32L * 1024 * 1024, int MaxGrants = 16);

/// Disposable policy for one generated preview session. Resources must already be
/// authorized and loaded by trusted code; this type never touches the filesystem.
/// Everything is denied unless explicitly allowed; network access is off by default.
internal sealed class GeneratedPreviewPolicy : IDisposable
{
    public const string SyntheticSuffix = ".cercano-preview.invalid";

    private static readonly IReadOnlyDictionary<string, string> MimeTypes = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [".html"] = "text/html",
        [".htm"] = "text/html",
        [".css"] = "text/css",
        [".js"] = "text/javascript",
        [".mjs"] = "text/javascript",
        [".json"] = "application/json",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".svg"] = "image/svg+xml",
        [".woff2"] = "font/woff2",
        [".txt"] = "text/plain",
    };

    private readonly object gate = new();
    private readonly Dictionary<string, GeneratedPreviewResource> resources = new(StringComparer.Ordinal);
    private readonly HashSet<string> grants = new(StringComparer.Ordinal);
    private readonly GeneratedPreviewLimits limits;
    private bool disposed;

    public GeneratedPreviewPolicy(IReadOnlyDictionary<string, byte[]> authorizedResources, string entryPath, GeneratedPreviewLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(authorizedResources);
        this.limits = limits ?? new GeneratedPreviewLimits();
        if (authorizedResources.Count == 0 || authorizedResources.Count > this.limits.MaxResources)
            throw new ArgumentException("Resource count is outside the allowed bounds.", nameof(authorizedResources));
        long total = 0;
        foreach (var (path, bytes) in authorizedResources)
        {
            if (bytes is null) throw new ArgumentException("Resource content is missing.", nameof(authorizedResources));
            if (!IsValidResourcePath(path)) throw new ArgumentException($"Resource path is not allowed: {path}", nameof(authorizedResources));
            var mime = MimeFor(path) ?? throw new ArgumentException($"Resource type is not allowed: {path}", nameof(authorizedResources));
            if (bytes.Length > this.limits.MaxResourceBytes) throw new ArgumentException($"Resource is too large: {path}", nameof(authorizedResources));
            total += bytes.Length;
            if (total > this.limits.MaxTotalBytes) throw new ArgumentException("Resources exceed the total size limit.", nameof(authorizedResources));
            if (!resources.TryAdd(path, new GeneratedPreviewResource(path, mime, (byte[])bytes.Clone())))
                throw new ArgumentException($"Duplicate resource: {path}", nameof(authorizedResources));
        }
        if (!resources.TryGetValue(entryPath ?? "", out var entry) || entry.MimeType != "text/html")
            throw new ArgumentException("Entry must be an authorized HTML resource.", nameof(entryPath));

        Host = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)) + SyntheticSuffix;
        Origin = "https://" + Host;
        EntryUrl = Origin + "/" + entryPath;
    }

    /// Unique per instance; never resolvable (reserved .invalid TLD).
    public string Host { get; }
    public string Origin { get; }
    public string EntryUrl { get; }

    public bool IsDisposed { get { lock (gate) return disposed; } }

    public IReadOnlyCollection<string> Grants
    {
        get { lock (gate) return new ReadOnlyCollection<string>(grants.Order(StringComparer.Ordinal).ToList()); }
    }

    /// Grants one exact HTTPS origin (scheme, host, port) for this session only.
    public bool TryGrantOrigin(string origin, out string reason)
    {
        if (!TryNormalizeGrantOrigin(origin, out var normalized, out reason)) return false;
        lock (gate)
        {
            if (disposed) { reason = "Preview session has ended."; return false; }
            if (normalized == Origin) { reason = "Cannot grant the preview origin."; return false; }
            if (!grants.Contains(normalized) && grants.Count >= limits.MaxGrants) { reason = "Too many grants."; return false; }
            grants.Add(normalized);
        }
        reason = "Granted.";
        return true;
    }

    public bool RevokeOrigin(string origin)
    {
        if (!TryNormalizeGrantOrigin(origin, out var normalized, out _)) return false;
        lock (gate) return grants.Remove(normalized);
    }

    /// Evaluates a request. resolvedAddresses must be every address the connection
    /// may use for the destination host; null, empty or any unsafe entry denies.
    public PreviewDecision Evaluate(string url, string method, PreviewRequestKind kind, IReadOnlyCollection<IPAddress>? resolvedAddresses)
    {
        lock (gate)
        {
            if (disposed) return PreviewDecision.Deny("Preview session has ended.");
        }
        switch (kind)
        {
            case PreviewRequestKind.Popup: return PreviewDecision.Deny("Pop-ups are not allowed.");
            case PreviewRequestKind.Download: return PreviewDecision.Deny("Downloads are not allowed.");
            case PreviewRequestKind.ExternalProtocol: return PreviewDecision.Deny("External launches are not allowed.");
            case PreviewRequestKind.DeviceAccess: return PreviewDecision.Deny("Device access is not allowed.");
            case PreviewRequestKind.WebSocket: return PreviewDecision.Deny("Sockets are not allowed.");
        }
        if (!Enum.IsDefined(kind)) return PreviewDecision.Deny("Unknown request kind.");
        if (method is not ("GET" or "HEAD")) return PreviewDecision.Deny("Request method is not allowed.");
        if (string.IsNullOrEmpty(url) || url.Length > 4096) return PreviewDecision.Deny("Invalid URL.");

        if (url.StartsWith(Origin + "/", StringComparison.Ordinal) || url == Origin)
            return EvaluateLocal(url);

        if (kind == PreviewRequestKind.Document)
            return PreviewDecision.Deny("Top-level navigation away from the preview is not allowed.");
        if (!TryParseExternal(url, out var origin, out var reason)) return PreviewDecision.Deny(reason);
        lock (gate)
        {
            if (disposed) return PreviewDecision.Deny("Preview session has ended.");
            if (!grants.Contains(origin)) return PreviewDecision.Deny("Origin is not granted.");
        }
        if (!AddressesArePublic(resolvedAddresses, out reason)) return PreviewDecision.Deny(reason);
        lock (gate)
        {
            // Recheck after address validation so a concurrent revoke wins.
            if (disposed || !grants.Contains(origin)) return PreviewDecision.Deny("Origin is not granted.");
        }
        return new PreviewDecision(PreviewDecisionKind.AllowNetwork, "Granted origin.");
    }

    /// Redirects are evaluated as fresh requests to the target; an external
    /// response can never redirect into the preview origin.
    public PreviewDecision EvaluateRedirect(string fromUrl, string toUrl, string method, PreviewRequestKind kind, IReadOnlyCollection<IPAddress>? resolvedAddresses)
    {
        if (string.IsNullOrEmpty(fromUrl) || string.IsNullOrEmpty(toUrl)) return PreviewDecision.Deny("Invalid redirect.");
        var toLocal = toUrl == Origin || toUrl.StartsWith(Origin + "/", StringComparison.Ordinal);
        var fromLocal = fromUrl == Origin || fromUrl.StartsWith(Origin + "/", StringComparison.Ordinal);
        if (toLocal && !fromLocal) return PreviewDecision.Deny("External redirect into the preview is not allowed.");
        if (toLocal) return PreviewDecision.Deny("Redirects within the preview are not allowed.");
        return Evaluate(toUrl, method, kind, resolvedAddresses);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            grants.Clear();
            resources.Clear();
        }
    }

    private PreviewDecision EvaluateLocal(string url)
    {
        if (url.Length <= Origin.Length + 1) return PreviewDecision.Deny("No resource path.");
        var path = url[(Origin.Length + 1)..];
        // Queries and fragments are rejected rather than stripped so the match stays exact.
        if (!IsValidResourcePath(path)) return PreviewDecision.Deny("Resource path is not allowed.");
        lock (gate)
        {
            if (disposed) return PreviewDecision.Deny("Preview session has ended.");
            return resources.TryGetValue(path, out var resource)
                ? new PreviewDecision(PreviewDecisionKind.ServeLocal, "Authorized resource.", resource)
                : PreviewDecision.Deny("Resource is not authorized.");
        }
    }

    internal static bool IsValidResourcePath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 512) return false;
        foreach (var segment in path.Split('/'))
        {
            if (segment.Length == 0 || segment.Length > 128 || segment is "." or "..") return false;
            if (segment[0] == '.' || segment[^1] == '.') return false;
            foreach (var c in segment)
                if (!(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_' or '.'))
                    return false;
        }
        return true;
    }

    internal static string? MimeFor(string path)
    {
        var slash = path.LastIndexOf('/');
        var dot = path.LastIndexOf('.');
        if (dot <= slash + 1) return null;
        return MimeTypes.TryGetValue(path[dot..].ToLowerInvariant(), out var mime) ? mime : null;
    }

    private static bool TryNormalizeGrantOrigin(string? origin, out string normalized, out string reason)
    {
        normalized = "";
        if (string.IsNullOrEmpty(origin) || origin.EndsWith('/') || origin.Contains('?') || origin.Contains('#'))
        {
            reason = "Origin must be scheme, host and optional port only.";
            return false;
        }
        if (!TryParseExternal(origin, out normalized, out reason)) return false;
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.AbsolutePath != "/")
        {
            reason = "Origin must not include a path.";
            return false;
        }
        return true;
    }

    private static bool TryParseExternal(string url, out string origin, out string reason)
    {
        origin = "";
        if (!url.StartsWith("https://", StringComparison.Ordinal)) { reason = "Only HTTPS is allowed."; return false; }
        if (url.Contains('\\') || url.Any(c => c <= ' ' || c > '~')) { reason = "URL contains unsafe characters."; return false; }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) { reason = "Invalid URL."; return false; }
        var authority = url[8..].Split('/', '?', '#')[0];
        if (uri.UserInfo.Length != 0 || authority.Contains('@'))
        {
            reason = "Credentials in URLs are not allowed.";
            return false;
        }
        var host = uri.IdnHost;
        if (uri.HostNameType == UriHostNameType.IPv6 || authority.StartsWith('[')) { reason = "IPv6 destinations are not allowed."; return false; }
        if (uri.HostNameType == UriHostNameType.IPv4)
        {
            // Only canonical dotted-quad literals; Uri accepts octal/hex/short forms.
            var literal = authority.Contains(':') ? authority[..authority.LastIndexOf(':')] : authority;
            if (literal != host || !IPAddress.TryParse(host, out var ip) || !IsPublic(ip))
            {
                reason = "Destination address is not allowed.";
                return false;
            }
        }
        else if (uri.HostNameType != UriHostNameType.Dns || !IsAllowedDnsName(host))
        {
            reason = "Destination host is not allowed.";
            return false;
        }
        origin = uri.IsDefaultPort ? $"https://{host}" : $"https://{host}:{uri.Port}";
        reason = "";
        return true;
    }

    private static bool IsAllowedDnsName(string host)
    {
        if (host.Length is 0 or > 253 || host.EndsWith('.') || !host.Contains('.')) return false;
        if (host != host.ToLowerInvariant()) return false;
        string[] blockedSuffixes = [".localhost", ".local", ".internal", ".invalid", ".test", ".example", ".onion", ".home.arpa", ".lan", ".intranet", ".corp", ".arpa"];
        if (host is "localhost") return false;
        foreach (var suffix in blockedSuffixes)
            if (host.EndsWith(suffix, StringComparison.Ordinal) || host == suffix[1..]) return false;
        // All-numeric final label could be an alternate IPv4 spelling.
        var last = host[(host.LastIndexOf('.') + 1)..];
        if (last.All(char.IsAsciiDigit) || last.StartsWith("0x", StringComparison.Ordinal)) return false;
        return true;
    }

    internal static bool AddressesArePublic(IReadOnlyCollection<IPAddress>? addresses, out string reason)
    {
        if (addresses is null || addresses.Count == 0) { reason = "Destination did not resolve."; return false; }
        foreach (var address in addresses)
        {
            if (address is null || !IsPublic(address)) { reason = "Destination address is not allowed."; return false; }
        }
        reason = "";
        return true;
    }

    /// Public unicast IPv4 only. All IPv6, including IPv4-mapped and translated
    /// forms, is denied because its special ranges are not fully modeled here.
    internal static bool IsPublic(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = address.GetAddressBytes();
        if (b.Length != 4) return false;
        return !(b[0] == 0
            || b[0] == 10
            || b[0] == 127
            || b[0] >= 224
            || (b[0] == 100 && (b[1] & 0xC0) == 64)
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 172 && (b[1] & 0xF0) == 16)
            || (b[0] == 192 && b[1] == 0 && b[2] == 0)
            || (b[0] == 192 && b[1] == 0 && b[2] == 2)
            || (b[0] == 192 && b[1] == 88 && b[2] == 99)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 198 && (b[1] & 0xFE) == 18)
            || (b[0] == 198 && b[1] == 51 && b[2] == 100)
            || (b[0] == 203 && b[1] == 0 && b[2] == 113));
    }
}
