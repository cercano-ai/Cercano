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
        Assert.Null(lease.Queue(BrowserAction.Type, BrowserRisk.Secret, "#f", ["x"]));
        Assert.Null(lease.Queue(BrowserAction.Click, BrowserRisk.Unknown, "#b", []));
        Assert.Null(lease.Queue((BrowserAction)99, BrowserRisk.Ordinary, "#b", []));
        Assert.Null(lease.Queue(BrowserAction.Click, BrowserRisk.Ordinary, " ", []));
        var pending = lease.Queue(BrowserAction.Click, BrowserRisk.Sensitive, "#buy", [])!;
        Assert.False(pending.Dispatch(t, pending.Operation, null));
        Assert.False(pending.Dispatch(t, pending.Operation, pending.Approval));
        var sensitive = lease.Queue(BrowserAction.Click, BrowserRisk.Sensitive, "#buy", [])!;
        Assert.True(sensitive.Dispatch(t, sensitive.Operation, sensitive.Approval));
        Assert.False(sensitive.Dispatch(t, sensitive.Operation, sensitive.Approval));
        var ordinary = lease.Queue(BrowserAction.Scroll, BrowserRisk.Ordinary, "body", ["10"])!;
        Assert.Null(ordinary.Approval);
        Assert.True(ordinary.Dispatch(t, ordinary.Operation, null));
        Assert.False(lease.Queue(BrowserAction.Inspect, BrowserRisk.Ordinary, "body", [])!
            .Dispatch(t with { Navigation = 2 }, new(BrowserAction.Inspect, "body", []), null));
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
        var action = lease.Queue(BrowserAction.Scroll, BrowserRisk.Ordinary, "body", ["1"])!;
        var sensitive = lease.Queue(BrowserAction.Click, BrowserRisk.Sensitive, "#buy", [])!;
        switch (reason)
        {
            case "takeover": lease.Revoke(); break;
            case "clear": session.Dispose(); break;
            case "task": task.Cancel(); break;
            case "redirect": t = t with { Site = new Uri("https://other.test/") }; break;
        }
        Assert.False(action.Dispatch(t, action.Operation, null));
        Assert.False(sensitive.Dispatch(t, sensitive.Operation, sensitive.Approval));
        Assert.True(lease.Cancellation.IsCancellationRequested);
        Assert.Null(lease.Queue(BrowserAction.Inspect, BrowserRisk.Ordinary, "body", []));
    }

    private static (BrowserTarget, BrowserControlLease) Leased(TemporaryBrowserSession session, CancellationToken task = default)
    {
        var t = Target(session);
        return (t, new BrowserControlPolicy().Bind(t, t, true, true, task)!);
    }

    [Fact]
    public void ApprovalBindsTheExactOperationOnce()
    {
        using var session = new TemporaryBrowserSession(new("a", "host", "epoch"));
        var (t, lease) = Leased(session);
        var args = new List<string> { "card", "1" };
        var pending = lease.Queue(BrowserAction.Type, BrowserRisk.Sensitive, "#qty", args)!;
        args[1] = "999";
        Assert.Equal(["card", "1"], pending.Operation.Arguments);
        var other = lease.Queue(BrowserAction.Type, BrowserRisk.Sensitive, "#qty", ["card", "1"])!;
        Assert.NotNull(pending.Approval);
        Assert.NotSame(pending.Approval, other.Approval);
        Assert.False(pending.Dispatch(t, pending.Operation, other.Approval));
        pending = lease.Queue(BrowserAction.Type, BrowserRisk.Sensitive, "#qty", ["card", "1"])!;
        Assert.False(pending.Dispatch(t, new(BrowserAction.Type, "#qty", ["card", "999"]), pending.Approval));
        Assert.False(pending.Dispatch(t, pending.Operation, pending.Approval));
        foreach (var replaced in new BrowserOperation[] { new(BrowserAction.Click, "#qty", ["card", "1"]),
            new(BrowserAction.Type, "#pay", ["card", "1"]), new(BrowserAction.Type, "#qty", ["card"]) })
        {
            var p = lease.Queue(BrowserAction.Type, BrowserRisk.Sensitive, "#qty", ["card", "1"])!;
            Assert.False(p.Dispatch(t, replaced, p.Approval));
        }
        var ordinary = lease.Queue(BrowserAction.Scroll, BrowserRisk.Ordinary, "body", ["1"])!;
        Assert.False(ordinary.Dispatch(t, new(BrowserAction.Scroll, "body", ["2"]), null));
        Assert.True(other.Dispatch(t, new(BrowserAction.Type, "#qty", ["card", "1"]), other.Approval));
        Assert.False(other.Dispatch(t, other.Operation, other.Approval));
        Assert.True(lease.Active);
    }

    [Fact]
    public void CancelledOperationCannotDispatch()
    {
        using var session = new TemporaryBrowserSession(new("a", "host", "epoch"));
        var (t, lease) = Leased(session);
        var pending = lease.Queue(BrowserAction.Click, BrowserRisk.Sensitive, "#buy", [])!;
        pending.Cancel();
        Assert.False(pending.Dispatch(t, pending.Operation, pending.Approval));
        var ordinary = lease.Queue(BrowserAction.Click, BrowserRisk.Ordinary, "#next", [])!;
        ordinary.Cancel();
        Assert.False(ordinary.Dispatch(t, ordinary.Operation, null));
        Assert.True(lease.Active);
    }

    [Theory]
    [InlineData("navigation")]
    [InlineData("site")]
    [InlineData("tab")]
    [InlineData("task")]
    [InlineData("session")]
    [InlineData("owner")]
    public void InvalidTargetsRevokeBeforeDispatch(string change)
    {
        using var session = new TemporaryBrowserSession(new("a", "host", "epoch"));
        using var foreign = new TemporaryBrowserSession(new("a", "host", "epoch"));
        var (t, lease) = Leased(session);
        var pending = lease.Queue(BrowserAction.Click, BrowserRisk.Sensitive, "#buy", [])!;
        var current = change switch
        {
            "navigation" => t with { Navigation = 2 },
            "site" => t with { Site = new Uri("https://example.test:444/") },
            "tab" => t with { Tab = new PreviewTab("Page", "turn", -1, false, null) },
            "task" => t with { TaskId = "other" },
            "session" => t with { Session = foreign },
            _ => t with { Owner = t.Owner with { Epoch = "stale" } },
        };
        Assert.False(pending.Dispatch(current, pending.Operation, pending.Approval));
        Assert.False(lease.Active);
        Assert.False(pending.Dispatch(t, pending.Operation, pending.Approval));
    }
}
