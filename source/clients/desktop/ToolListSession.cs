using System.Text;
using System.Text.Json;
using Grpc.Core;
using Wire = global::Agent;

namespace Cercano.Desktop;

/// One registered agent tool as surfaced by ListTools.
public sealed record AgentTool(string Name, string Permission, string Description, bool Destructive);

/// The mapped InvokeTool response. <see cref="Error"/> is populated when the tool
/// execution itself failed; the desktop never renders that text, only a fixed row.
public sealed record ToolResult(string ResultType, string Text, string RowsJson, string Json, bool Truncated, string Note, string Error);

public interface IToolListSession
{
    /// Lists the agent's registered tools (the terminal's /tools uses a 3-second
    /// timeout, source/clients/cli/internal/slash/tools.go).
    Task<IReadOnlyList<AgentTool>> ListToolsAsync(CancellationToken token);
    /// Invokes a tool directly (the terminal's /tool uses a 60-second timeout).
    /// The permission gate is client-side: the server never checks the caller tier,
    /// so W/X-tier tools are refused here unless the current mode is bypass, and
    /// R-tier or empty/unknown-tier tools invoke directly.
    Task<ToolResult> InvokeToolAsync(string name, string argsJson, CancellationToken token);
}

/// Thrown when the client-side tier gate refuses an invocation; the message is a
/// fixed client string, never server text.
internal sealed class ToolPermissionException : InvalidOperationException
{
    public ToolPermissionException() : base(ToolRendering.BypassRefusal) { }
}

/// Thrown when InvokeTool refuses coexistence mode with FailedPrecondition; the
/// server's status text is never surfaced.
internal sealed class ToolCoexistenceException : InvalidOperationException
{
    public ToolCoexistenceException() : base(ToolRendering.CoexistenceRefusal) { }
}

internal static class ToolRendering
{
    internal const string BypassRefusal = "Tool refused. W and X tools run only in bypass mode.";
    internal const string CoexistenceRefusal = "Tool refused. Another agent session is active; try again when it is idle.";
    internal const string FailedRow = "Tool failed.";
    // The terminal's usage text (source/clients/cli/internal/slash/tools.go).
    internal const string Usage = "usage: /tool <name> <json-args>   (e.g. /tool LS {\"path\":\".\"})";

    /// The transcript row for a tool result: a failure in the response error field
    /// becomes a fixed warning row (never the server text), anything else is
    /// rendered exactly like the terminal's renderToolResult.
    internal static (TranscriptKind Kind, string Text) ToolOutcome(ToolResult result) =>
        result.Error.Length > 0 ? (TranscriptKind.Warning, FailedRow) : (TranscriptKind.Info, FormatToolResult(result));

    /// Mirrors the /tools handler in source/clients/cli/internal/slash/tools.go:
    /// a markdown table with description truncation at 200 characters, a ⚠ prefix
    /// for destructive tools, and pipe/newline escaping.
    internal static string FormatToolList(IReadOnlyList<AgentTool> tools)
    {
        if (tools.Count == 0) return "no tools registered.";
        var b = new StringBuilder("registered tools:\n\n| name | perm | description |\n| --- | --- | --- |\n");
        foreach (var tool in tools)
        {
            var description = tool.Description.Length > 200 ? tool.Description[..200] + "…" : tool.Description;
            b.Append("| ").Append(tool.Destructive ? "⚠ " + tool.Name : tool.Name)
                .Append(" | ").Append(tool.Permission)
                .Append(" | ").Append(EscapePipes(description)).Append(" |\n");
        }
        return b.ToString();
    }

