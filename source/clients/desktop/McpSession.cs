using Grpc.Core;

namespace Cercano.Desktop;

/// <summary>Enabled is null and Transport empty when the agent does not report them.</summary>
public sealed record McpEntry(string Name, string State, int ToolCount, string RegistrationId = "",
    bool? Enabled = null, string Transport = "");
public enum McpAction { Remove, Restart, Enable, Disable }
public enum McpOutcome { Created, Changed, Duplicate, Unsupported, Unknown }
public interface IMcpSession
{
    string Address { get; }
    Task<IReadOnlyList<McpEntry>> ListServersAsync(CancellationToken token);
    Task<McpOutcome> ChangeServerAsync(McpEntry entry, McpAction action, CancellationToken token);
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
            s.State is "ready" or "warming" or "failed" or "disabled" ? s.State : "unknown", s.ToolCount, s.RegistrationId,
            s.HasEnabled ? s.Enabled : null, s.Transport == "stdio" ? s.Transport : "")).ToArray();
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

    public async Task<McpOutcome> ChangeServerAsync(McpEntry entry, McpAction action, CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException();
        if (string.IsNullOrWhiteSpace(entry.RegistrationId) || string.IsNullOrWhiteSpace(entry.Name))
            return McpOutcome.Unsupported;
        var request = new Agent.McpRegistrationRequest { Name = entry.Name, RegistrationId = entry.RegistrationId };
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        linked.Token.ThrowIfCancellationRequested();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        try
        {
            // Never retry by name: another client may have replaced this registration.
            if (action == McpAction.Remove)
            {
                using var call = client.RemoveMcpRegistrationAsync(request, deadline: deadline, cancellationToken: linked.Token);
                return (await call.ResponseAsync.ConfigureAwait(false)).Ok ? McpOutcome.Changed : McpOutcome.Unknown;
            }
            if (action is McpAction.Enable or McpAction.Disable)
            {
                using var set = client.SetMcpRegistrationEnabledAsync(new()
                {
                    Name = entry.Name, RegistrationId = entry.RegistrationId, Enabled = action == McpAction.Enable
                }, deadline: deadline, cancellationToken: linked.Token);
                return (await set.ResponseAsync.ConfigureAwait(false)).Ok ? McpOutcome.Changed : McpOutcome.Unknown;
            }
            if (action != McpAction.Restart) throw new ArgumentOutOfRangeException(nameof(action));
            using var restart = client.RestartMcpRegistrationAsync(request, deadline: deadline, cancellationToken: linked.Token);
            return (await restart.ResponseAsync.ConfigureAwait(false)).Ok ? McpOutcome.Changed : McpOutcome.Unknown;
        }
        catch (RpcException e) when (e.StatusCode == StatusCode.Unimplemented) { return McpOutcome.Unsupported; }
        catch (RpcException) { return McpOutcome.Unknown; }
    }
}
