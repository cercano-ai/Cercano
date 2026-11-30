using System.Net.Sockets;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Cercano.ComputerUse.Development;

// Private fixture protocol on stdin/stdout, never service authority.
internal static class Coexistence {
    public static async Task Run(string path) {
        using var overall = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        CallOptions Options() => new(deadline: DateTime.UtcNow.AddSeconds(30), cancellationToken: overall.Token);
        var handler = new SocketsHttpHandler { UseProxy = false };
        handler.ConnectCallback = async (_, token) => {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try { await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), token); return new NetworkStream(socket, ownsSocket: true); }
            catch { socket.Dispose(); throw; }
        };
        using (var channel = GrpcChannel.ForAddress("http://unix.invalid", new GrpcChannelOptions { HttpHandler = handler, DisposeHttpClient = true })) {
            var client = new DevelopmentObservationService.DevelopmentObservationServiceClient(channel);
            var bytes = new byte[32]; bytes[0] = 1;
            var id = ByteString.CopyFrom(bytes);
            var req = new OperationRequest { OperationId = id };
            void Require(bool ok) { if (!ok) throw new Exception("coexistence assertion failed"); }
            Require((await client.ObserveAsync(new ObserveRequest { OperationId = id, Target = "A-first" }, Options())).Status == ObservationStatus.Observed);
            var expected = ByteString.CopyFrom(new byte[] { 65, 0, 255 });
            Require((await client.FetchAsync(req, Options())).Envelope.Equals(expected));
            Require((await client.ObserveAsync(new ObserveRequest { OperationId = id, Target = "A-replay" }, Options())).Status == ObservationStatus.Observed);
            await client.AcknowledgeAsync(req, Options());
            await client.AcknowledgeAsync(req, Options());
            Require((await client.GetStatusAsync(req, Options())).Status == ObservationStatus.Observed);
            Require((await client.ObserveAsync(new ObserveRequest { OperationId = id, Target = "A-after-ack" }, Options())).Status == ObservationStatus.Observed);
            try { await client.FetchAsync(req, Options()); throw new Exception("ACK retained payload"); }
            catch (RpcException e) when (e.StatusCode == StatusCode.NotFound) { }
            Console.Write("R"); Console.Out.Flush();
            var command = new char[1];
            if (await Console.In.ReadAsync(command.AsMemory(), overall.Token) != 1 || command[0] != 'F') throw new Exception("finish command missing");
        }
        // Channel has actually been disposed before the exit marker.
        Console.Write("X"); Console.Out.Flush();
    }
}
