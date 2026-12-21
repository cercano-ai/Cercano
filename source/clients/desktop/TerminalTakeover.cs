using Grpc.Core;
using Google.Protobuf;

namespace Cercano.Desktop;

public sealed partial class AgentSession
{
    private static string? TakeoverTarget(RpcException error)
    {
        if (error.StatusCode != StatusCode.AlreadyExists) return null;
        var details = error.Trailers.Where(t => t.Key == "grpc-status-details-bin").ToArray();
        if (details.Length != 1) return null;
        try
        {
            var status = Google.Rpc.Status.Parser.ParseFrom(details[0].ValueBytes);
            if (status.Code != (int)StatusCode.AlreadyExists) return null;
            string? target = null;
            foreach (var detail in status.Details)
            {
                if (!detail.TryUnpack<Google.Rpc.ErrorInfo>(out var info) || info.Reason != "CONVERSATION_CLIENT_ATTACHED") continue;
                if (target != null || !info.Metadata.TryGetValue("terminal", out target) ||
                    string.IsNullOrEmpty(target) || target.Any(c => c < '!' || c > '~')) return null;
            }
            return target;
        }
        catch (InvalidProtocolBufferException) { return null; }
    }

    // Keep the original pin, not a selection path. Do not repeat LifecycleResume or
    // let the startup deadline expire while the user reads the warning.
    private sealed class AttachmentConflict(PinnedHost host, bool isolated, string target) : Exception
    {
        public async Task ConfirmAsync(Func<string, Task<bool>> confirm, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!await confirm(host.Conversation).WaitAsync(token).ConfigureAwait(false))
                throw new OperationCanceledException("Takeover declined.", token);
        }

        public async Task<AgentSession> AttachAsync(CancellationToken token)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            return await ConnectAsync(host.Address, host, deadline.Token, requireIsolation: isolated,
                expectedTerminal: target).ConfigureAwait(false);
        }
    }
}