    /// Mirrors renderToolResult in source/clients/cli/internal/slash/tools.go:
    /// note → italic; text → fenced code block; rows → markdown table with the
    /// stable union of keys; json → fenced JSON block; unknown type → fixed note;
    /// truncation → "\n_(truncated)_" suffix.
    internal static string FormatToolResult(ToolResult result)
    {
        var b = new StringBuilder();
        if (result.Note.Length > 0) b.Append('_').Append(result.Note).Append("_\n\n");
        switch (result.ResultType)
        {
            case "text":
                b.Append("```\n").Append(result.Text);
                if (!result.Text.EndsWith('\n')) b.Append('\n');
                b.Append("```");
                break;
            case "rows":
                try
                {
                    using var document = JsonDocument.Parse(result.RowsJson);
                    var keys = UnionKeys(document.RootElement);
                    if (keys.Count == 0) { b.Append("(no rows)"); return b.ToString(); }
                    b.Append("| ").Append(string.Join(" | ", keys)).Append(" |\n");
                    b.Append('|');
                    foreach (var _ in keys) b.Append(" --- |");
                    b.Append('\n');
                    foreach (var row in document.RootElement.EnumerateArray())
                    {
                        var first = true;
                        foreach (var key in keys)
                        {
                            b.Append(first ? "| " : " | ");
                            b.Append(Cell(row, key));
                            first = false;
                        }
                        b.Append(" |\n");
                    }
                }
                catch (JsonException)
                {
                    // The terminal prints the local parse error; keep it fixed here
                    // so no payload text ever reaches the transcript.
                    b.Append("(rows parse error)");
                    return b.ToString();
                }
                break;
            case "json":
                b.Append("```json\n").Append(result.Json);
                if (!result.Json.EndsWith('\n')) b.Append('\n');
                b.Append("```");
                break;
            default:
                b.Append("(unknown result type: ").Append(result.ResultType).Append(')');
                break;
        }
        if (result.Truncated) b.Append("\n_(truncated)_");
        return b.ToString();
    }

    private static List<string> UnionKeys(JsonElement rows)
    {
        var keys = new List<string>();
        foreach (var row in rows.EnumerateArray())
            foreach (var property in row.EnumerateObject())
                if (!keys.Contains(property.Name)) keys.Add(property.Name);
        return keys;
    }

    // Same shape as the terminal's escapePipes: newlines become spaces and
    // pipes are escaped so table layout cannot be broken by payload text.
    private static string EscapePipes(string value) =>
        value.Replace("\n", " ").Replace("|", "\\|");

    private static string Cell(JsonElement row, string key)
    {
        if (!row.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null) return "<nil>";
        return EscapePipes(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText());
    }
}

public sealed partial class AgentSession : IToolListSession
{
    public async Task<IReadOnlyList<AgentTool>> ListToolsAsync(CancellationToken token)
    {
        RefuseToolAccess();
        token.ThrowIfCancellationRequested();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = linked.Token;
        try
        {
            // One call only. The terminal's /tools handler wraps ListTools in a
            // 3-second timeout (source/clients/cli/internal/slash/tools.go).
            var response = await client.ListToolsAsync(new Wire.ListToolsRequest(),
                deadline: DateTime.UtcNow.AddSeconds(3), cancellationToken: ct).ResponseAsync.ConfigureAwait(false);
            return response.Tools.Select(t => new AgentTool(t.Name, t.Permission, t.Description, t.Destructive)).ToArray();
        }
        catch (RpcException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
    }

    public async Task<ToolResult> InvokeToolAsync(string name, string argsJson, CancellationToken token)
    {
        RefuseToolAccess();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        token.ThrowIfCancellationRequested();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = linked.Token;
        try
        {
            // The permission gate is client-side: the server never checks the
            // caller tier (source/clients/cli/internal/ui/model.go ResultInvokeTool
            // handler). R-tier and empty/unknown tiers invoke directly; W/X tiers
            // invoke only when the current mode is bypass. The tier comes from a
            // fresh ListTools lookup, the mode from the approval service.
            var tools = await ListToolsAsync(ct).ConfigureAwait(false);
            if (tools.FirstOrDefault(t => t.Name == name)?.Permission is "W" or "X")
            {
                var mode = await ((IApprovalSession)this).ReadApprovalAsync(ct).ConfigureAwait(false);
                if (mode != "bypass") throw new ToolPermissionException();
            }
            // One call only; empty args default to "{}" on the wire (the server
            // defaults too, source/clients/cli/internal/slash/tools.go). The
            // server refuses coexistence mode with FailedPrecondition and reports
            // tool failures in the response error field, never as gRPC errors.
            var response = await client.InvokeToolAsync(
                new Wire.InvokeToolRequest { Name = name, ArgsJson = string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson },
                deadline: DateTime.UtcNow.AddSeconds(60), cancellationToken: ct).ResponseAsync.ConfigureAwait(false);
            return new ToolResult(response.ResultType, response.Text, response.RowsJson,
                response.Json, response.Truncated, response.Note, response.Error);
        }
        catch (RpcException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (RpcException e) when (e.StatusCode == StatusCode.FailedPrecondition)
        {
            throw new ToolCoexistenceException();
        }
    }

    // Same shape as RefuseExport (ExportSession.cs). ListTools and InvokeTool
    // carry no conversation id, so there is no pinned-conversation check here;
    // the chat gating (owned, idle, selected) lives in the workspace layer.
    private void RefuseToolAccess()
    {
        if (viewer) throw new InvalidOperationException("Read-only viewer.");
    }
}
