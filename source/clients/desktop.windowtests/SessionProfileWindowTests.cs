using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// The footer profile chip: hidden by default, visible while the selected
// owned chat runs the "plan" profile, hidden again after leaving.
public class SessionProfileWindowTests
{
    [AvaloniaFact]
    public async Task ProfileChipIsHiddenByDefault()
    {
        using var window = await Open();
        var chip = window.Control<TextBlock>("ProfileChip");
        Assert.False(chip.IsVisible);
        Assert.Equal("", window.Model.ProfileLabel);
        Assert.Equal(0, window.Session.Sends);
    }

    [AvaloniaFact]
    public async Task PlanCommandShowsTheChipUntilItIsLeft()
    {
        using var window = await Open();
        window.Model.Draft = "/plan";
        await window.Model.Send();
        window.UpdateLayout();
        var chip = window.Control<TextBlock>("ProfileChip");
        Assert.True(chip.IsVisible);
        Assert.Equal("PLAN", chip.Text);
        Assert.Equal("PLAN", window.Model.ProfileLabel);
        Assert.Equal(1, window.Session.Sets);
        Assert.Equal(0, window.Session.Sends);

        window.Model.Draft = "/plan off";
        await window.Model.Send();
        window.UpdateLayout();
        Assert.False(chip.IsVisible);
        Assert.Equal("", window.Model.ProfileLabel);
        Assert.Equal(2, window.Session.Sets);
        Assert.Equal(0, window.Session.Sends);
    }

    private static async Task<ProfileWindow> Open()
    {
        var session = new ProfileFixture();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "test", default);
        await model.HistoryLoaded;
        var window = new MainWindow { DataContext = model };
        window.Show();
        window.UpdateLayout();
        return new ProfileWindow(session, model, window);
    }

    private sealed class ProfileWindow(ProfileFixture session, WorkspaceViewModel model, MainWindow window) : IDisposable
    {
        public ProfileFixture Session => session;
        public WorkspaceViewModel Model => model;
        public MainWindow Window => window;
        public void UpdateLayout() => window.UpdateLayout();
        public T Control<T>(string name) where T : Control => window.FindControl<T>(name)!;
        public void Dispose() => session.Dispose();
    }

    private sealed class ProfileFixture : IAgentSession, ITurnSession, ISessionProfileSession
    {
        public int Sends { get; private set; }
        public int Sets { get; private set; }
        public string? LastSet { get; private set; }
        public string? PinnedConversation => "mine";

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("mine", "Own", "", ""), new("other", "Other", "", "")]);

        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) =>
            EmptyHistory();

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            CancellationToken token)
        {
            Sends++;
            throw new InvalidOperationException("A slash command must never send a turn.");
        }

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            IReadOnlyList<Agent.InlineImage> images, CancellationToken token) => SendAsync(id, text, token);

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            IReadOnlyList<Agent.InlineImage> images, string devWorkDir, CancellationToken token) =>
            SendAsync(id, text, token);

        public Task<SessionProfileState> ReadProfileAsync(string chat, CancellationToken token) =>
            Task.FromResult(new SessionProfileState("", ["default", "plan"]));

        public Task<bool> SetProfileAsync(string chat, string name, CancellationToken token)
        {
            Sets++;
            LastSet = name;
            return Task.FromResult(true);
        }

        public async IAsyncEnumerable<string> ProfileChanges(string chat,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) =>
            throw new NotSupportedException();
        public void Dispose() { }

        private async IAsyncEnumerable<HistoryPage> EmptyHistory()
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}
