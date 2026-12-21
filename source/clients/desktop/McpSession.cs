using Grpc.Core;

namespace Cercano.Desktop;

public sealed record McpEntry(string Name, string State, int ToolCount);
public enum McpOutcome { Created, Duplicate, Unsupported, Unknown }
public interface IMcpSession
{
    string Address { get; }
    Task<IReadOnlyList<McpEntry>> ListServersAsync(CancellationToken token);
    Task<McpOutcome> CreateServerAsync(Agent.AddMcpServerRequest request, CancellationToken token);
}

public sealed partial class AgentSession : IMcpSession
{
    public async Task<IReadOnlyList<McpEntry>> ListServersAsync(CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        using var call = client.ListMcpServersAsync(new(), deadline: DateTime.UtcNow.AddSeconds(10), cancellationToken: linked.Token);
        var result = await call.ResponseAsync.ConfigureAwait(false);
        return result.Servers.Select(s => new McpEntry(s.Name,
            s.State is "ready" or "warming" or "failed" ? s.State : "unknown", s.ToolCount)).ToArray();
    }

    public async Task<McpOutcome> CreateServerAsync(Agent.AddMcpServerRequest request, CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        linked.Token.ThrowIfCancellationRequested();
        try
        {
            // Legacy Add replaces existing entries. Never fall back, even after a fresh list.
            using var call = client.CreateMcpServerAsync(request, deadline: DateTime.UtcNow.AddSeconds(30), cancellationToken: linked.Token);
            return (await call.ResponseAsync.ConfigureAwait(false)).Ok ? McpOutcome.Created : McpOutcome.Unknown;
        }
        catch (RpcException e) when (e.StatusCode == StatusCode.AlreadyExists) { return McpOutcome.Duplicate; }
        catch (RpcException e) when (e.StatusCode == StatusCode.Unimplemented) { return McpOutcome.Unsupported; }
        catch (RpcException) { return McpOutcome.Unknown; }
    }
}
