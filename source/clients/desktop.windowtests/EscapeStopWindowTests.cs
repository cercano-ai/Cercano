using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.WindowTests;

// Plain Escape is the keyboard equivalent of the selected working chat's Stop button.
// Every existing Escape layer (Help, Find, Settings, previews, menus) is dismissed first.
public sealed class EscapeStopWindowTests
{
    private static RawInputModifiers Primary => OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;

    [AvaloniaFact]
    public async Task EscapeInFocusedComposerStopsSelectedWorkingChat()
    {
        using var f = await Open();
        var reply = f.Start("hello");
        var editor = Editor(f.Window);
        Assert.True(editor.Focus());
        editor.Text = "keep me";

        Press(f.Window, PhysicalKey.Escape);
        await reply.WaitAsync(TimeSpan.FromSeconds(5));
        Settle(f.Window);

        Assert.False(f.Model.CanStop);
        Assert.Equal("keep me", f.Model.Draft);
        Assert.Equal(1, f.Session.Cancelled);
    }

    [AvaloniaFact]
    public async Task EscapeWhileIdleOrWithModifiersDoesNothing()
    {
        using var f = await Open();
        var editor = Editor(f.Window);
        Assert.True(editor.Focus());
        editor.Text = "draft";
        Press(f.Window, PhysicalKey.Escape);
        Assert.Equal("draft", f.Model.Draft);
        Assert.False(f.Model.CanStop);

        var reply = f.Start("hello");
        Press(f.Window, PhysicalKey.Escape, RawInputModifiers.Shift);
        Press(f.Window, PhysicalKey.Escape, Primary);
        Settle(f.Window);
        Assert.True(f.Model.CanStop);
        Assert.Equal(0, f.Session.Cancelled);
        f.Model.Stop();
        await reply.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [AvaloniaFact]
    public async Task HeldEscapeDoesNotStopTheNextReply()
    {
        using var f = await Open();
        var first = f.Start("one");
        f.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        Settle(f.Window);

        // A stopped chat needs a history check before sending, so the next reply is in a new chat.
        f.Model.NewChat();
        Settle(f.Window);
        var second = f.Start("two");
        f.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None); // auto-repeat, no key-up yet
        Settle(f.Window);
        Assert.True(f.Model.CanStop);
        Assert.Equal(1, f.Session.Cancelled);

        f.Window.KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Press(f.Window, PhysicalKey.Escape);
        await second.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, f.Session.Cancelled);
    }

    [AvaloniaFact]
    public async Task EscapeStopsOnlyTheSelectedChatAndNeverABackgroundOne()
    {
        using var f = await Open();
        var a = f.Start("first");
        var chatA = f.Model.Selected!;
        f.Model.NewChat();
        Settle(f.Window);
        Assert.True(Editor(f.Window).Focus());

        // Idle selected chat: the background reply keeps running.
        Press(f.Window, PhysicalKey.Escape);
        Settle(f.Window);
        Assert.False(a.IsCompleted);
        Assert.Equal(0, f.Session.Cancelled);

        var b = f.Start("second");
        var chatB = f.Model.Selected!;
        Assert.NotEqual(chatA.Id, chatB.Id);
        f.Model.Selected = chatA;
        Settle(f.Window);
        Assert.True(Editor(f.Window).Focus());

        Press(f.Window, PhysicalKey.Escape);
        await a.WaitAsync(TimeSpan.FromSeconds(5));
        Settle(f.Window);
        Assert.False(b.IsCompleted);
        Assert.Equal([chatA.Id], f.Session.CancelledIds);

        f.Model.Selected = chatB;
        Settle(f.Window);
        Press(f.Window, PhysicalKey.Escape);
        await b.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([chatA.Id, chatB.Id], f.Session.CancelledIds);
    }

    [AvaloniaFact]
    public async Task ExistingEscapeLayersAreDismissedBeforeStopping()
    {
        using var f = await Open();
        var reply = f.Start("hello");
        Assert.True(Editor(f.Window).Focus());

        Press(f.Window, PhysicalKey.F1);
        var help = f.Window.FindControl<Panel>("HelpOverlay")!;
        Assert.True(help.IsVisible);
        Press(f.Window, PhysicalKey.Escape);
        Assert.False(help.IsVisible);
        Assert.True(f.Model.CanStop);

        Press(f.Window, PhysicalKey.F, Primary);
        var find = f.Window.FindControl<Border>("FindBar")!;
        Assert.True(find.IsVisible);
        Press(f.Window, PhysicalKey.Escape);
        Assert.False(find.IsVisible);
        Assert.True(f.Model.CanStop);

        Press(f.Window, PhysicalKey.Comma, Primary);
        var settings = f.Window.FindControl<Grid>("SettingsRoot")!;
        Assert.True(settings.IsVisible);
        Press(f.Window, PhysicalKey.Escape);
        Assert.False(settings.IsVisible);
        Settle(f.Window);
        Assert.True(f.Model.CanStop);
        Assert.Equal(0, f.Session.Cancelled);

        Assert.True(Editor(f.Window).Focus());
        Press(f.Window, PhysicalKey.Escape);
        await reply.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, f.Session.Cancelled);
    }

    private static TextBox Editor(MainWindow window) =>
        Assert.IsAssignableFrom<TextBox>(window.FindControl<ChatEditor>("Composer")!.Child);

    private static void Press(MainWindow window, PhysicalKey key, RawInputModifiers mods = RawInputModifiers.None)
    {
        window.KeyPressQwerty(key, mods);
        window.KeyReleaseQwerty(key, mods);
        Settle(window);
    }

    private static void Settle(MainWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static async Task<Fixture> Open()
    {
        var session = new Session();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "test", default);
        var window = new MainWindow { DataContext = model };
        window.Show();
        Settle(window);
        return new Fixture(session, model, window);
    }

    private sealed class Fixture(Session session, WorkspaceViewModel model, MainWindow window) : IDisposable
    {
        private readonly List<Task> replies = [];
        public Session Session => session;
        public WorkspaceViewModel Model => model;
        public MainWindow Window => window;

        public Task Start(string text)
        {
            model.Draft = text;
            var send = model.Send();
            replies.Add(send);
            Assert.True(model.CanStop);
            Settle(window);
            return send;
        }

        public void Dispose()
        {
            session.CompleteAll();
            try { Task.WhenAll(replies).Wait(TimeSpan.FromSeconds(3)); } catch (AggregateException) { }
            window.Close();
        }
    }

    // Each chat's reply streams until it is completed or its token is cancelled.
    private sealed class Session : IAgentSession, ITurnSession
    {
        private readonly List<Channel<Wire.StreamProcessResponse>> streams = [];
        public List<string> CancelledIds { get; } = [];
        public int Cancelled => CancelledIds.Count;
        public string? PinnedConversation => null;
        public void CompleteAll() { foreach (var s in streams) s.Writer.TryComplete(); }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield break;
        }

        public async IAsyncEnumerable<Wire.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            var stream = Channel.CreateUnbounded<Wire.StreamProcessResponse>();
            streams.Add(stream);
            using var registration = token.Register(() => CancelledIds.Add(id));
            await foreach (var message in stream.Reader.ReadAllAsync(token)) yield return message;
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) =>
            throw new NotSupportedException();
        public void Dispose() { }
    }
}
