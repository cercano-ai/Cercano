using System.Text.Json;
using Cercano.ComputerUse.Development;
using Cercano.ComputerUse.Protocol;
using Google.Protobuf;

static void Require(bool value, string message) { if (!value) throw new Exception(message); }
static void Reject(Action action)
{
    try { action(); }
    catch (ArgumentException) { return; }
    catch (InvalidOperationException) { return; }
    throw new Exception("accepted invalid/mismatched input");
}
var data = Path.Combine(AppContext.BaseDirectory, "testdata");
ObservationChecks.Run(data);
var vectors = JsonSerializer.Deserialize<FingerprintVector[]>(File.ReadAllText(Path.Combine(data, "fingerprint-vectors.json")))!;
Require(vectors.Length == 3, "missing fingerprint vectors");
foreach (var v in vectors)
{
    var before = v.Sources.ToArray();
    Require(SourceIdentity.Fingerprint(v.Sources) == v.Digest, v.Name);
    Require(SourceIdentity.Fingerprint(v.Sources.Reverse()) == v.Digest, "order dependence");
    Require(v.Sources.SequenceEqual(before), "mutated bundle");
    var changed = v.Sources.ToArray();
    changed[0] = changed[0] with { Text = changed[0].Text + "\n" };
    Require(SourceIdentity.Fingerprint(changed) != v.Digest, "content drift accepted");
    changed[0] = changed[0] with { Name = "renamed.proto" };
    Require(SourceIdentity.Fingerprint(changed) != v.Digest, "name drift accepted");
}
foreach (var name in new[] { "../a.proto", "/a.proto", @"a\b.proto", "a//b.proto", "a.proto\n", "é.proto" })
    Reject(() => SourceIdentity.Fingerprint([new Source(name, "")]));
Reject(() => SourceIdentity.Fingerprint([]));
Reject(() => SourceIdentity.Fingerprint([new Source("a.proto", ""), new Source("a.proto", "")]));
Reject(() => SourceIdentity.Fingerprint([new Source("a.proto", "\ud800")]));
Require(SourceIdentity.Fingerprint([new("a.proto", "bc"), new("b.proto", "d")]) !=
    SourceIdentity.Fingerprint([new("a.proto", "b"), new("b.proto", "cd")]), "ambiguous framing");
var vector = JsonSerializer.Deserialize<IdentityVector>(File.ReadAllText(Path.Combine(data, "identity.json")))!;
var wire = Convert.FromHexString(vector.SerializedHex);
var peer = DevelopmentIdentity.Parser.ParseFrom(wire);
var expected = SourceIdentity.Expected();
Require(peer.FingerprintFormat == vector.FingerprintFormat && peer.SourceBundleSha256 == vector.SourceBundleSha256 && peer.BuildIdentity == vector.BuildIdentity, "shared identity fields mismatch");
Require(peer.Equals(expected), "embedded source/vector mismatch");
Require(peer.ToByteArray().SequenceEqual(wire), "wire roundtrip mismatch");
SourceIdentity.Validate(peer, expected.SourceBundleSha256);
Reject(() => SourceIdentity.Validate(null, expected.SourceBundleSha256));
Reject(() => SourceIdentity.Validate(new(), expected.SourceBundleSha256));
var changedPeer = peer.Clone(); changedPeer.FingerprintFormat = "unknown";
Reject(() => SourceIdentity.Validate(changedPeer, expected.SourceBundleSha256));
changedPeer = peer.Clone(); changedPeer.SourceBundleSha256 = new string('0', 64);
Reject(() => SourceIdentity.Validate(changedPeer, expected.SourceBundleSha256));
foreach (var digest in new[] { "", "xyz", new string('A', 64) })
    Reject(() => SourceIdentity.Validate(new() { FingerprintFormat = SourceIdentity.Format, SourceBundleSha256 = digest }, digest));
peer.BuildIdentity = "another-build";
SourceIdentity.Validate(peer, expected.SourceBundleSha256); // diagnostics only
Console.WriteLine(".NET shared fingerprint/identity/wire/mismatch checks PASS (not authentication or attachment)");

record FingerprintVector(string Name, Source[] Sources, string Digest);
record IdentityVector(string FingerprintFormat, string SourceBundleSha256, string BuildIdentity, string SerializedHex);
