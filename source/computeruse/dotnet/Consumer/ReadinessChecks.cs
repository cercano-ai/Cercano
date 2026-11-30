using System.Text.Json;
using Cercano.ComputerUse.Development;
using Google.Protobuf;

static class ReadinessChecks
{
    public static void Run(string data)
    {
        var vectors = JsonSerializer.Deserialize<Vector[]>(File.ReadAllText(Path.Combine(data, "readiness-vectors.json")))!;
        if (vectors.Length != 10) throw new Exception("missing readiness vectors");
        foreach (var v in vectors)
        {
            IMessage expected = v.Message switch {
                "ReadinessRequest" => new ReadinessRequest(),
                "ObservationReadiness" => new ObservationReadiness { Support = (ObservationSupport)v.Support, Availability = (ObservationAvailability)v.Availability },
                _ => throw new Exception("unknown readiness message")
            };
            var wire = Convert.FromHexString(v.SerializedHex);
            var decoded = expected.Descriptor.Parser.ParseFrom(wire);
            bool ready = decoded is ObservationReadiness r && r.Support == ObservationSupport.Supported && r.Availability == ObservationAvailability.Available;
            if (!decoded.Equals(expected) || !expected.ToByteArray().SequenceEqual(wire) || ready != v.Ready)
                throw new Exception("readiness vector mismatch: " + v.Name);
        }
        Console.WriteLine(".NET readiness vectors/semantics PASS (no network)");
    }
    sealed record Vector(string Name, string Message, string SerializedHex, int Support, int Availability, bool Ready);
}
