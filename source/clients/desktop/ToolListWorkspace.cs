using Grpc.Core;

namespace Cercano.Desktop;

// /tools and /tool wiring (parity with the terminal commands in
// source/clients/cli/internal/slash/tools.go). The /tools and /tool commands
// require an owned, idle, selected chat — the same gating shape as /model
// (WorkspaceSessionModel.cs) and /export (SlashCommands.cs CanExport).
public sealed partial class WorkspaceViewModel
{
    private CancellationTokenSource? toolRunner;

    internal bool CanRunTool =>
        toolRunner == null && !Viewing && MainVisible && !ChangingChat &&
        !lifetime.IsCancellationRequested && reading == null &&
        agent is IToolListSession && Selected is { } chat && Owns(chat.Id) &&
        !active.ContainsKey(chat.Id) && !interrupted.Contains(chat.Id);

    private async Task ListToolsAsync()
    {
        if (agent is not IToolListSession service || Selected is not { } chat) return;
        var chatId = chat.Id;
        toolRunner = new CancellationTokenSource();
        var token = toolRunner.Token;
        Changed(nameof(CanRunTool));
        try
        {
            var tools = await service.ListToolsAsync(token).ConfigureAwait(true);
            if (IsToolChatCurrent(chatId))
                Transcript.Append(new TranscriptRow(Guid.NewGuid().ToString(), TranscriptKind.Info,
                    ToolRendering.FormatToolList(tools)));
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is RpcException or IOException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            Status = "Could not list tools. Check the connection and try again.";
        }
        finally
        {
            toolRunner.Dispose();
            toolRunner = null;
            Changed(nameof(CanRunTool));
        }
    }

    private async Task InvokeToolAsync(string toolName, string[] argsTokens)
    {
        if (agent is not IToolListSession service || Selected is not { } chat) return;
        var chatId = chat.Id;
        toolRunner = new CancellationTokenSource();
        var token = toolRunner.Token;
        Changed(nameof(CanRunTool));
        try
        {
            // The permission tier gate itself is client-side inside the session
            // (IToolListSession.InvokeToolAsync); here we surface its refusals as
            // fixed statuses and render successes or tool failures into the
            // transcript. Blank remaining tokens default to "{}" on the wire.
            var result = await service.InvokeToolAsync(toolName, argsTokens.Length > 0 ? string.Join(' ', argsTokens) : "", token)
                .ConfigureAwait(true);
            if (IsToolChatCurrent(chatId))
            {
                var (kind, text) = ToolRendering.ToolOutcome(result);
                Transcript.Append(new TranscriptRow(Guid.NewGuid().ToString(), kind, text));
            }
        }
        catch (ToolPermissionException)
        {
            Status = ToolRendering.BypassRefusal;
        }
        catch (ToolCoexistenceException)
        {
            Status = ToolRendering.CoexistenceRefusal;
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is RpcException or IOException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            // Never the server's error text; a fixed connection status instead.
            Status = "Tool invocation did not run. Check the connection and try again.";
        }
        finally
        {
            toolRunner.Dispose();
            toolRunner = null;
            Changed(nameof(CanRunTool));
        }
    }

    private bool IsToolChatCurrent(string chatId) =>
        !Viewing && MainVisible && !ChangingChat && !lifetime.IsCancellationRequested &&
        reading == null && agent is IToolListSession && Selected is { } chat && chat.Id == chatId &&
        Owns(chatId) && !active.ContainsKey(chatId) && !interrupted.Contains(chatId);
}
