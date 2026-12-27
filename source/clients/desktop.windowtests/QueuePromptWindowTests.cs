using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// While a reply streams, the composer keeps Stop and offers Queue: a non-empty
// draft is queued instead of sent, the send gesture does the same, and Up in an
// empty editor brings the latest queued prompt back for editing.
public sealed class QueuePromptWindowTests
{
    // Repro: during an active reply with a draft, only Stop was visible.
    [AvaloniaFact]
    public async Task ActiveReplyWithDraftShowsQueueNextToStop()
    {
        using var fixture = await Open();
        var reply = StartReply(fixture);
        try
        {
            fixture.Model.Draft = "follow up";
            fixture.Window.UpdateLayout();
            Assert.True(VisibleButton(fixture.Window, "Stop").IsEffectivelyVisible);
            var queue = VisibleButton(fixture.Window, "Queue");
            Assert.True(queue.IsEffectivelyVisible);
            Assert.True(queue.IsEnabled);
            Assert.True(queue.Bounds.Width > 0 && queue.Bounds.Height > 0);
        }
        finally { await Finish(fixture, reply); }
    }

    [AvaloniaFact]
    public async Task ClickingQueueQueuesTheDraftWithoutSending()
    {
        using var fixture = await Open();
        var reply = StartReply(fixture);
        try
        {
            fixture.Model.Draft = "follow up";
            fixture.Window.UpdateLayout();
            Click(fixture.Window, VisibleButton(fixture.Window, "Queue"));

            Assert.Equal(["follow up"], fixture.Model.QueuedPrompts);
            Assert.True(fixture.Model.HasQueuedPrompts);
            Assert.Equal("", fixture.Model.Draft);
            Assert.Equal("", EditorBox(fixture.Window).Text ?? "");
            Assert.Equal(1, fixture.Session.Sends); // only the active reply
            Assert.True(fixture.Model.CanStop);
            fixture.Window.UpdateLayout();
            Assert.True(VisibleButton(fixture.Window, "Queue").IsEffectivelyVisible);

            // Whitespace is not a prompt: with one staged, Queue must stay disabled.
            fixture.Model.Draft = "   ";
            fixture.Window.UpdateLayout();
            Assert.False(VisibleButton(fixture.Window, "Queue").IsEnabled);
        }
        finally { await Finish(fixture, reply); }
    }

    [AvaloniaFact]
    public async Task SendGestureQueuesDuringActiveReply()
    {
        using var fixture = await Open();
        var reply = StartReply(fixture);
        try
        {
            var field = EditorBox(fixture.Window);
            Assert.True(field.Focus());
            field.Text = "first";
            Assert.Equal("first", fixture.Model.Draft);
            Press(fixture.Window, PhysicalKey.Enter); // default send gesture
            field = EditorBox(fixture.Window);
            field.Text = "second";
            Press(fixture.Window, PhysicalKey.Enter);

            Assert.Equal(["first", "second"], fixture.Model.QueuedPrompts);
            Assert.True(fixture.Model.HasQueuedPrompts);
            Assert.Equal("", fixture.Model.Draft);
            Assert.DoesNotContain('\n', EditorBox(fixture.Window).Text ?? ""); // the gesture never adds a newline
            Assert.Equal(1, fixture.Session.Sends);
        }
        finally { await Finish(fixture, reply); }
    }

    [AvaloniaFact]
    public async Task UpInEmptyEditorRestoresLatestQueuedPrompt()
    {
        using var fixture = await Open();
        var reply = StartReply(fixture);
        try
        {
            var field = EditorBox(fixture.Window);
            Assert.True(field.Focus());
            field.Text = "first";
            Press(fixture.Window, PhysicalKey.Enter);
            field = EditorBox(fixture.Window);
            field.Text = "second";
            Press(fixture.Window, PhysicalKey.Enter);
            Assert.Equal(["first", "second"], fixture.Model.QueuedPrompts);

            // Up with text in the editor never touches the queue.
            field = EditorBox(fixture.Window);
            field.Text = "typing";
            Press(fixture.Window, PhysicalKey.ArrowUp);
            Assert.Equal("typing", fixture.Model.Draft);
            Assert.Equal(["first", "second"], fixture.Model.QueuedPrompts);

            // Empty editor: Up restores the latest queued prompt and unqueues it.
            field.Text = "";
            Press(fixture.Window, PhysicalKey.ArrowUp);
            field = EditorBox(fixture.Window);
            Assert.Equal("second", fixture.Model.Draft);
            Assert.Equal("second", field.Text);
            Assert.Equal(field.Text!.Length, field.SelectionStart);
            Assert.Equal(["first"], fixture.Model.QueuedPrompts);
            Assert.True(fixture.Model.HasQueuedPrompts);
            Assert.Equal(1, fixture.Session.Sends);
        }
        finally { await Finish(fixture, reply); }
    }

    private static Task StartReply(QueueWindow fixture)
    {
        fixture.Model.Draft = "hello";
        var send = fixture.Model.Send();
        Assert.True(fixture.Model.CanStop);
        Assert.Equal("", fixture.Model.Draft);
        fixture.Window.UpdateLayout();
        return send;
    }

    private static async Task Finish(QueueWindow fixture, Task reply)
    {
        if (fixture.Model.CanStop) fixture.Model.Stop();
        fixture.Session.Reply.TrySetResult();
        await reply;
    }

    private static void Press(MainWindow window, PhysicalKey key)
    {
        window.KeyPressQwerty(key, RawInputModifiers.None);
        window.KeyReleaseQwerty(key, RawInputModifiers.None);
    }

    private static TextBox EditorBox(MainWindow window) =>
        Assert.IsAssignableFrom<TextBox>(window.FindControl<ChatEditor>("Composer")!.Child);

    private static Button VisibleButton(MainWindow window, string text) =>
        Assert.Single(window.GetVisualDescendants().OfType<Button>(),
            b => Equals(b.Content, text) && b.IsEffectivelyVisible);

    private static void Click(MainWindow window, Control control)
    {
        Assert.True(control.Bounds.Width > 0 && control.Bounds.Height > 0, $"{control} must be arranged.");
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
        Assert.True(point.HasValue, $"{control} must be attached to the window.");
        window.MouseMove(point.Value);
        window.MouseDown(point.Value, MouseButton.Left);
        window.MouseUp(point.Value, MouseButton.Left);
        window.UpdateLayout();
    }

    private static async Task<QueueWindow> Open()
    {
        var session = new HeldReplySession();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "test", default);
        await model.HistoryLoaded;
        Assert.Equal("mine", model.Selected?.Id);
        var window = new MainWindow { DataContext = model };
        window.Show();
        window.UpdateLayout();
        return new QueueWindow(session, model, window);
    }

    private sealed class QueueWindow(HeldReplySession session, WorkspaceViewModel model, MainWindow window) : IDisposable
    {
        public HeldReplySession Session => session;
        public WorkspaceViewModel Model => model;
        public MainWindow Window => window;
        public void Dispose() { window.Close(); session.Dispose(); }
    }

    // Own pinned chat; each reply streams until Reply completes or is stopped.
    private sealed class HeldReplySession : IAgentSession, ITurnSession
    {
        public TaskCompletionSource Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Sends { get; private set; }
        public string? PinnedConversation => "mine";

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("mine", "Own", "", "")]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield break;
        }

        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            Sends++;
            await Reply.Task.WaitAsync(token);
            yield break;
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) =>
            throw new NotSupportedException();
        public void Dispose() { }
    }
}
