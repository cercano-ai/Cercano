using Avalonia.Controls;
using Avalonia.Media;
using Grpc.Core;

namespace Cercano.Desktop;

public sealed partial class WorkspaceViewModel
{
    private readonly Dictionary<string, TurnAuth> challenges = new();
    public TurnAuth? CurrentAuth => MainVisible && !Viewing && selected != null
        ? challenges.GetValueOrDefault(selected.Id) : null;

    private void ClearAuth(string chat)
    {
        if (challenges.Remove(chat, out var old)) old.Dispose();
        Changed(nameof(CurrentAuth));
    }

    private void UpdateAuth(string chat, ITurnAuthSession session, Agent.AuthenticationRequired request, CancellationToken token)
    {
        if (Viewing || !OwnsTurn(chat, session) || token.IsCancellationRequested) return;
        var same = challenges.GetValueOrDefault(chat)?.Request.RequestId == request.RequestId;
        if (request.Resolved)
        {
            if (same) ClearAuth(chat);
            return;
        }
        if (same) return;
        ClearAuth(chat);
        challenges[chat] = new(this, session, request.Clone(), token);
        Changed(nameof(CurrentAuth));
    }
}

public sealed class TurnAuth(WorkspaceViewModel workspace, ITurnAuthSession session,
    Agent.AuthenticationRequired request, CancellationToken token) : IDisposable
{
    private readonly CancellationTokenSource pending = CancellationTokenSource.CreateLinkedTokenSource(token);
    internal readonly Agent.AuthenticationRequired Request = request;
    internal CloudAccounts? Panel;
    internal CloudAccounts CreatePanel() => new(workspace, this, session, pending.Token);
    public void Dispose()
    {
        pending.Cancel();
        pending.Dispose();
        Panel = null;
    }
}

public sealed class AuthPanel : Decorator
{
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Child = DataContext is TurnAuth prompt ? prompt.Panel ??= prompt.CreatePanel() : null;
    }
}

public sealed partial class CloudAccounts
{
    internal CloudAccounts(WorkspaceViewModel model, TurnAuth prompt, ITurnAuthSession session, CancellationToken token)
    {
        workspace = model;
        page = token;
        launch = uri => TopLevel.GetTopLevel(this)!.Launcher.LaunchUriAsync(uri);
        BindLoginActions();
        Reset("");
        var request = prompt.Request;
        var signIn = new Button { Content = "Sign in again", IsVisible = request.Provider is "anthropic" or "openai-responses" }.As(ActionKind.Primary);
        var fallback = new Button { Content = $"Use {request.Fallback}", IsVisible = request.RetrySafe && !string.IsNullOrWhiteSpace(request.Fallback) }.As(ActionKind.Secondary);
        var stop = new Button { Content = "Cancel request" }.As(ActionKind.Danger);
        var actions = new WrapPanel { Children = { signIn, fallback, stop } };
        Content = new StackPanel { Spacing = 6, Margin = new(12), Children =
        {
            new TextBlock { TextWrapping = TextWrapping.Wrap, Text = $"Sign in to {request.ProfileName} ({request.Provider}) on {session.Address}. " +
                (request.RetrySafe ? "Your request is paused." : "A reply already started. After sign-in, send a new request.") },
            actions, status, device, link, open, code, submit, cancel
        }};
        bool Current() => !token.IsCancellationRequested && workspace.CurrentAuth == prompt && workspace.LoginSession == session;
        token.Register(() => Avalonia.Threading.Dispatcher.UIThread.Post(() => Reset("")));
        open.As(ActionKind.Secondary);
        submit.As(ActionKind.Primary);
        cancel.As(ActionKind.Secondary).Content = "Stop sign-in";
        cancel.Click += (_, _) => Reset("Sign-in stopped.");
        signIn.Click += async (_, _) =>
        {
            if (!Current() || attempt != null || !actions.IsEnabled) return;
            signIn.IsEnabled = false;
            await RunLogin(session, request.Provider == "anthropic", t => session.ReauthenticateAsync(request, t), false);
            signIn.IsEnabled = true;
        };
        fallback.Click += async (_, _) => await Decide("fallback");
        stop.Click += async (_, _) => await Decide("cancel");
        async Task Decide(string decision)
        {
            if (!Current() || !actions.IsEnabled || decision == "fallback" && !fallback.IsVisible) return;
            actions.IsEnabled = false;
            Reset("Waiting for the agent…");
            try { if (await session.DecideAuthAsync(request, decision, token)) return; }
            catch (Exception ex) when (ex is RpcException or IOException or InvalidOperationException or OperationCanceledException) { }
            if (!token.IsCancellationRequested) status.Text = "Decision not confirmed. Use Stop to end the request.";
        }
    }
}
