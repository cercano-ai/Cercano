using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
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
    // Wire v1 matches Python STAGES. Fixed IDs only, <=384 bytes per process.
    // Separate from stderr (discarded) and the inherited cleanup witness.
    static readonly object diagnosticSync = new();
    static FileStream? diagnostic;
    static int diagnosticRecords;
    static byte stage = 1;
    static int currentMode = -1;
    static void OpenDiagnostic()
    {
        try
        {
            if (int.TryParse(Environment.GetEnvironmentVariable("TLS_FIXTURE_DIAGNOSTIC_FD"), out int fd) && fd >= 3)
                diagnostic = new FileStream(new SafeFileHandle((IntPtr)fd, ownsHandle: false), FileAccess.Write, 1, false);
        }
        catch { diagnostic = null; } // advisory setup must not change fixture assertions
    }
    static void Diagnostic(bool failed)
    {
        lock (diagnosticSync)
        {
            if (diagnostic == null || diagnosticRecords >= 128) return;
            diagnosticRecords++;
            try
            {
                diagnostic.Write(new byte[] { stage, checked((byte)(currentMode + 1)), failed ? (byte)2 : (byte)1 });
                diagnostic.Flush(); // publish before native work; survives no-unwind/abrupt exit
            }
            catch { diagnostic = null; } // advisory only; never raw exceptions
        }
    }
    static void Progress(byte value) { stage = value; Diagnostic(false); }
    static async Task Main(string[] args)
    {
        try
        {
            OpenDiagnostic(); Progress(1);
            if (args.SequenceEqual(new[] { "--self-test" })) { await SelfTest(); Console.WriteLine("TLS gate fake checks PASS (no sockets/TLS)"); return; }
            Require((args.Length == 2 || (args.Length == 3 && args[2] == "--accepted-close-barrier")) && args[0] == "--native-approved" && OperatingSystem.IsMacOS());
            Require(Environment.GetEnvironmentVariable("DOTNET_SYSTEM_NET_SECURITY_USENETWORKFRAMEWORK") == "1");
            await Native(args[1], args.Length == 3);
            // The outer owner reports PASS only after group cleanup and witness EOF.
        }
        catch { Diagnostic(true); Environment.ExitCode = 1; }
    }

    // Closing fences new users; draining covers the entire synchronous callback,
    // including pin calculation. Disposing the wait handle alone is not a join.
    internal sealed class Gate : IDisposable
    {
        readonly object sync = new();
        readonly ManualResetEventSlim release = new(false);
        readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int decision, users;
        bool closed, disposed;
        public Task Entered => entered.Task;
        public Task Drained => drained.Task;
        public bool Validate(bool pinned) => Validate(() => pinned);
        public bool Validate(Func<bool> pin)
        {
            lock (sync)
            {
                if (closed) return false;
                users++;
            }
            try
            {
                bool pinned = pin();
                entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(5))) throw new AuthenticationException("fixture gate timeout");
                if (Volatile.Read(ref decision) == 2) throw new AuthenticationException("fixture rejection");
                return pinned && Volatile.Read(ref decision) == 1;
            }
            finally
            {
                lock (sync)
                    if (--users == 0 && closed) drained.TrySetResult();
            }
        }
        public void Release(int value)
        {
            lock (sync)
            {
                if (closed) return;
                Volatile.Write(ref decision, value); release.Set();
            }
        }
        public void Close()
        {
            lock (sync)
            {
                if (closed) return;
                closed = true;
                Volatile.Write(ref decision, 0); release.Set();
                if (users == 0) drained.TrySetResult();
            }
        }
        public void Dispose()
        {
            Close();
            lock (sync)
            {
                Require(users == 0); // never dispose under an admitted callback
                if (!disposed) { release.Dispose(); disposed = true; }
            }
        }
    }
    // Only this owner may cancel the private source. External cancellation merely
    // requests the same dispatch; the retained task covers the entire synchronous
    // Cancel call (including callback failure), not a later CancelAsync call.
    internal sealed class CancellationOwner : IDisposable
    {
        readonly object sync = new();
        readonly CancellationTokenSource source = new();
        readonly CancellationTokenRegistration link;
        Task? dispatch;
        public CancellationToken Token => source.Token;
        public bool IsCancellationRequested => source.IsCancellationRequested;
        public CancellationOwner(CancellationToken overall = default)
        {
            link = overall.Register(() => { _ = Request(); });
        }
        Task Request()
        {
            lock (sync)
                return dispatch ??= Task.Run(() => source.Cancel());
        }
        public Task CancelAndDrainAsync() => Task.WhenAll(Request(), link.DisposeAsync().AsTask());
        public void Dispose()
        {
            // Callers must first drain, or take the native no-unwind exit.
            lock (sync) Require(dispatch?.IsCompleted == true);
            link.Dispose();
            source.Dispose();
        }
    }
    static async Task Observe(Task task) { try { await task; } catch { } }
    internal static async Task<bool> Quiesce(Gate gate, CancellationOwner cancellation,
                                            Task? pending, Task deadline)
    {
        gate.Close(); // fail closed and unblock validation before asking HTTP to cancel
        var all = Task.WhenAll(gate.Drained, Observe(pending ?? Task.CompletedTask), cancellation.CancelAndDrainAsync());
        _ = Observe(all); // also observe a late cancellation failure after the budget expires
        if (await Task.WhenAny(all, deadline) != all) return false;
        try { await all; return true; } catch { return false; }
    }
    // Close is a separate controller action, never a fallback for failed drain.
    internal static async Task<bool> DrainThenRelease(Gate gate, CancellationOwner cancellation,
        Task pending, Task deadline, Func<Task> release)
    {
        if (!await Quiesce(gate, cancellation, pending, deadline)) return false;
        Require(!pending.IsCompletedSuccessfully);
        await release();
        return true;
    }
    static async Task CloseOrderingTests()
    {
        // Intentional cancellation may not turn an unexpected HTTP success into PASS.
        using (var gate = new Gate())
        using (var cancellation = new CancellationOwner())
        {
            bool released = false, failed = false;
            try { await DrainThenRelease(gate, cancellation, Task.CompletedTask, Task.Delay(2000),
                () => { released = true; return Task.CompletedTask; }); }
            catch (InvalidOperationException) { failed = true; }
            Require(failed && !released);
        }
        foreach (bool timeout in new[] { false, true })
        {
            using var gate = new Gate(); using var cancellation = new CancellationOwner();
            var pending = Signal(); var deadline = Signal(); var cancelEntered = Signal();
            using var registration = cancellation.Token.Register(() => cancelEntered.TrySetResult());
            bool released = false;
            var drain = DrainThenRelease(gate, cancellation, pending.Task, deadline.Task,
                () => { Require(pending.Task.IsCompleted && cancellation.IsCancellationRequested); released = true; return Task.CompletedTask; });
            await cancelEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Require(!released && !drain.IsCompleted); // peer remains open while request stalls
            if (timeout) deadline.SetResult(); else pending.SetCanceled();
            Require(await drain.WaitAsync(TimeSpan.FromSeconds(2)) == !timeout);
            Require(released == !timeout);
            pending.TrySetCanceled(); // fake recovery only, no native retry
            Require(await Quiesce(gate, cancellation, pending.Task, Task.Delay(2000)));
        }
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
    sealed class DisposalProbe(Task pending) : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() { Require(pending.IsCompleted); Disposed = true; }
    }
    static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    static async Task LifetimeTests()
    {
        // No scheduling sleeps: pin/callback, request, and cleanup-deadline barriers
        // are independent. WaitAsync abandonment never transfers request ownership.
        foreach (int failure in new[] { 0, 1, 2 })
        {
            using var gate = new Gate();
            using var cancellation = new CancellationOwner();
            var pinEntered = Signal();
            using var pinRelease = new ManualResetEventSlim(false);
            var callback = Task.Run(() => gate.Validate(() =>
            {
                pinEntered.SetResult();
                Require(pinRelease.Wait(TimeSpan.FromSeconds(5)));
                return true;
            }));
            await pinEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var request = Signal();
            var handler = new DisposalProbe(request.Task);
            bool failed = false;
            try
            {
                if (failure == 0) throw new InvalidOperationException("synthetic controller assertion");
                if (failure == 1) await request.Task.WaitAsync(new CancellationToken(true));
                else await request.Task.WaitAsync(TimeSpan.Zero);
            }
            catch (Exception error) when ((failure == 0 && error is InvalidOperationException)
                || (failure == 1 && error is OperationCanceledException)
                || (failure == 2 && error is TimeoutException)) { failed = true; }
            Require(failed);
            Require(!request.Task.IsCompleted && !callback.IsCompleted);
            var deadline = Signal();
            var cleanup = Quiesce(gate, cancellation, request.Task, deadline.Task);
            Require(!cleanup.IsCompleted && !handler.Disposed);
            Require(!gate.Validate(() => throw new InvalidOperationException("late callback admitted")));
            pinRelease.Set();
            Require(!await callback.WaitAsync(TimeSpan.FromSeconds(2)));
            await gate.Drained.WaitAsync(TimeSpan.FromSeconds(2));
            Require(!cleanup.IsCompleted && !handler.Disposed); // callback done != request done
            request.SetException(new HttpRequestException("synthetic expected failure"));
            Require(await cleanup.WaitAsync(TimeSpan.FromSeconds(2)));
            handler.Dispose();
            Require(handler.Disposed && cancellation.IsCancellationRequested);
        }
        // A stuck request must select the no-unwind outcome, not dispose the handler.
        using (var gate = new Gate())
        using (var cancellation = new CancellationOwner())
        {
            var request = Signal(); var deadline = Signal();
            var handler = new DisposalProbe(request.Task);
            var cleanup = Quiesce(gate, cancellation, request.Task, deadline.Task);
            deadline.SetResult();
            Require(!await cleanup.WaitAsync(TimeSpan.FromSeconds(2)) && !handler.Disposed);
            request.SetCanceled(); // fake-only recovery; native branch exits without unwind
            Require(await Quiesce(gate, cancellation, request.Task, Task.Delay(2000)));
            handler.Dispose();
        }
        // A request may finish before a callback: drain must still cover pin work.
        using (var gate = new Gate())
        using (var cancellation = new CancellationOwner())
        using (var resume = new ManualResetEventSlim(false))
        {
            var entered = Signal();
            var callback = Task.Run(() => gate.Validate(() =>
            {
                entered.SetResult(); Require(resume.Wait(TimeSpan.FromSeconds(5)));
                throw new AuthenticationException("synthetic pin failure");
            }));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var deadline = Signal();
            var cleanup = Quiesce(gate, cancellation, Task.CompletedTask, deadline.Task);
            Require(!cleanup.IsCompleted);
            deadline.SetResult(); Require(!await cleanup);
            resume.Set();
            try { await callback; Require(false); } catch (AuthenticationException) { }
            Require(await Quiesce(gate, cancellation, null, Task.Delay(2000)));
            gate.Dispose();
            Require(!gate.Validate(true)); // late callbacks never touch the disposed event
            gate.Release(1); // late controller release is harmless, cannot reopen admission
        }
        // External linked cancellation can already be dispatching while the request
        // and gate are done. A second CancelAsync is not a join of that dispatch.
        foreach (bool callbackFails in new[] { false, true })
        using (var gate = new Gate())
        using (var overall = new CancellationTokenSource())
        using (var cancellation = new CancellationOwner(overall.Token))
        using (var resume = new ManualResetEventSlim(false))
        {
            var entered = Signal(); var deadline = Signal();
            int calls = 0;
            using var registration = cancellation.Token.Register(() =>
            {
                Interlocked.Increment(ref calls);
                entered.SetResult(); Require(resume.Wait(TimeSpan.FromSeconds(5)));
                if (callbackFails) throw new InvalidOperationException("synthetic external cancellation failure");
            });
            var external = Task.Run(() => overall.Cancel());
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            gate.Close(); await gate.Drained;
            var handler = new DisposalProbe(Task.CompletedTask);
            try
            {
                var cleanup = Quiesce(gate, cancellation, Task.CompletedTask, deadline.Task);
                deadline.SetResult();
                bool drained = await cleanup.WaitAsync(TimeSpan.FromSeconds(2));
                Require(!drained && !handler.Disposed);
            }
            finally { resume.Set(); await external.WaitAsync(TimeSpan.FromSeconds(2)); }
            Require(await Quiesce(gate, cancellation, Task.CompletedTask, Task.Delay(2000)) == !callbackFails);
            Require(calls == 1); // retries join the original dispatch, including its failure
        }
        // Cancellation already requested during owner construction is also owned.
        using (var gate = new Gate())
        using (var cancellation = new CancellationOwner(new CancellationToken(true)))
            Require(await Quiesce(gate, cancellation, null, Task.Delay(2000)));
        // Cancellation users are part of ownership too, even after request completion.
        using (var gate = new Gate())
        using (var cancellation = new CancellationOwner())
        using (var resume = new ManualResetEventSlim(false))
        {
            var entered = Signal(); var deadline = Signal();
            using var registration = cancellation.Token.Register(() =>
            {
                entered.SetResult(); Require(resume.Wait(TimeSpan.FromSeconds(5)));
            });
            var cleanup = Quiesce(gate, cancellation, Task.CompletedTask, deadline.Task);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Require(!cleanup.IsCompleted);
            deadline.SetResult(); Require(!await cleanup.WaitAsync(TimeSpan.FromSeconds(2)));
            var retry = Quiesce(gate, cancellation, Task.CompletedTask, Task.Delay(2000));
            Require(!retry.IsCompleted);
            resume.Set(); Require(await retry.WaitAsync(TimeSpan.FromSeconds(2)));
        }
        using (var gate = new Gate())
        using (var cancellation = new CancellationOwner())
        {
            using var registration = cancellation.Token.Register(() => throw new InvalidOperationException("synthetic cancellation failure"));
            Require(!await Quiesce(gate, cancellation, null, Task.Delay(2000)));
        }
        // Controller failure before SendAsync and already-completed success are drainable.
        foreach (Task? pending in new Task?[] { null, Task.CompletedTask, Task.FromCanceled(new CancellationToken(true)) })
        {
            using var gate = new Gate(); using var cancellation = new CancellationOwner();
            Require(await Quiesce(gate, cancellation, pending, Task.Delay(2000)));
        }
        // Close must release a callback already blocked at the real validation gate.
        using (var gate = new Gate())
        using (var cancellation = new CancellationOwner())
        {
            var callback = Task.Run(() => gate.Validate(true));
            await gate.Entered.WaitAsync(TimeSpan.FromSeconds(2));
            Require(await Quiesce(gate, cancellation, callback, Task.Delay(2000)));
            Require(!await callback);
        }
    }
    static async Task SelfTest()
    {
        await LifetimeTests();
        await CloseOrderingTests();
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
    static async Task Native(string executable, bool acceptedCloseBarrier)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("macOS fixture only");
        Progress(2);
        Require(Environment.Version == new Version(10, 0, 12));
        var directory = Environment.GetEnvironmentVariable("TMPDIR");
        Require(!string.IsNullOrEmpty(directory) && Path.IsPathFullyQualified(directory));
        Require(Path.TrimEndingDirectorySeparator(Path.GetTempPath()) == directory);
        Require(File.GetUnixFileMode(directory!) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute));
        Progress(3);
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
            Progress(4);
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
            Progress(5);
            var ready = await Read();
            var pin = Convert.FromBase64String(ready.GetProperty("Pin").GetString()!); Require(pin.Length == 91);
            await Send(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));
            // Reject, throw, accept twice (fresh connection), unknown client.
            foreach (int mode in new[] { 0, 2, 1, 1, 3 })
            {
                currentMode = mode; Progress(6);
                bool barrier = acceptedCloseBarrier && mode == 1;
                await Send(barrier ? "start-close-barrier" : "start");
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
                    RemoteCertificateValidationCallback = (_, certificate, _, _) => gate.Validate(() =>
                    {
                        // No name/root fallback, stores, enrollment from candidate, or network chain building.
                        using var leaf = certificate == null ? null : new X509Certificate2(certificate);
                        using var publicKey = leaf?.GetECDsaPublicKey();
                        bool matches = publicKey != null && CryptographicOperations.FixedTimeEquals(publicKey.ExportSubjectPublicKeyInfo(), pin);
                        return matches;
                    })
                };
                using var http = new HttpClient(handler);
                using var request = new HttpRequestMessage(HttpMethod.Post, "https://unix.invalid/fixture") { Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionExact, Content = new ByteArrayContent(new byte[] { 0, 0, 0, 0, 0 }) };
                // Unknown-client rejection may abort native TLS before managed validation.
                if (mode == 3) gate.Release(1);
                using var cancellation = new CancellationOwner(token);
                Task<HttpResponseMessage>? pending = null;
                try
                {
                    Progress(7);
                    pending = http.SendAsync(request, cancellation.Token);
                    if (mode != 3)
                    {
                        await gate.Entered.WaitAsync(TimeSpan.FromSeconds(8), token);
                        Require(!pending.IsCompleted);
                    }
                    Progress(8);
                    await Send("probe"); var observation = await Read();
                    // Unknown-client is admission refusal only, never suppression coverage.
                    if (mode != 3) Require(Held(observation));
                    if (mode != 3) gate.Release(mode);
                    Progress(9);
                    await Send("finish"); // allow the server's post-release read before waiting for HTTP failure
                    JsonElement result;
                    if (barrier)
                    {
                        result = await Read();
                        Require(result.GetProperty("PeerOpen").GetBoolean()
                            && result.GetProperty("Preface").GetBoolean()
                            && result.GetProperty("Bytes").GetInt64() == 24);
                        // No HTTP success/failure claim here: cancellation is intentional.
                        // Timeout/failure takes the existing no-unwind path; never release
                        // peer close as a recovery retry to make a blocked drain pass.
                        if (!await DrainThenRelease(gate, cancellation, pending, Task.Delay(TimeSpan.FromSeconds(3)),
                            () => Send("release-close")))
                        {
                            Progress(11); Diagnostic(true); Environment.Exit(1);
                            throw new InvalidOperationException("fixture drain failed");
                        }
                        var closed = await Read();
                        Require(!closed.GetProperty("PeerOpen").GetBoolean()
                            && closed.GetProperty("Terminal").GetString() != "close-barrier-failed");
                    }
                    else
                    {
                        // Baseline closes immediately at the preface, without a response.
                        try { using var response = await pending.WaitAsync(TimeSpan.FromSeconds(10), token); Require(false); }
                        catch (HttpRequestException) { }
                        result = await Read();
                    }
                    Require(connections == 1);
                    Progress(10);
                    Require(!result.GetProperty("DidResume").GetBoolean());
                    var bytes = result.GetProperty("Bytes").GetInt64();
                    var enrolled = result.GetProperty("Enrollments").GetInt32();
                    if (mode == 1) Require(bytes == 24 && enrolled == 1 && result.GetProperty("Accepted").GetBoolean() && result.GetProperty("Preface").GetBoolean());
                    else if (mode != 3) Require(Suppressed(result, gate.Entered.IsCompletedSuccessfully) && enrolled == 1 && !result.GetProperty("Preface").GetBoolean());
                    if (mode == 3) Require(enrolled == 1 && !result.GetProperty("Accepted").GetBoolean()
                        && !result.GetProperty("HandshakeComplete").GetBoolean()
                        && !result.GetProperty("ReadAttempted").GetBoolean()
                        && result.GetProperty("Observation").GetString() == "handshake-failed");
                    Progress(13);
                }
                finally
                {
                    // Independent cleanup budget: the overall token may already be canceled.
                    // Never unwind request/handler/gate/identities under active managed work.
                    if (!await Quiesce(gate, cancellation, pending, Task.Delay(TimeSpan.FromSeconds(3))))
                    {
                        Progress(11); Diagnostic(true);
                        Environment.Exit(1); // no managed unwind; outer group/witness owner cleans up
                        throw new InvalidOperationException("fixture drain failed");
                    }
                    if (pending?.IsCompletedSuccessfully == true) pending.Result.Dispose();
                }
            }
            Progress(12);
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
        Progress(14);
    }
}
