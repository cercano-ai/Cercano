namespace Cercano.Desktop;

// This is an offline decision model, not an approval service. No production
// broker currently provides the authenticated binding required by this model.
internal sealed record BrowserOwner(string Conversation, string Host, string Epoch);
internal sealed record BrowserTarget(BrowserOwner Owner, string TaskId, PreviewTab Tab,
    TemporaryBrowserSession Session, Uri Site, long Navigation);

internal sealed class TemporaryBrowserSession : IDisposable
{
    public BrowserOwner Owner { get; }
    private readonly CancellationTokenSource lifetime = new();
    public CancellationToken Lifetime { get; }

    public TemporaryBrowserSession(BrowserOwner owner)
    {
        Owner = owner;
        Lifetime = lifetime.Token;
    }

    public void Dispose()
    {
        if (Lifetime.IsCancellationRequested) return;
        lifetime.Cancel();
        lifetime.Dispose();
    }
}

internal enum BrowserAction { Inspect, Scroll, Click, Type, Navigate }
internal enum BrowserRisk { Unknown, Ordinary, Sensitive, Secret }

// All decisions and dispatch checks are serialized on the UI thread. The
// broker must supply the current target and approval; page data cannot do so.
internal sealed class BrowserControlPolicy
{
    private readonly HashSet<BrowserControlLease> active = new();

    public BrowserControlLease? Bind(BrowserTarget approved, BrowserTarget current, bool isOwner,
        bool visible, CancellationToken taskEnd)
    {
        var owner = current.Owner;
        if (!isOwner || !visible || !BrowserControlLease.Matches(approved, current) ||
            owner != current.Session.Owner || current.Session.Lifetime.IsCancellationRequested ||
            taskEnd.IsCancellationRequested || string.IsNullOrWhiteSpace(owner.Conversation) ||
            string.IsNullOrWhiteSpace(owner.Host) || string.IsNullOrWhiteSpace(owner.Epoch) ||
            string.IsNullOrWhiteSpace(current.TaskId) || current.Navigation < 0 ||
            BrowserRoute.Origin(current.Site) != current.Site) return null;
        active.RemoveWhere(lease => !lease.Active);
        if (active.Any(lease => lease.Target.Tab == current.Tab ||
            (lease.Target.Owner == owner && lease.Target.TaskId == current.TaskId))) return null;
        var result = new BrowserControlLease(current, taskEnd);
        active.Add(result);
        return result;
    }
}

internal sealed class BrowserControlLease
{
    internal BrowserTarget Target { get; }
    private readonly CancellationTokenSource stop;
    public CancellationToken Cancellation { get; }
    public bool Active => !Cancellation.IsCancellationRequested;

    internal BrowserControlLease(BrowserTarget target, CancellationToken taskEnd)
    {
        Target = target;
        stop = CancellationTokenSource.CreateLinkedTokenSource(target.Session.Lifetime, taskEnd);
        Cancellation = stop.Token;
    }

    internal static bool Matches(BrowserTarget a, BrowserTarget b) => a == b &&
        a.Site.OriginalString == b.Site.OriginalString;

    public void Revoke()
    {
        if (!Active) return;
        stop.Cancel();
        stop.Dispose();
    }

    // Each queued operation is immutable and dispatches at most once. A
    // sensitive operation carries an opaque approval minted for this request
    // only; it never transfers to another operation, target or lease. Ordinary
    // operations need no approval but still revalidate the target.
    public BrowserPendingOperation? Queue(BrowserAction action, BrowserRisk risk, string element,
        IEnumerable<string> arguments)
    {
        if (!Active || !Enum.IsDefined(action) || string.IsNullOrWhiteSpace(element) || arguments == null ||
            risk is not (BrowserRisk.Ordinary or BrowserRisk.Sensitive)) return null;
        var operation = new BrowserOperation(action, element, arguments);
        return new BrowserPendingOperation(this, operation,
            risk == BrowserRisk.Sensitive ? new BrowserApproval() : null);
    }
}

internal sealed class BrowserOperation : IEquatable<BrowserOperation>
{
    public BrowserAction Action { get; }
    public string Element { get; }
    public IReadOnlyList<string> Arguments { get; }

    public BrowserOperation(BrowserAction action, string element, IEnumerable<string> arguments)
    {
        Action = action;
        Element = element;
        Arguments = Array.AsReadOnly(arguments.ToArray());
    }

    public bool Equals(BrowserOperation? other) => other != null && Action == other.Action &&
        string.Equals(Element, other.Element, StringComparison.Ordinal) &&
        Arguments.SequenceEqual(other.Arguments, StringComparer.Ordinal);

    public override bool Equals(object? obj) => Equals(obj as BrowserOperation);
    public override int GetHashCode() => HashCode.Combine(Action, Element, Arguments.Count);
}

// Opaque, reference-identity token. It has no data and cannot be forged or
// reconstructed; only the pending operation that minted it accepts it.
internal sealed class BrowserApproval
{
    internal BrowserApproval() { }
}

internal sealed class BrowserPendingOperation
{
    private readonly BrowserControlLease lease;
    private bool consumed;
    public BrowserOperation Operation { get; }
    public BrowserApproval? Approval { get; }

    internal BrowserPendingOperation(BrowserControlLease lease, BrowserOperation operation, BrowserApproval? approval)
    {
        this.lease = lease;
        Operation = operation;
        Approval = approval;
    }

    public void Cancel() => consumed = true;

    // Called immediately before dispatch with the broker's current target and
    // the operation about to run. Any attempt consumes the request.
    public bool Dispatch(BrowserTarget current, BrowserOperation operation, BrowserApproval? approval)
    {
        if (consumed || !lease.Active) return false;
        consumed = true;
        if (!BrowserControlLease.Matches(lease.Target, current))
        {
            lease.Revoke();
            return false;
        }
        if (!Operation.Equals(operation)) return false;
        return Approval == null ? approval == null : ReferenceEquals(Approval, approval);
    }
}
