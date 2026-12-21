using System.Runtime.CompilerServices;
using Grpc.Core;
using Wire = global::Agent;

namespace Cercano.Desktop;

public interface ICloudLoginSession
{
    string Address { get; }
    bool CanLogin { get; }
    IAsyncEnumerable<LoginStep> LoginAsync(bool claude, string profile, bool setActive, CancellationToken token);
    Task<bool> SubmitCodeAsync(string id, string code, CancellationToken token);
}

public sealed record LoginStep(string Url, string ManualUrl, string UserCode, string LoginId, bool Done, bool Ok);

public sealed partial class AgentSession : ICloudLoginSession
{
    public bool CanLogin => !isolated && !viewer;

    public async IAsyncEnumerable<LoginStep> LoginAsync(bool claude, string profile, bool setActive,
        [EnumeratorCancellation] CancellationToken token)
    {
        EnsureCloudLoginAllowed();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = request.Token;
        ct.ThrowIfCancellationRequested();

        var steps = claude
            ? ReadLoginStepsAsync(
                () => client.StartClaudeLogin(new Wire.StartClaudeLoginRequest { ProfileName = profile, CreateOnly = true, SetActive = setActive }, cancellationToken: ct),
                static e => new LoginStep(e.AuthorizeUrl, e.ManualAuthorizeUrl, "", e.LoginId, e.Done, e.Ok), ct)
            : ReadLoginStepsAsync(
                () => client.StartChatGPTLogin(new Wire.StartChatGPTLoginRequest { ProfileName = profile, CreateOnly = true, SetActive = setActive }, cancellationToken: ct),
                static e => new LoginStep(e.VerificationUrl, "", e.UserCode, "", e.Done, e.Ok), ct);

        await foreach (var step in steps.ConfigureAwait(false))
            yield return step;
    }

    private static async IAsyncEnumerable<LoginStep> ReadLoginStepsAsync<T>(
        Func<AsyncServerStreamingCall<T>> start, Func<T, LoginStep> map,
        [EnumeratorCancellation] CancellationToken token)
    {
        using var call = Start();
        while (await MoveNextAsync().ConfigureAwait(false))
        {
            var step = map(call.ResponseStream.Current);
            yield return step;
            if (step.Done) yield break;
        }

        AsyncServerStreamingCall<T> Start()
        {
            try { return start(); }
            catch (RpcException) { throw LoginRpcFailure(token); }
        }

        async Task<bool> MoveNextAsync()
        {
            try { return await call.ResponseStream.MoveNext(token).ConfigureAwait(false); }
            catch (RpcException) { throw LoginRpcFailure(token); }
        }
    }

    private static InvalidOperationException LoginRpcFailure(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // RPC details can contain authorization data and must not reach the UI.
        return new InvalidOperationException("Could not complete cloud sign-in.");
    }

    public async Task<bool> SubmitCodeAsync(string id, string code, CancellationToken token)
    {
        EnsureCloudLoginAllowed();
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = request.Token;
        ct.ThrowIfCancellationRequested();
        try
        {
            using var call = client.SubmitClaudeLoginCodeAsync(new Wire.SubmitClaudeLoginCodeRequest { LoginId = id, Code = code },
                deadline: DateTime.UtcNow.AddSeconds(30), cancellationToken: ct);
            return (await call.ResponseAsync.ConfigureAwait(false)).Accepted;
        }
        catch (RpcException)
        {
            ct.ThrowIfCancellationRequested();
            return false;
        }
    }

    private void EnsureCloudLoginAllowed()
    {
        if (!CanLogin) throw new InvalidOperationException("Cloud sign-in is disabled for this session.");
    }
}
