using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Cercano.ComputerUse.Development;

namespace Cercano.ComputerUse.Protocol;

// Independent implementation of verification/computer-use-contract/README.md's
// source-bundle encoding. No verification module or network/runtime authority.
public sealed record Source(string Name, string Text);

public static class SourceIdentity
{
    public const string Format = "cercano-contract-source-v1";
    public const string BuildIdentity = "development-scaffold";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Regex PathPattern = new(@"\A[A-Za-z0-9_-]+(/[A-Za-z0-9_-]+)*\.proto\z", RegexOptions.CultureInvariant);

    public static string Fingerprint(IEnumerable<Source> sources)
    {
        var ordered = sources.OrderBy(s => s.Name, StringComparer.Ordinal).ToArray();
        if (ordered.Length == 0) throw new ArgumentException("empty contract bundle");
        using var stream = new MemoryStream();
        stream.Write(Encoding.ASCII.GetBytes(Format + "\0"));
        void Number(ulong n) { Span<byte> bytes = stackalloc byte[8]; BinaryPrimitives.WriteUInt64BigEndian(bytes, n); stream.Write(bytes); }
        Number((ulong)ordered.Length);
        string? previous = null;
        foreach (var source in ordered)
        {
            if (!PathPattern.IsMatch(source.Name) || source.Name == previous) throw new ArgumentException("invalid or duplicate contract path");
            var name = Utf8.GetBytes(source.Name);
            var text = Utf8.GetBytes(source.Text); // strict UTF-8, including invalid UTF-16 rejection
            Number((ulong)name.Length); stream.Write(name);
            Number((ulong)text.Length); stream.Write(text);
            previous = source.Name;
        }
        return Convert.ToHexStringLower(SHA256.HashData(stream.ToArray()));
    }

    public static DevelopmentIdentity Expected()
    {
        const string name = "cercano/computeruse/development/broker.proto";
        // Complete explicit closure: one source, no imports or WKTs.
        using var resource = typeof(SourceIdentity).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException("missing embedded source closure");
        using var reader = new StreamReader(resource, Utf8, detectEncodingFromByteOrderMarks: false);
        return new DevelopmentIdentity { FingerprintFormat = Format, SourceBundleSha256 = Fingerprint([new Source(name, reader.ReadToEnd())]), BuildIdentity = BuildIdentity };
    }

    // Diagnostic source agreement only: no authentication or attachment occurs.
    // Build labels do not confer authority or imply semantic compatibility.
    public static void Validate(DevelopmentIdentity? peer, string expected)
    {
        if (peer is null || peer.FingerprintFormat != Format ||
            !Regex.IsMatch(expected, @"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant) ||
            peer.SourceBundleSha256 != expected)
            throw new InvalidOperationException("development source identity mismatch (not authentication)");
    }
}
