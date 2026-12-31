using System.Net;
using System.Text;
using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class GeneratedPreviewPolicyTests
{
    private static readonly IPAddress PublicV4 = IPAddress.Parse("93.184.215.14");
    private static readonly IPAddress[] Public = [PublicV4];

    private static GeneratedPreviewPolicy Policy() => new(new Dictionary<string, byte[]>
    {
        ["index.html"] = Encoding.UTF8.GetBytes("<script src=\"app.js\"></script>"),
        ["app.js"] = Encoding.UTF8.GetBytes("console.log(1)"),
        ["css/site.css"] = Encoding.UTF8.GetBytes("body{}"),
        ["img/logo.png"] = [0x89, 0x50, 0x4E, 0x47],
    }, "index.html");

    [Fact]
    public void OriginIsRandomSyntheticAndUnique()
    {
        using var a = Policy();
        using var b = Policy();
        Assert.NotEqual(a.Origin, b.Origin);
        Assert.StartsWith("https://", a.Origin);
        Assert.EndsWith(GeneratedPreviewPolicy.SyntheticSuffix, a.Host);
        Assert.Equal(a.Origin + "/index.html", a.EntryUrl);
    }

    [Theory]
    [InlineData("index.html", "text/html")]
    [InlineData("app.js", "text/javascript")]
    [InlineData("css/site.css", "text/css")]
    [InlineData("img/logo.png", "image/png")]
    public void ServesOnlyExactAuthorizedResources(string path, string mime)
    {
        using var p = Policy();
        var d = p.Evaluate($"{p.Origin}/{path}", "GET", PreviewRequestKind.Subresource, null);
        Assert.Equal(PreviewDecisionKind.ServeLocal, d.Kind);
        Assert.Equal(mime, d.Resource!.MimeType);
    }

    [Fact]
    public void ServedContentIsACopy()
    {
        var bytes = Encoding.UTF8.GetBytes("<p>x</p>");
        using var p = new GeneratedPreviewPolicy(new Dictionary<string, byte[]> { ["a.html"] = bytes }, "a.html");
        bytes[0] = 0;
        var r = p.Evaluate(p.EntryUrl, "GET", PreviewRequestKind.Document, null).Resource!;
        r.GetContent()[1] = 0;
        Assert.Equal("<p>x</p>", Encoding.UTF8.GetString(r.GetContent()));
    }

    [Theory]
    [InlineData("missing.js")]
    [InlineData("App.js")]
    [InlineData("css/../app.js")]
    [InlineData("./app.js")]
    [InlineData("css//site.css")]
    [InlineData("css%2fsite.css")]
    [InlineData("%2e%2e/app.js")]
    [InlineData("app.js?x=1")]
    [InlineData("app.js#f")]
    [InlineData("css\\site.css")]
    [InlineData("app.js.")]
    [InlineData("")]
    public void RejectsUndeclaredAliasedAndTraversalPaths(string path)
    {
        using var p = Policy();
        Assert.False(p.Evaluate($"{p.Origin}/{path}", "GET", PreviewRequestKind.Subresource, null).Allowed);
    }

    [Fact]
    public void OtherPreviewOriginsAreNotServed()
    {
        using var a = Policy();
        using var b = Policy();
        Assert.False(a.Evaluate(b.EntryUrl, "GET", PreviewRequestKind.Subresource, Public).Allowed);
        Assert.False(a.Evaluate(a.Origin + ".evil.com/index.html", "GET", PreviewRequestKind.Subresource, Public).Allowed);
    }

    [Theory]
    [InlineData("../x.html")]
    [InlineData("/abs.html")]
    [InlineData(".hidden.html")]
    [InlineData("a/./b.html")]
    [InlineData("run.exe")]
    [InlineData("noext")]
    [InlineData("sp ace.html")]
    public void ConstructorRejectsUnsafeResourceDeclarations(string path)
    {
        Assert.Throws<ArgumentException>(() => new GeneratedPreviewPolicy(
            new Dictionary<string, byte[]> { ["index.html"] = [], [path] = [] }, "index.html"));
    }

    [Fact]
    public void ConstructorEnforcesEntryAndBounds()
    {
        Assert.Throws<ArgumentException>(() => new GeneratedPreviewPolicy(new Dictionary<string, byte[]>(), "index.html"));
        Assert.Throws<ArgumentException>(() => new GeneratedPreviewPolicy(new Dictionary<string, byte[]> { ["app.js"] = [] }, "app.js"));
        Assert.Throws<ArgumentException>(() => new GeneratedPreviewPolicy(new Dictionary<string, byte[]> { ["a.html"] = [] }, "b.html"));
        Assert.Throws<ArgumentException>(() => new GeneratedPreviewPolicy(
            new Dictionary<string, byte[]> { ["a.html"] = new byte[11] }, "a.html", new GeneratedPreviewLimits(MaxResourceBytes: 10)));
        Assert.Throws<ArgumentException>(() => new GeneratedPreviewPolicy(
            new Dictionary<string, byte[]> { ["a.html"] = new byte[6], ["b.css"] = new byte[6] }, "a.html", new GeneratedPreviewLimits(MaxTotalBytes: 10)));
        Assert.Throws<ArgumentException>(() => new GeneratedPreviewPolicy(
            new Dictionary<string, byte[]> { ["a.html"] = [], ["b.css"] = [] }, "a.html", new GeneratedPreviewLimits(MaxResources: 1)));
    }

    [Fact]
    public void OfflineByDefault()
    {
        using var p = Policy();
        Assert.Empty(p.Grants);
        Assert.False(p.Evaluate("https://cdn.example.com/lib.js", "GET", PreviewRequestKind.Subresource, Public).Allowed);
        Assert.False(p.Evaluate("https://cdn.example.com/x", "GET", PreviewRequestKind.Fetch, Public).Allowed);
    }

    [Fact]
    public void ExactGrantAllowsOnlyThatOrigin()
    {
        using var p = Policy();
        Assert.True(p.TryGrantOrigin("https://cdn.example.com", out _));
        Assert.Equal(PreviewDecisionKind.AllowNetwork, p.Evaluate("https://cdn.example.com/lib.js", "GET", PreviewRequestKind.Subresource, Public).Kind);
        Assert.True(p.Evaluate("https://cdn.example.com:443/x", "GET", PreviewRequestKind.Fetch, Public).Allowed);
        Assert.True(p.Evaluate("https://cdn.example.com/w.js", "GET", PreviewRequestKind.Worker, Public).Allowed);
        Assert.False(p.Evaluate("https://cdn.example.com:8443/x", "GET", PreviewRequestKind.Fetch, Public).Allowed);
        Assert.False(p.Evaluate("https://sub.cdn.example.com/x", "GET", PreviewRequestKind.Fetch, Public).Allowed);
        Assert.False(p.Evaluate("https://example.com/x", "GET", PreviewRequestKind.Fetch, Public).Allowed);
        Assert.False(p.Evaluate("http://cdn.example.com/x", "GET", PreviewRequestKind.Fetch, Public).Allowed);
        Assert.False(p.Evaluate("https://user@cdn.example.com/x", "GET", PreviewRequestKind.Fetch, Public).Allowed);
    }

    [Fact]
    public void GrantedOriginCannotBeTopLevelNavigation()
    {
        using var p = Policy();
        p.TryGrantOrigin("https://cdn.example.com", out _);
        Assert.False(p.Evaluate("https://cdn.example.com/", "GET", PreviewRequestKind.Document, Public).Allowed);
    }

    [Theory]
    [InlineData("http://cdn.example.com")]
    [InlineData("https://cdn.example.com/")]
    [InlineData("https://cdn.example.com/path")]
    [InlineData("https://cdn.example.com?q")]
    [InlineData("https://u:p@cdn.example.com")]
    [InlineData("https://*.example.com")]
    [InlineData("https://localhost")]
    [InlineData("https://printer.local")]
    [InlineData("https://svc.internal")]
    [InlineData("https://router.home.arpa")]
    [InlineData("https://intranet")]
    [InlineData("https://127.0.0.1")]
    [InlineData("https://10.0.0.1")]
    [InlineData("https://192.168.1.1")]
    [InlineData("https://169.254.169.254")]
    [InlineData("https://0x7f000001")]
    [InlineData("https://2130706433")]
    [InlineData("https://0177.0.0.1")]
    [InlineData("https://127.1")]
    [InlineData("https://[::1]")]
    [InlineData("https://[::ffff:127.0.0.1]")]
    [InlineData("https://[2606:4700::1111]")]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///etc/passwd")]
    [InlineData("data:text/html,x")]
    [InlineData("")]
    public void RejectsUnsafeGrants(string origin)
    {
        using var p = Policy();
        Assert.False(p.TryGrantOrigin(origin, out _));
        Assert.Empty(p.Grants);
    }

    [Fact]
    public void CannotGrantPreviewOriginAndGrantCountIsBounded()
    {
        using var p = new GeneratedPreviewPolicy(new Dictionary<string, byte[]> { ["a.html"] = [] }, "a.html", new GeneratedPreviewLimits(MaxGrants: 1));
        Assert.False(p.TryGrantOrigin(p.Origin, out _));
        Assert.True(p.TryGrantOrigin("https://one.example.com", out _));
        Assert.True(p.TryGrantOrigin("https://one.example.com", out _));
        Assert.False(p.TryGrantOrigin("https://two.example.com", out _));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("100.64.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("192.0.0.1")]
    [InlineData("198.18.0.1")]
    [InlineData("::1")]
    [InlineData("::")]
    [InlineData("fe80::1")]
    [InlineData("fc00::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:93.184.215.14")]
    [InlineData("64:ff9b::7f00:1")]
    [InlineData("2606:4700::1111")]
    public void DeniesPrivateSpecialAndAllIpv6Resolutions(string address)
    {
        using var p = Policy();
        p.TryGrantOrigin("https://cdn.example.com", out _);
        Assert.False(p.Evaluate("https://cdn.example.com/x", "GET", PreviewRequestKind.Fetch, [IPAddress.Parse(address)]).Allowed);
    }

    [Fact]
    public void FailsClosedOnEmptyOrMixedResolutions()
    {
        using var p = Policy();
        p.TryGrantOrigin("https://cdn.example.com", out _);
        const string url = "https://cdn.example.com/x";
        Assert.False(p.Evaluate(url, "GET", PreviewRequestKind.Fetch, null).Allowed);
        Assert.False(p.Evaluate(url, "GET", PreviewRequestKind.Fetch, []).Allowed);
        Assert.False(p.Evaluate(url, "GET", PreviewRequestKind.Fetch, [PublicV4, IPAddress.Loopback]).Allowed);
        Assert.False(p.Evaluate(url, "GET", PreviewRequestKind.Fetch, [PublicV4, IPAddress.Parse("2606:4700::1111")]).Allowed);
        Assert.True(p.Evaluate(url, "GET", PreviewRequestKind.Fetch, [PublicV4, IPAddress.Parse("1.1.1.1")]).Allowed);
    }

    [Theory]
    [InlineData((int)PreviewRequestKind.Popup)]
    [InlineData((int)PreviewRequestKind.Download)]
    [InlineData((int)PreviewRequestKind.ExternalProtocol)]
    [InlineData((int)PreviewRequestKind.DeviceAccess)]
    [InlineData((int)PreviewRequestKind.WebSocket)]
    [InlineData(999)]
    public void DeniesUnsafeRequestKindsEvenForGrantedOrLocalTargets(int value)
    {
        var kind = (PreviewRequestKind)value;
        using var p = Policy();
        p.TryGrantOrigin("https://cdn.example.com", out _);
        Assert.False(p.Evaluate("https://cdn.example.com/x", "GET", kind, Public).Allowed);
        Assert.False(p.Evaluate(p.EntryUrl, "GET", kind, null).Allowed);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    [InlineData("OPTIONS")]
    [InlineData("get")]
    [InlineData("")]
    public void DeniesUnsafeMethods(string method)
    {
        using var p = Policy();
        p.TryGrantOrigin("https://cdn.example.com", out _);
        Assert.False(p.Evaluate("https://cdn.example.com/x", method, PreviewRequestKind.Fetch, Public).Allowed);
        Assert.False(p.Evaluate(p.EntryUrl, method, PreviewRequestKind.Document, null).Allowed);
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,x")]
    [InlineData("blob:https://cdn.example.com/id")]
    [InlineData("ftp://cdn.example.com/x")]
    [InlineData("ws://cdn.example.com/x")]
    [InlineData("wss://cdn.example.com/x")]
    [InlineData("chrome://settings")]
    [InlineData("HTTPS://cdn.example.com/x")]
    [InlineData("https://cdn.example.com\\@evil.com/x")]
    public void DeniesUnsafeSchemesAndMalformedUrls(string url)
    {
        using var p = Policy();
        p.TryGrantOrigin("https://cdn.example.com", out _);
        Assert.False(p.Evaluate(url, "GET", PreviewRequestKind.Fetch, Public).Allowed);
    }

    [Fact]
    public void RedirectsAreRecheckedAndCannotEnterPreview()
    {
        using var p = Policy();
        p.TryGrantOrigin("https://cdn.example.com", out _);
        p.TryGrantOrigin("https://img.example.com", out _);
        const string from = "https://cdn.example.com/a";
        Assert.True(p.EvaluateRedirect(from, "https://img.example.com/b", "GET", PreviewRequestKind.Subresource, Public).Allowed);
        Assert.False(p.EvaluateRedirect(from, "https://evil.example.net/b", "GET", PreviewRequestKind.Subresource, Public).Allowed);
        Assert.False(p.EvaluateRedirect(from, "https://img.example.com/b", "GET", PreviewRequestKind.Subresource, [IPAddress.Loopback]).Allowed);
        Assert.False(p.EvaluateRedirect(from, "https://img.example.com/b", "GET", PreviewRequestKind.Subresource, []).Allowed);
        Assert.False(p.EvaluateRedirect(from, "http://img.example.com/b", "GET", PreviewRequestKind.Subresource, Public).Allowed);
        Assert.False(p.EvaluateRedirect(from, "file:///etc/passwd", "GET", PreviewRequestKind.Subresource, Public).Allowed);
        Assert.False(p.EvaluateRedirect(from, p.EntryUrl, "GET", PreviewRequestKind.Subresource, null).Allowed);
        Assert.False(p.EvaluateRedirect(p.EntryUrl, p.Origin + "/app.js", "GET", PreviewRequestKind.Subresource, null).Allowed);
        Assert.False(p.EvaluateRedirect("", "https://img.example.com/b", "GET", PreviewRequestKind.Subresource, Public).Allowed);
    }

    [Fact]
    public void RevokeRemovesExactGrant()
    {
        using var p = Policy();
        p.TryGrantOrigin("https://cdn.example.com", out _);
        Assert.True(p.RevokeOrigin("https://cdn.example.com"));
        Assert.False(p.Evaluate("https://cdn.example.com/x", "GET", PreviewRequestKind.Fetch, Public).Allowed);
        Assert.False(p.RevokeOrigin("https://cdn.example.com"));
    }

    [Fact]
    public void DisposalRevokesEverything()
    {
        var p = Policy();
        p.TryGrantOrigin("https://cdn.example.com", out _);
        p.Dispose();
        Assert.True(p.IsDisposed);
        Assert.Empty(p.Grants);
        Assert.False(p.Evaluate(p.EntryUrl, "GET", PreviewRequestKind.Document, null).Allowed);
        Assert.False(p.Evaluate("https://cdn.example.com/x", "GET", PreviewRequestKind.Fetch, Public).Allowed);
        Assert.False(p.TryGrantOrigin("https://cdn.example.com", out _));
        p.Dispose();
    }
}
