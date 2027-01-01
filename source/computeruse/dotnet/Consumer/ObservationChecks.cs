using System.Text.Json;
using Cercano.ComputerUse.Development;
using Google.Protobuf;

static class ObservationChecks
{
    static void Require(bool value, string message) { if (!value) throw new Exception(message); }
    // Local semantic validation only, not an authorization boundary or handler.
    static bool ValidId(ByteString id) => id.Length == 32 && id.Any(b => b != 0);
    static bool Valid(IMessage message) => message switch
    {
        ObserveRequest r => ValidId(r.OperationId),
        OperationRequest r => ValidId(r.OperationId),
        OperationStatus s => (int)s.Status >= 1 && (int)s.Status <= 6,
        ObservationPayload or OperationReceipt => true,
        _ => false
    };
    public static void Run(string data)
    {
        var vectors = JsonSerializer.Deserialize<Vector[]>(File.ReadAllText(Path.Combine(data, "observation-vectors.json")))!;
        Require(vectors.Length == 22, "missing observation vectors");
        foreach (var v in vectors)
        {
            var wire = Convert.FromHexString(v.SerializedHex);
            var id = ByteString.CopyFrom(Convert.FromHexString(v.OperationIdHex));
            IMessage expected = v.Message switch
            {
                "ObserveRequest" => new ObserveRequest { OperationId = id, Target = v.Target },
                "OperationRequest" => new OperationRequest { OperationId = id },
                "OperationStatus" => new OperationStatus { Status = (ObservationStatus)v.Status },
                "ObservationPayload" => new ObservationPayload { Envelope = ByteString.CopyFrom(Convert.FromHexString(v.EnvelopeHex)) },
                "OperationReceipt" => new OperationReceipt(),
                _ => throw new Exception("unknown vector message")
            };
            var decoded = expected.Descriptor.Parser.ParseFrom(wire);
            Require(decoded.Equals(expected), v.Name + ": decoded fields");
            Require(Valid(decoded) == v.Valid, v.Name + ": semantic validation");
            // Independent construction, not merely reserialization of parsed data.
            Require(expected.ToByteArray().SequenceEqual(wire), v.Name + ": canonical encoding");
        }
        var service = DevelopmentObservationService.Descriptor;
        Require(service.FullName == "cercano.computeruse.development.DevelopmentObservationService" && service.Methods.Count == 6, "service descriptor");
        string[] names = ["Observe", "GetStatus", "Fetch", "Acknowledge", "Cancel", "GetReadiness"];
        string[] inputs = ["ObserveRequest", "OperationRequest", "OperationRequest", "OperationRequest", "OperationRequest", "ReadinessRequest"];
        string[] outputs = ["OperationStatus", "OperationStatus", "ObservationPayload", "OperationReceipt", "OperationReceipt", "ObservationReadiness"];
        for (int i = 0; i < names.Length; i++)
        {
            var m = service.Methods[i];
            Require(m.Name == names[i] && m.InputType.Name == inputs[i] && m.OutputType.Name == outputs[i] && !m.IsClientStreaming && !m.IsServerStreaming, "method descriptor " + names[i]);
        }
        ReadinessChecks.Run(data);
        Console.WriteLine(".NET observation vectors/semantics/descriptors PASS (no network)");
    }
    sealed record Vector(string Name, string Message, string SerializedHex, bool Valid,
        string OperationIdHex = "", string Target = "", int Status = 0, string EnvelopeHex = "");
}
