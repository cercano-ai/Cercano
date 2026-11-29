using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

internal static class Program
{
    internal static void Require(bool value) { if (!value) throw new InvalidOperationException("TLS fixture assertion failed"); }
    static string stage = "arguments";
    static int currentMode = -1;
    static void Diagnostic(bool failed, int connections = 0) =>
        Console.Error.WriteLine($"TLS fixture stage={stage} mode={currentMode} failed={failed} connections={connections}");
    static async Task Main(string[] args)
    {
        try
        {
            if (args.SequenceEqual(new[] { "--self-test" })) { await SelfTest(); Console.WriteLine("TLS gate fake checks PASS (no sockets/TLS)"); return; }
            Require(args.Length == 2 && args[0] == "--native-approved" && OperatingSystem.IsMacOS());
            Require(Environment.GetEnvironmentVariable("DOTNET_SYSTEM_NET_SECURITY_USENETWORKFRAMEWORK") == "1");
            await Native(args[1]);
            // The outer owner reports PASS only after group cleanup and witness EOF.
        }
        catch { Diagnostic(true); Environment.ExitCode = 1; }
    }

    // Synchronous validation callback, bounded even if its controller disappears.
    internal sealed class Gate : IDisposable
    {
        readonly ManualResetEventSlim release = new(false);
        readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int decision;
        public Task Entered => entered.Task;
        public bool Validate(bool pinned)
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new AuthenticationException("fixture gate timeout");
            if (Volatile.Read(ref decision) == 2) throw new AuthenticationException("fixture rejection");
            return pinned && Volatile.Read(ref decision) == 1;
        }
        public void Release(int value) { Volatile.Write(ref decision, value); release.Set(); }
        public void Dispose() => release.Dispose();
    }
    static bool Held(JsonElement r) => r.GetProperty("HandshakeComplete").GetBoolean()
        && r.GetProperty("ReadAttempted").GetBoolean()
        && r.GetProperty("Observation").GetString() == "bounded-read-timeout"
        && r.GetProperty("Bytes").GetInt64() == 0;
    static bool Suppressed(JsonElement r, bool callbackReached) => callbackReached
        && r.GetProperty("HandshakeComplete").GetBoolean()
        && r.GetProperty("ReadAttempted").GetBoolean()
        && r.GetProperty("Bytes").GetInt64() == 0
        && (r.GetProperty("Terminal").GetString() is "eof" or "alert");
    static JsonElement Fake(bool handshake = true, bool read = true, long bytes = 0,
                            string observation = "bounded-read-timeout", string terminal = "eof") =>
        JsonSerializer.SerializeToElement(new { HandshakeComplete = handshake, ReadAttempted = read,
                                               Bytes = bytes, Observation = observation, Terminal = terminal });
    // Only presence is protocol-relevant. Raw child diagnostics must never be relayed.
    internal static async Task<bool> DrainDiagnostics(TextReader reader, CancellationToken token)
    {
        var buffer = new char[1024];
        bool present = false;
        while (await reader.ReadAsync(buffer.AsMemory(), token) != 0) present = true;
        return present; // bounded scratch only; never accumulate diagnostic text
    }

    sealed class SyntheticDiagnostics(int remaining) : TextReader
    {
        public int Reads { get; private set; }
        public override Task<string> ReadToEndAsync(CancellationToken token) =>
            throw new InvalidOperationException("unbounded diagnostic read");
        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken token = default)
        {
            Require(buffer.Length <= 1024);
            token.ThrowIfCancellationRequested();
            Reads++;
            int count = Math.Min(remaining, buffer.Length);
            buffer.Span[..count].Fill('x'); // synthetic only; no captured runtime data
            remaining -= count;
            return ValueTask.FromResult(count);
        }
    }
    static async Task SelfTest()
    {
        using var emptyDiagnostics = new SyntheticDiagnostics(0);
        Require(!await DrainDiagnostics(emptyDiagnostics, CancellationToken.None));
        using var largeDiagnostics = new SyntheticDiagnostics(1024 * 1024);
        Require(await DrainDiagnostics(largeDiagnostics, CancellationToken.None));
        Require(largeDiagnostics.Reads > 1024); // drain through EOF, do not stop/close on first bytes
        Require(Held(Fake()) && Suppressed(Fake(terminal: "eof"), true));
        Require(Suppressed(Fake(terminal: "alert"), true));
        Require(!Held(Fake(bytes: 1)) && !Suppressed(Fake(bytes: 1), true));
        Require(!Held(Fake(handshake: false)) && !Suppressed(Fake(handshake: false), true));
        Require(!Held(Fake(read: false)) && !Suppressed(Fake(read: false), true));
        Require(!Held(Fake(observation: "unobserved")));
        Require(!Suppressed(Fake(), false)); // callback never reached / failed controller
        Require(!Suppressed(Fake(terminal: "timeout"), true));
        Require(!Suppressed(Fake(terminal: "read-failed"), true));
        foreach (int decision in new[] { 0, 1, 2 })
        {
            using var gate = new Gate();
            var callback = Task.Run(() => gate.Validate(true));
            await gate.Entered.WaitAsync(TimeSpan.FromSeconds(2));
            Require(!callback.IsCompleted); // explicit entered/release barrier, no sleep-based assertion
            gate.Release(decision);
            if (decision == 2) { try { await callback; Require(false); } catch (AuthenticationException) { } }
            else Require(await callback == (decision == 1));
        }
        using var mismatch = new Gate(); mismatch.Release(1); Require(!mismatch.Validate(false));
    }
    static X509Certificate2 Client(ECDsa key)
    {
        var request = new CertificateRequest("CN=synthetic", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.2") }, false));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
    }
    static async Task Native(string executable)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("macOS fixture only");
        stage = "runtime-and-temp";
        Require(Environment.Version == new Version(10, 0, 12));
        var directory = Environment.GetEnvironmentVariable("TMPDIR");
        Require(!string.IsNullOrEmpty(directory) && Path.IsPathFullyQualified(directory));
        Require(Path.TrimEndingDirectorySeparator(Path.GetTempPath()) == directory);
        Require(File.GetUnixFileMode(directory!) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute));
        stage = "identity";
        using var overall = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var token = overall.Token;
        // Independent process-local signers. Only public SPKI crosses the child pipes.
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var client = Client(key);
        using var unknownKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var unknown = Client(unknownKey);
        using var child = new Process { StartInfo = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true } };
        child.StartInfo.ArgumentList.Add("--fixture"); child.StartInfo.ArgumentList.Add(Path.Combine(directory!, "s"));
        bool startAttempted = false, started = false, statusKnown = false, cleanupOK = true;
        try
        {
            stage = "server-start";
            startAttempted = true;
            started = child.Start(); Require(started);
            var errors = DrainDiagnostics(child.StandardError, token);
            async Task<JsonElement> Read()
            {
                // Child protocol has a fixed tiny public-data schema; never relay diagnostics.
                var buffer = new char[4096]; int length = 0;
                while (true)
                {
                    Require(length < buffer.Length);
                    Require(await child.StandardOutput.ReadAsync(buffer.AsMemory(length, 1), token) == 1);
                    if (buffer[length] == '\n') break;
                    length++;
                }
                using var doc = JsonDocument.Parse(new string(buffer, 0, length)); return doc.RootElement.Clone();
            }
            async Task Send(string value) { await child.StandardInput.WriteLineAsync(value.AsMemory(), token); await child.StandardInput.FlushAsync(token); }
            stage = "server-ready";
            var ready = await Read();
            var pin = Convert.FromBase64String(ready.GetProperty("Pin").GetString()!); Require(pin.Length == 91);
            await Send(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));
            // Reject, throw, accept twice (fresh connection), unknown client.
            foreach (int mode in new[] { 0, 2, 1, 1, 3 })
            {
                currentMode = mode; stage = "mode-start"; Diagnostic(false);
                await Send("start");
                using var gate = new Gate();
                using var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false };
                int connections = 0;
                handler.ConnectCallback = async (_, ct) =>
                {
                    Require(Interlocked.Increment(ref connections) == 1); // forbid transparent retry
                    var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    try { await socket.ConnectAsync(new UnixDomainSocketEndPoint(Path.Combine(directory!, "s")), ct); return new NetworkStream(socket, ownsSocket: true); }
                    catch { socket.Dispose(); throw; }
                };
                handler.SslOptions = new SslClientAuthenticationOptions
                {
                    EnabledSslProtocols = SslProtocols.Tls13, AllowTlsResume = false,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    ClientCertificates = new X509CertificateCollection { mode == 3 ? unknown : client },
                    RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    {
                        // No name/root fallback, stores, enrollment from candidate, or network chain building.
                        using var leaf = certificate == null ? null : new X509Certificate2(certificate);
                        using var publicKey = leaf?.GetECDsaPublicKey();
                        bool matches = publicKey != null && CryptographicOperations.FixedTimeEquals(publicKey.ExportSubjectPublicKeyInfo(), pin);
                        return gate.Validate(matches);
                    }
                };
                using var http = new HttpClient(handler);
                using var request = new HttpRequestMessage(HttpMethod.Post, "https://unix.invalid/fixture") { Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionExact, Content = new ByteArrayContent(new byte[] { 0, 0, 0, 0, 0 }) };
                // Unknown-client rejection may abort native TLS before managed validation.
                if (mode == 3) gate.Release(1);
                stage = "handshake-callback";
                var pending = http.SendAsync(request, token);
                if (mode != 3)
                {
                    await gate.Entered.WaitAsync(TimeSpan.FromSeconds(8), token);
                    Require(!pending.IsCompleted);
                }
                stage = "held-observation";
                await Send("probe"); var observation = await Read();
                // Unknown-client is admission refusal only, never suppression coverage.
                if (mode != 3) Require(Held(observation));
                if (mode != 3) gate.Release(mode);
                stage = "released-observation";
                await Send("finish"); // allow the server's post-release read before waiting for HTTP failure
                // Server intentionally stops at the HTTP/2 preface; no HTTP/RPC service or retry acceptance.
                try { using var response = await pending.WaitAsync(TimeSpan.FromSeconds(10), token); Require(false); }
                catch (HttpRequestException) { }
                Require(connections == 1);
                stage = "result"; Diagnostic(false, connections);
                var result = await Read();
                Require(!result.GetProperty("DidResume").GetBoolean());
                var bytes = result.GetProperty("Bytes").GetInt64();
                var enrolled = result.GetProperty("Enrollments").GetInt32();
                if (mode == 1) Require(bytes == 24 && enrolled == 1 && result.GetProperty("Accepted").GetBoolean() && result.GetProperty("Preface").GetBoolean());
                else if (mode != 3) Require(Suppressed(result, gate.Entered.IsCompletedSuccessfully) && enrolled == 1 && !result.GetProperty("Preface").GetBoolean());
                if (mode == 3) Require(enrolled == 1 && !result.GetProperty("Accepted").GetBoolean()
                    && !result.GetProperty("HandshakeComplete").GetBoolean()
                    && !result.GetProperty("ReadAttempted").GetBoolean()
                    && result.GetProperty("Observation").GetString() == "handshake-failed");
            }
            stage = "server-exit";
            child.StandardInput.Close();
            await child.WaitForExitAsync(token); statusKnown = true;
            Require(child.ExitCode == 0 && !await errors);
        }
        finally
        {
            // Start failure must not query Id. No process-tree enumeration; the
            // outer unreaped group owner also covers Go on abrupt .NET exit.
            if (started && !statusKnown)
            {
                try
                {
                    if (!child.HasExited) child.Kill();
                    statusKnown = child.WaitForExit(3000);
                }
                catch { cleanupOK = false; }
            }
            // Only the Python owner inspects/removes the directory after its
            // signal-before-reap and nested-child witness barrier. Never delete
            // Keychain residue here (including on a clean child exit).
            if ((startAttempted && !statusKnown) || !cleanupOK) cleanupOK = false;
            // Do not throw from finally and mask the original failure.
            if (!cleanupOK) Environment.ExitCode = 1;
        }
        Require(cleanupOK);
    }
}
