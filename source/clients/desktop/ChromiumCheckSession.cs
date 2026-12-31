#if CERCANO_CHROMIUM_BETA
using System.Runtime.CompilerServices;

namespace Cercano.Desktop;

// Explicit `--browser-check` startup for local Chromium beta testing only.
// An in-memory, read-only synthetic chat with one visible HTTPS link. It is not an
// ITurnSession, so nothing can be sent; it never reaches an agent, credentials,
// updates, saved chats, or saved appearance and window files.
internal sealed class ChromiumCheckSession : IAgentSession
{
    internal const string Flag = "--browser-check";
    internal const string Address = "Browser check · test only";
    internal const string LinkText = "Example Domain";
    internal const string LinkUrl = "https://example.com/";
    internal const string Label = "TEST ONLY — local browser check. Synthetic read-only chat; no agent, no credentials.";
    internal const string Unavailable =
        "Browser check unavailable. It requires the opted-in Chromium beta and CERCANO_DISABLE_CREDENTIALS=1.";
    internal static readonly ChatSummary Chat = new("browser-check", "Browser check (test only)", "", "");
    internal static readonly string Content =
        $"{Label}\n\nClick [{LinkText}]({LinkUrl}) to open it in the browser pane.";

    private ChromiumCheckSession() { }

    internal static bool Requested(IEnumerable<string> args) =>
        args.Any(a => a.StartsWith(Flag, StringComparison.Ordinal));

    // Exactly one bare flag, optionally with --daylight. Anything else fails closed.
    internal static bool ValidArgs(IReadOnlyCollection<string> args) =>
        args.Count(a => a == Flag) == 1 && args.All(a => a is Flag or "--daylight");

    // Only after opted-in native preparation connected the beta runtime, and only isolated.
    internal static bool Allowed(WorkspaceViewModel model) =>
        model.BrowserBeta && model.Browsers != null &&
        Environment.GetEnvironmentVariable("CERCANO_DISABLE_CREDENTIALS") == "1";

    internal static async Task StartAsync(WorkspaceViewModel model, IReadOnlyCollection<string> args, CancellationToken token)
    {
        if (!ValidArgs(args) || !Allowed(model))
        {
            model.ReportStatus(Unavailable);
            return;
        }
        await model.LoadAsync(new ChromiumCheckSession(), Address, token);
        if (token.IsCancellationRequested) return;
        model.Selected = Chat;
        await model.HistoryLoaded.WaitAsync(token);
    }

    public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
        Task.FromResult<IReadOnlyList<ChatSummary>>([Chat]);

    public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
    {
        await Task.Yield();
        if (id != Chat.Id) yield break;
        yield return new(false, [new() { Id = "browser-check-reply", Role = "assistant", Content = Content }]);
    }

    public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
    public void Dispose() { }
}
#endif
