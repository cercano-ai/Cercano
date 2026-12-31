using Xunit;
using Cercano.Desktop;

namespace Cercano.Desktop.Tests;

public class BrowserPolicyTests
{
    [Theory]
    [InlineData("file:///tmp/a")]
    [InlineData("javascript:void(0)")]
    [InlineData("https://@example.test")]
    [InlineData("https://example.test:0/")]
    [InlineData("https://user@example.test")]
    [InlineData("https://example.test\\x")]
    public void UnsafeTargetsAreNotRouted(string target) =>
        Assert.Null(BrowserRoute.Decide(target, "a", "a", true, true, true));

    [Fact]
    public void RoutingRequiresCurrentExplicitActivation()
    {
        const string link = "https://example.test:444/path?q=1";
        Assert.Null(BrowserRoute.Decide(link, "a", "b", true, true));
        Assert.Null(BrowserRoute.Decide(link, "a", "a", false, true));
        Assert.Null(BrowserRoute.Decide(link, "a", "a", true, false));
        var route = BrowserRoute.Decide(link, "a", "a", true, true)!;
        Assert.False(route.External);
        Assert.Equal("https://example.test:444/", BrowserRoute.Origin(route.Destination)!.AbsoluteUri);
        Assert.True(BrowserRoute.Decide(link, "a", "a", true, true, true)!.External);
    }

    private static BrowserTarget Target(TemporaryBrowserSession session) =>
        new(session.Owner, "task", new PreviewTab("Page", "turn", -1, false, null), session, new Uri("https://example.test/"), 1);

    [Fact]
    public void GrantsRequireCurrentOwnerAndExclusiveTaskAndTab()
    {
        using var session = new TemporaryBrowserSession(new("a", "host", "epoch"));
        var t = Target(session);
        var policy = new BrowserControlPolicy();
        Assert.Null(policy.Bind(t, t, false, true, default));
        Assert.Null(policy.Bind(t, t, true, false, default));
        Assert.Null(policy.Bind(t, t with { TaskId = "other" }, true, true, default));
        var forged = t with { Owner = t.Owner with { Conversation = "b" } };
        Assert.Null(policy.Bind(forged, forged, true, true, default));
        var lease = policy.Bind(t, t, true, true, default)!;
        var other = Target(session);
        Assert.Null(policy.Bind(other, other, true, true, default));
        other = t with { TaskId = "other" };
        Assert.Null(policy.Bind(other, other, true, true, default));
        Assert.Null(lease.Queue(BrowserAction.Type, BrowserRisk.Secret));
        Assert.Null(lease.Queue(BrowserAction.Click, BrowserRisk.Unknown));
        var pending = lease.Queue(BrowserAction.Click, BrowserRisk.Sensitive)!;
        Assert.False(pending(t, false));
        Assert.False(pending(t, true));
        Assert.True(lease.Queue(BrowserAction.Click, BrowserRisk.Sensitive)!(t, true));
        Assert.False(lease.Queue(BrowserAction.Inspect, BrowserRisk.Ordinary)!(t with { Navigation = 2 }, true));
        Assert.False(lease.Active);
    }

    [Theory]
    [InlineData("takeover")]
    [InlineData("clear")]
    [InlineData("task")]
    [InlineData("redirect")]
    public void PendingCommandsCannotSurviveRevocation(string reason)
    {
        using var session = new TemporaryBrowserSession(new("a", "host", "epoch"));
        using var task = new CancellationTokenSource();
        var t = Target(session);
        var lease = new BrowserControlPolicy().Bind(t, t, true, true, task.Token)!;
        var action = lease.Queue(BrowserAction.Scroll, BrowserRisk.Ordinary)!;
        switch (reason)
        {
            case "takeover": lease.Revoke(); break;
            case "clear": session.Dispose(); break;
            case "task": task.Cancel(); break;
            case "redirect": t = t with { Site = new Uri("https://other.test/") }; break;
        }
        Assert.False(action(t, true));
        Assert.True(lease.Cancellation.IsCancellationRequested);
        Assert.Null(lease.Queue(BrowserAction.Inspect, BrowserRisk.Ordinary));
    }
}
