using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public class SlashCommandWindowTests
{
    [AvaloniaFact]
    public async Task HelpOpensTheOverlayWithoutSendingATurn()
    {
        using var window = await Open();
        try
        {
            var count = TranscriptCount(window.Model);
            window.Model.Draft = "/help";
            await window.Model.Send();
            window.UpdateLayout();
            Assert.True(window.Control<Panel>("HelpOverlay").IsVisible);
            Assert.Empty(window.Model.Draft);
            Assert.Contains("/search", window.Control<TextBlock>("HelpCommands").Text);
            Assert.Equal(0, window.Session.Sends);
            Assert.Equal(count, TranscriptCount(window.Model));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task SearchOpensFindBarWithTheQueryAndBareSearchKeepsIt()
    {
        using var window = await Open();
        try
        {
            var count = TranscriptCount(window.Model);
            window.Model.Draft = "/search needle";
            await window.Model.Send();
            window.UpdateLayout();
            var query = window.Control<TextBox>("FindQuery");
            Assert.True(window.Control<Border>("FindBar").IsVisible);
            Assert.Equal("needle", query.Text);
            Assert.Equal(0, window.Session.Sends);
            Assert.Equal(count, TranscriptCount(window.Model));

            window.Model.Draft = "/search";
            await window.Model.Send();
            window.UpdateLayout();
            Assert.True(window.Control<Border>("FindBar").IsVisible);
            Assert.True(query.IsFocused);
            Assert.Equal("needle", query.Text);
            Assert.Equal(0, window.Session.Sends);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("/s", "General")]
    [InlineData("/theme", "Appearance")]
    [InlineData("/color", "Appearance")]
    [InlineData("/mcp", "MCP")]
    [InlineData("/runtime", "Runtime")]
    [InlineData("/m", "Local models")]
    [InlineData("/mode", "General")]
    [InlineData("/bypass", "General")]
    public async Task SettingsCommandsOpenTheRoutedPageWithoutSendingATurn(string input, string page)
    {
        using var window = await Open();
        try
        {
            var count = TranscriptCount(window.Model);
            window.Model.Draft = input;
            await window.Model.Send();
            window.UpdateLayout();
            Assert.True(window.Control<Grid>("SettingsRoot").IsVisible);
            Assert.EndsWith(page, window.Control<TextBlock>("SettingsTitle").Text, StringComparison.Ordinal);
            Assert.Equal(0, window.Session.Sends);
            Assert.Equal(count, TranscriptCount(window.Model));
            if (page == "General")
            {
                // The command only opens the page: the mode is read for display and never written.
                Dispatcher.UIThread.RunJobs();
                Assert.True(window.Session.ApprovalReads > 0);
                Assert.Equal(0, window.Session.ApprovalWrites);
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task RenameCommandRenamesTheSelectedChatOnce()
    {
        using var window = await Open();
        try
        {
            var count = TranscriptCount(window.Model);
            window.Model.Draft = "/rename New title";
            await window.Model.Send();
            window.UpdateLayout();
            Assert.Equal(1, window.Session.Renames);
            Assert.Equal("New title", Assert.Single(window.Session.RenamedTitles));
            Assert.Equal("New title", window.Model.Selected!.Title);
            Assert.Empty(window.Model.Draft);
            Assert.Equal(0, window.Session.Sends);
            Assert.Equal(count, TranscriptCount(window.Model));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task HistoryShowsTheChatSearchWithAPaneThatWasOpenOrCollapsed()
    {
        using var window = await Open();
        try
        {
            // Wide window: the Projects pane is already open.
            var selected = window.Model.Selected;
            var count = TranscriptCount(window.Model);
            window.Model.Draft = "/history";
            await window.Model.Send();
            window.UpdateLayout();
            Assert.True(window.Control<Grid>("ProjectsPane").IsVisible);
            Assert.True(window.Control<TextBox>("ChatSearch").IsFocused);
            Assert.Same(selected, window.Model.Selected);
            Assert.Equal(0, window.Session.Sends);
            Assert.Equal(count, TranscriptCount(window.Model));

            // Narrow window: auto-collapse hides the pane first.
            window.Window.Width = 800;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.False(window.Control<Grid>("ProjectsPane").IsVisible);
            window.Model.Draft = "/history";
            await window.Model.Send();
            window.UpdateLayout();
            Assert.True(window.Control<Grid>("ProjectsPane").IsVisible);
            Assert.True(window.Control<TextBox>("ChatSearch").IsFocused);
            Assert.Same(selected, window.Model.Selected);
            Assert.Equal(0, window.Session.Sends);
            Assert.Equal(count, TranscriptCount(window.Model));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task UnknownCommandOpensNothingAndNeverEchoesTheInput()
    {
        using var window = await Open();
        try
        {
            var count = TranscriptCount(window.Model);
            window.Model.Draft = "/nosuchcommand secret-value";
            await window.Model.Send();
            window.UpdateLayout();
            Assert.False(window.Control<Panel>("HelpOverlay").IsVisible);
            Assert.False(window.Control<Border>("FindBar").IsVisible);
            Assert.False(window.Control<Grid>("SettingsRoot").IsVisible);
            Assert.Equal("/nosuchcommand secret-value", window.Model.Draft);
            Assert.Contains("Unknown command", window.Model.Status);
            Assert.DoesNotContain("secret-value", window.Model.Status);
            Assert.DoesNotContain("nosuchcommand", window.Model.Status);
            Assert.Equal(0, window.Session.Sends);
            Assert.Equal(count, TranscriptCount(window.Model));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task RemovedLocusCommandNeverReachesTheModelAndOpensNothing()
    {
        // /locus was removed with the locus policy; like main, the desktop never sends the slash text.
        using var window = await Open();
        try
        {
            var count = TranscriptCount(window.Model);
            window.Model.Draft = "/locus";
            await window.Model.Send();
            window.UpdateLayout();
            Assert.False(window.Control<Panel>("HelpOverlay").IsVisible);
            Assert.False(window.Control<Border>("FindBar").IsVisible);
            Assert.False(window.Control<Grid>("SettingsRoot").IsVisible);
            Assert.Equal(0, window.Session.Sends);
            Assert.Equal(count, TranscriptCount(window.Model));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task QuitRaisesTheWindowClosingEventOnce()
    {
        using var window = await Open();
        try
        {
            var closing = 0;
            window.Window.Closing += (_, e) => { closing++; e.Cancel = true; };
            var count = TranscriptCount(window.Model);
            window.Model.Draft = "/quit";
            await window.Model.Send();
            window.UpdateLayout();
            Assert.Equal(1, closing);
            Assert.Equal(0, window.Session.Sends);
            Assert.Equal(count, TranscriptCount(window.Model));
        }
        finally { window.Close(); }
    }

    private static int TranscriptCount(WorkspaceViewModel model) => model.Transcript.Count;

    private static async Task<CommandWindow> Open()
    {
        var session = new Fixture();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "test", default);
        await model.HistoryLoaded;
        var window = new MainWindow { DataContext = model };
        window.Show();
        return new CommandWindow(session, model, window);
    }

    private sealed class CommandWindow(Fixture session, WorkspaceViewModel model, MainWindow window) : IDisposable
    {
        public Fixture Session => session;
        public WorkspaceViewModel Model => model;
        public MainWindow Window => window;
        public T Control<T>(string name) where T : Control => window.FindControl<T>(name)!;
        public void UpdateLayout() => window.UpdateLayout();
        public void Close() => window.Close();
        public void Dispose() => session.Dispose();
    }

    private sealed class Fixture : IAgentSession, ITurnSession, IChatRenameSession, IApprovalSession
    {
        public int Sends { get; private set; }
        public int Renames { get; private set; }
        public int ApprovalWrites { get; private set; }
        public int ApprovalReads { get; private set; }
        public string Address => "fixture";
        public Task<string> ReadApprovalAsync(CancellationToken token) { ApprovalReads++; return Task.FromResult("permissive"); }
        public Task<bool> WriteApprovalAsync(string mode, CancellationToken token) { ApprovalWrites++; return Task.FromResult(true); }
        public List<string> RenamedTitles { get; } = [];
        public string? PinnedConversation => "mine";

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("mine", "Own", "", ""), new("other", "Other", "", "")]);

        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) =>
            AsyncEnumerable.Empty<HistoryPage>();

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token)
        {
            Sends++;
            throw new InvalidOperationException("A slash command must never send a turn.");
        }

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            IReadOnlyList<Agent.InlineImage> images, CancellationToken token) => SendAsync(id, text, token);

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            IReadOnlyList<Agent.InlineImage> images, string devWorkDir, CancellationToken token) =>
            SendAsync(id, text, token);

        public Task<bool> RenameAsync(string id, string title, CancellationToken token)
        {
            Renames++;
            RenamedTitles.Add(title);
            return Task.FromResult(true);
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
