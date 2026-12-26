using System.Net.Sockets;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Cercano.ComputerUse.Development;

if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("Darwin-only fixture");
if (args.Length == 2 && args[0] == "coexistence") { await Coexistence.Run(args[1]); return; }
if (args.Length != 5) throw new ArgumentException("five private Unix socket paths required");
using var overall = new CancellationTokenSource(TimeSpan.FromSeconds(30));
CallOptions Options() => new(deadline: DateTime.UtcNow.AddSeconds(3), cancellationToken: overall.Token);
GrpcChannel Channel(string path) {
    var handler = new SocketsHttpHandler { UseProxy = false };
    handler.ConnectCallback = async (_, token) => {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try { await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), token); return new NetworkStream(socket, ownsSocket: true); }
        catch { socket.Dispose(); throw; }
    };
    // Logical HTTP/2 authority only: ConnectCallback never resolves or connects TCP.
    return GrpcChannel.ForAddress("http://unix.invalid", new GrpcChannelOptions { HttpHandler = handler, DisposeHttpClient = true });
}
static ByteString Id(byte n) { var b = new byte[32]; b[0] = n; return ByteString.CopyFrom(b); }
static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
async Task Error(Func<Task> action, StatusCode code, string? detail = null) {
    try { await action(); throw new Exception($"expected {code}"); }
    catch (RpcException e) {
        Require(e.StatusCode == code, $"expected {code}, got {e.StatusCode}");
        Require(!e.ToString().Contains("secret", StringComparison.Ordinal), "secret leaked");
        if (detail != null) Require(e.Status.Detail == detail, "unexpected sanitized detail");
    }
}
using var channel = Channel(args[0]);
var client = new DevelopmentObservationService.DevelopmentObservationServiceClient(channel);
Task<OperationStatus> Observe(ByteString id, string target = "first") => client.ObserveAsync(new ObserveRequest { OperationId = id, Target = target }, Options()).ResponseAsync;
OperationRequest Req(ByteString id) => new() { OperationId = id };
Task<OperationStatus> Status(ByteString id) => client.GetStatusAsync(Req(id), Options()).ResponseAsync;
Task<ObservationPayload> Fetch(ByteString id) => client.FetchAsync(Req(id), Options()).ResponseAsync;
Task<OperationReceipt> Ack(ByteString id) => client.AcknowledgeAsync(Req(id), Options()).ResponseAsync;
Task<OperationReceipt> Cancel(ByteString id) => client.CancelAsync(Req(id), Options()).ResponseAsync;
var readiness = await client.GetReadinessAsync(new ReadinessRequest(), Options());
Require(readiness.Support == ObservationSupport.Supported && readiness.Availability == ObservationAvailability.Available, "typed readiness");
foreach (var invalid in new[] { ByteString.Empty, ByteString.CopyFrom(new byte[31]), ByteString.CopyFrom(new byte[33]), ByteString.CopyFrom(new byte[32]) }) {
    foreach (var action in new Func<Task>[] { () => Observe(invalid), () => Status(invalid), () => Fetch(invalid), () => Ack(invalid), () => Cancel(invalid) })
        await Error(action, StatusCode.InvalidArgument);
}
await Error(() => Observe(Id(9), new string('é', 9)), StatusCode.InvalidArgument);
foreach (var action in new Func<Task>[] { () => Status(Id(9)), () => Fetch(Id(9)), () => Cancel(Id(9)) }) await Error(action, StatusCode.NotFound);
await Ack(Id(9));
Require((await Observe(Id(1))).Status == ObservationStatus.Observed, "observe");
Require((await Observe(Id(1), "different")).Status == ObservationStatus.Observed, "duplicate");
Require((await Status(Id(1))).Status == ObservationStatus.Observed, "status");
var copy = (await Fetch(Id(1))).Envelope;
var expected = ByteString.CopyFrom(new byte[] { 0, 1, 2, 127, 128, 255 });
Require(copy.Equals(expected), "exact synthetic bytes");
await Ack(Id(1)); await Ack(Id(1));
await Error(() => Fetch(Id(1)), StatusCode.NotFound);
Require(copy.Equals(expected), "ACK changed client-owned copy");
await Cancel(Id(1));
Require((await Status(Id(1))).Status == ObservationStatus.Observed, "completed cancel changed status");
Require((await Observe(Id(1), "changed")).Status == ObservationStatus.Observed, "ACK erased replay fence");
await Error(() => Fetch(Id(1)), StatusCode.NotFound);
var inflight = Observe(Id(2), "wait");
var dispatched = false;
for (int i = 0; i < 100; i++) {
    try { if ((await Status(Id(2))).Status == ObservationStatus.Dispatched) { dispatched = true; break; } }
    catch (RpcException e) when (e.StatusCode == StatusCode.NotFound) { }
    await Task.Delay(10, overall.Token);
}
Require(dispatched, "never DISPATCHED");
await Cancel(Id(2));
Require((await inflight).Status == ObservationStatus.Unknown, "cancelled observe");
Require((await Status(Id(2))).Status == ObservationStatus.Unknown, "cancel status");
await Error(() => Fetch(Id(2)), StatusCode.NotFound);
Require((await Observe(Id(2), "different")).Status == ObservationStatus.Unknown, "cancel replay");
await Error(() => Fetch(Id(2)), StatusCode.NotFound);
Require((await Observe(Id(3), "error")).Status == ObservationStatus.Unknown, "backend error must become sanitized UNKNOWN");
await Error(() => Fetch(Id(3)), StatusCode.NotFound);
for (int i = 1; i <= 3; i++) {
    using var deniedChannel = Channel(args[i]);
    var denied = new DevelopmentObservationService.DevelopmentObservationServiceClient(deniedChannel);
    var code = new[] { StatusCode.Unauthenticated, StatusCode.PermissionDenied, StatusCode.Internal }[i - 1];
    var detail = new[] { "authentication required", "access denied", "identity resolution failed" }[i - 1];
    foreach (var action in new Func<Task>[] {
        () => denied.ObserveAsync(new ObserveRequest { OperationId = Id(1) }, Options()).ResponseAsync,
        () => denied.GetStatusAsync(Req(Id(1)), Options()).ResponseAsync,
        () => denied.FetchAsync(Req(Id(1)), Options()).ResponseAsync,
        () => denied.AcknowledgeAsync(Req(Id(1)), Options()).ResponseAsync,
        () => denied.GetReadinessAsync(new ReadinessRequest(), Options()).ResponseAsync,
        () => denied.CancelAsync(Req(Id(1)), Options()).ResponseAsync }) await Error(action, code, detail);
}
using var absentChannel = Channel(args[4]);
var absent = new DevelopmentObservationService.DevelopmentObservationServiceClient(absentChannel);
await Error(() => absent.GetStatusAsync(Req(Id(1)), Options()).ResponseAsync, StatusCode.Unavailable);
Console.WriteLine("Go/.NET Unix observation wire lifecycle PASS (fake authority only)");
