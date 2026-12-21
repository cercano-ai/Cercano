using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public class TurnAuthTests
{
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PausedReplyUsesExistingAccount(bool safe)
    {
        using var session = new Fake(safe);
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, session.Address, default);
        var window = new MainWindow { DataContext = vm };
        window.Show();
        try
        {
            vm.Draft = "hello";
            var turn = vm.Send();
            window.UpdateLayout();
            Button Find(string label) => window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, label));
            void Click(Button button) => button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            var fallback = Find("Use backup");
            Assert.Equal(safe, fallback.IsEffectivelyVisible);
            Click(Find("Sign in again"));
            Assert.Equal("work", session.Profile);
            var chat = vm.Selected;
            vm.NewChat();
            Assert.Null(vm.CurrentAuth);
            vm.Selected = chat;
            window.UpdateLayout();
            var action = safe ? fallback : Find("Cancel request");
            Click(action);
            Click(action);
            Assert.Equal(safe ? "fallback" : "cancel", Assert.Single(session.Decisions));
            session.Finish.SetResult();
            await turn;
            Assert.Null(vm.CurrentAuth);
        }
        finally { vm.Stop(); window.Close(); }
    }

    private sealed class Fake(bool safe) : IAgentSession, ITurnSession, ITurnAuthSession
    {
        public string Address => "fixture:123";
        public bool CanLogin => true;
        public string? PinnedConversation => null;
        public string? Profile;
        public List<string> Decisions = [];
        public TaskCompletionSource Finish = new();
        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            var request = new Agent.AuthenticationRequired { ConversationId = id, RequestId = "r", ProfileName = "work",
                Provider = "anthropic", RetrySafe = safe, Fallback = "backup" };
            yield return new() { AuthenticationRequired = request };
            await Finish.Task.WaitAsync(token);
            request.Resolved = true;
            yield return new() { AuthenticationRequired = request };
            yield return new() { FinalResponse = new() };
        }
        public async IAsyncEnumerable<LoginStep> ReauthenticateAsync(Agent.AuthenticationRequired request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            Profile = request.ProfileName;
            await Task.Delay(Timeout.Infinite, token);
            yield break;
        }
        public Task<bool> DecideAuthAsync(Agent.AuthenticationRequired request, string decision, CancellationToken token)
        {
            Assert.Equal("r", request.RequestId);
            Decisions.Add(decision);
            return Task.FromResult(true);
        }
        public IAsyncEnumerable<LoginStep> LoginAsync(bool claude,string profile,bool active,CancellationToken token) => throw new NotSupportedException();
        public Task<bool> SubmitCodeAsync(string id,string code,CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>([]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
