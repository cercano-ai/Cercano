using System.IO.Pipes;
using System.Net.Sockets;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using TransportFixture;

static void Check(bool ok, string label) { if (!ok) throw new Exception(label); }
static GrpcChannel Channel(string endpoint) {
    var handler = new SocketsHttpHandler { UseProxy = false, ConnectCallback = async (_, ct) => {
        if (OperatingSystem.IsMacOS()) {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try { await socket.ConnectAsync(new UnixDomainSocketEndPoint(endpoint), ct); return new NetworkStream(socket, ownsSocket: true); }
            catch { socket.Dispose(); throw; }
        }
        if (OperatingSystem.IsWindows()) {
            const string prefix = @"\\.\pipe\";
            if (!endpoint.StartsWith(prefix, StringComparison.Ordinal)) throw new Exception("local pipe required");
            var pipe = new NamedPipeClientStream(".", endpoint[prefix.Length..], PipeDirection.InOut, PipeOptions.Asynchronous);
            try { await pipe.ConnectAsync(ct); return pipe; } catch { pipe.Dispose(); throw; }
        }
        throw new PlatformNotSupportedException("fixture supports macOS/Windows only");
    }};
    // This URI is HTTP/2 authority only. ConnectCallback is the sole connector;
    // it never resolves or connects to TCP, even on failure.
    return GrpcChannel.ForAddress("http://fixture.invalid", new GrpcChannelOptions { HttpHandler = handler });
}
static DateTime Deadline() => DateTime.UtcNow.AddSeconds(5);
static async Task Echo(Probe.ProbeClient client, Packet packet, CancellationToken ct) {
    using var call = client.EchoAsync(packet, new Metadata { { "x-fixture", "dotnet" } }, deadline: Deadline(), cancellationToken: ct);
    Check((await call.ResponseAsync).Equals(packet), "byte/metadata echo mismatch");
    Check((await call.ResponseHeadersAsync).GetValue("x-fixture") == "dotnet", "header mismatch");
}
using var overall = new CancellationTokenSource(TimeSpan.FromSeconds(40));
var endpoint = args[0];
using var first = Channel(endpoint);
using var second = Channel(endpoint);
var a = new Probe.ProbeClient(first); var b = new Probe.ProbeClient(second);
var packet = new Packet { Payload = ByteString.CopyFrom(Enumerable.Range(0, 256*1024).Select(i => (byte)((i*31+7)%256)).ToArray()), Nonce = "fixed-nonce", CaptureId = "synthetic-only", Width = 640, Height = 480, Scale = 2, CoordinateFrame = "fixture-pixels" };
await Task.WhenAll(Echo(a, packet, overall.Token), Echo(b, packet, overall.Token)).WaitAsync(overall.Token);
first.Dispose(); await Echo(b, packet, overall.Token);
using (var events = b.Events(new Packet(), deadline: Deadline(), cancellationToken: overall.Token)) {
    for (uint i=1;i<=2;i++) { Check(await events.ResponseStream.MoveNext(overall.Token), "missing event"); Check(events.ResponseStream.Current.Sequence==i, "order"); }
    Check(!await events.ResponseStream.MoveNext(overall.Token), "extra event");
}
// Fault injection deliberately omits explicit cancellation; the prompt gate must reject it.
var suppressCancel = args.Contains("--suppress-stream-cancel");
using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(overall.Token)) {
    var streamDeadline = Deadline();
    using var stream = b.Events(new Packet { Nonce="cancel" }, deadline: streamDeadline, cancellationToken: cancel.Token);
    Check(await stream.ResponseStream.MoveNext(overall.Token), "cancel stream did not start");
    var observeUntil = DateTime.UtcNow.AddSeconds(1);
    if (!suppressCancel) {
        cancel.Cancel();
        try { await stream.ResponseStream.MoveNext(overall.Token); throw new Exception("cancel did not fail"); }
        catch (RpcException e) when (e.StatusCode == StatusCode.Cancelled) { }
    }
    // Independent one-second window from the cancellation request, before the five-second deadline.
    for (;;) {
        var stats = await b.StatsAsync(new Packet(), deadline: observeUntil, cancellationToken: overall.Token);
        Check(stats.Stream.DeadlineExceeded == 0 && stats.Stream.Other == 0, "unexpected stream context reason");
        if (stats.Stream.Canceled == 1 && stats.Stream.CanceledBeforeDeadline == 1) {
            Check(DateTime.UtcNow < observeUntil && DateTime.UtcNow < streamDeadline, "stream cancellation not observed promptly before deadline");
            break;
        }
        Check(DateTime.UtcNow.AddMilliseconds(50) < observeUntil, "prompt stream cancellation not observed before deadline");
        await Task.Delay(25, overall.Token);
    }
}
try { await b.WaitAsync(new Packet(), deadline: DateTime.UtcNow.AddMilliseconds(250), cancellationToken: overall.Token); throw new Exception("deadline did not fail"); }
catch (RpcException e) when (e.StatusCode == StatusCode.DeadlineExceeded) { }
var unaryObserveUntil = DateTime.UtcNow.AddSeconds(1);
for (;;) {
    var stats = await b.StatsAsync(new Packet(), deadline: unaryObserveUntil, cancellationToken: overall.Token);
    Check(stats.Unary.Other == 0, "unexpected unary context reason");
    // grpc-go may see peer cancellation before its own deadline timer fires.
    if (stats.Unary.Canceled + stats.Unary.DeadlineExceeded == 1) {
        Console.WriteLine($"Server context reasons: stream canceled={stats.Stream.Canceled}, before-deadline={stats.Stream.CanceledBeforeDeadline}, deadline={stats.Stream.DeadlineExceeded}; unary canceled={stats.Unary.Canceled}, deadline={stats.Unary.DeadlineExceeded}");
        break;
    }
    Check(DateTime.UtcNow.AddMilliseconds(50) < unaryObserveUntil, "unary expiry not observed");
    await Task.Delay(25, overall.Token);
}
using (var missing = Channel(endpoint + "-absent")) {
    try { await new Probe.ProbeClient(missing).EchoAsync(packet, deadline: DateTime.UtcNow.AddMilliseconds(500), cancellationToken: overall.Token); throw new Exception("absent endpoint succeeded"); }
    catch (RpcException e) when (e.StatusCode is StatusCode.Unavailable or StatusCode.DeadlineExceeded) { }
}
Console.WriteLine("PASS .NET: 256KiB bytes/capture+RPC metadata; two concurrent channels; first close; ordered events; prompt stream cancellation and separate unary expiry observed by server; absent endpoint bounded; no TCP");
