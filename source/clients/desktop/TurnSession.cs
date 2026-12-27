using System.Runtime.CompilerServices;
using Grpc.Core;

namespace Cercano.Desktop;

public interface ITurnSession
{
    string? PinnedConversation { get; }
    IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token);
}

public interface IImageTurnSession : ITurnSession
{
    IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
        IReadOnlyList<Agent.InlineImage> images, CancellationToken token);
}

internal interface IWorkspaceTurnSession : IImageTurnSession
{
    IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
        IReadOnlyList<Agent.InlineImage> images, string devWorkDir, CancellationToken token);
}

public sealed partial class AgentSession : IWorkspaceTurnSession
{
    public string? PinnedConversation => pin?.Conversation;

    public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) =>
        SendAsync(id, text, [], token);

    public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
        IReadOnlyList<Agent.InlineImage> images, CancellationToken token) => SendAsync(id, text, images, "", token);

    internal static (string Folder, bool Debug) ResolveFolder(string repo)
    {
        if (!repo.Contains('\0') && Path.IsPathFullyQualified(repo))
            return (Path.TrimEndingDirectorySeparator(Path.GetFullPath(repo)), true);
        return (Environment.CurrentDirectory, false);
    }

    public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
        IReadOnlyList<Agent.InlineImage> images,
        string devWorkDir, [EnumeratorCancellation] CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException("Read-only viewer.");
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (pin != null && pin.Conversation != id) throw new InvalidOperationException("Wrong pinned conversation.");
        var request = new Agent.ProcessRequestRequest { ConversationId = id, Input = text, SupportsAuthRecovery = CanLogin };
        (request.WorkDir, request.DebugMode) = ResolveFolder(devWorkDir);
        request.Images.AddRange(images);
        var sendingTransport = CurrentTransport;
        AsyncServerStreamingCall<Agent.StreamProcessResponse>? call = null;
        try
        {
            while (true)
            {
                Agent.StreamProcessResponse response;
                try
                {
                    if (call == null)
                    {
                        call = sendingTransport.Client.StreamProcessRequest(request, cancellationToken: token);
                        CrashReport.Mark(CrashStage.Waiting);
                    }
                    if (!await call.ResponseStream.MoveNext(token).ConfigureAwait(false)) yield break;
                    response = call.ResponseStream.Current;
                    CrashReport.Mark(CrashStage.Receiving);
                }
                catch (RpcException interruption) when (pin != null && interruption.StatusCode == StatusCode.Unavailable)
                {
                    // Replace the transport for future calls only. Even an opening
                    // failure can follow delivery, so never submit this request again.
                    await RecoverSendTransportAsync(sendingTransport, pin, interruption, token).ConfigureAwait(false);
                    throw;
                }
                yield return response;
            }
        }
        finally { call?.Dispose(); }
    }
}
