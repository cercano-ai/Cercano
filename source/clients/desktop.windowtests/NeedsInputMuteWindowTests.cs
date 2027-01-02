using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Path = Avalonia.Controls.Shapes.Path;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.WindowTests;

/// <summary>The bell in a Needs input row, which hides that chat's notifications until it runs again.</summary>
public sealed partial class NeedsInputWindowTests
{
    private const string MuteLabel = "Mute until this chat starts again";

    [AvaloniaFact]
    public async Task MuteIsTheFirstActionOfAWaitingRowAndMatchesItsNeighbors()
    {
        var chat = Chat("p", "Paused chat", "/work/lunie", paused: true);
        chat.SessionProfile = "autonomous";
        await WithWindow([Chat(Mine, "Mine", "/work/cercano"), chat], f =>
        {
            f.Window.MouseMove(Center(f.Row("p"), f.Window));
            f.Settle();
            var row = f.Row("p");
            var (mute, pin, archive) = (Part<Button>(row, "chat-mute"), Part<Button>(row, "pin"), Part<Button>(row, "chat-archive"));
            Assert.True(mute.IsEffectivelyVisible);
            Assert.Equal(MuteLabel, ToolTip.GetTip(mute));
            Assert.Equal(MuteLabel, AutomationProperties.GetName(mute));
            var mode = row.GetVisualDescendants().OfType<SidebarModeIcon>().Single();
            double[] lefts = [Center(mode, f.Window).X, Center(mute, f.Window).X, Center(pin, f.Window).X, Center(archive, f.Window).X];
            Assert.Equal(lefts.Order(), lefts);
            Assert.Equal(pin.Bounds.Size, mute.Bounds.Size);

            foreach (var name in Palette.Names)
            {
                Palette.Apply(f.Window, name);
                f.Settle();
                var (bell, neighbor) = (Icon(mute), Icon(pin));
                Assert.Equal(f.Window.Resources["Pin"], bell.Stroke);
                Assert.Equal((neighbor.Width, neighbor.Height, neighbor.StrokeThickness), (bell.Width, bell.Height, bell.StrokeThickness));
            }
            if (Environment.GetEnvironmentVariable("CERCANO_MUTE_CAPTURE") is { Length: > 0 } path)
            {
                Palette.Apply(f.Window, Palette.Names[0]);
                f.Settle();
                using var frame = f.Window.CaptureRenderedFrame()!;
                using var file = File.Create(path);
                frame.Save(file);
            }

            // Only a waiting chat has something to mute.
            var normal = f.Rows(f.List).First(r => Id(r) == Mine);
            Assert.False(Part<Button>(normal, "chat-mute").IsVisible);

            // Keyboard focus reveals the strip, as for the other actions.
            f.Window.MouseMove(new Point(f.Window.Bounds.Width - 2, 14));
            f.Settle();
            var strip = (Grid)mute.Parent!;
            Assert.Equal(0, strip.Opacity);
            Assert.True(mute.Focus(NavigationMethod.Tab));
            f.Settle();
            Assert.Equal(1, strip.Opacity);
            Assert.True(mute.Bounds.Width > 0);
            return Task.CompletedTask;

            static Path Icon(Button button) => button.GetVisualDescendants().OfType<Path>().Single(p => p.IsEffectivelyVisible);
        });
    }

    [AvaloniaFact]
    public async Task ClickingMuteStopsThatChatsNotificationsWithoutOpeningOrAnsweringIt()
    {
        Wire.Conversation[] listed =
        [
            Chat(Mine, "Mine", "/work/cercano"),
            Chat("a", "Traffic lab", "/work/lunie", paused: true),
            Chat("b", "Browser previews", "/work/lunie", paused: true),
        ];
        await WithWindow(listed, async f =>
        {
            await f.Ask("1", "prose");
            Assert.Equal(["a", "b", Mine], f.Waiting());
            Background(f);
            Assert.True(f.Window.InputPulseRunning);

            ClickMute(f, "a");
            Assert.Equal(["b", Mine], f.Waiting());
            Assert.Equal("2", f.Window.FindControl<TextBlock>("NeedsInputCount")!.Text);
            Assert.Equal(Mine, f.Model.Selected?.Id);
            Assert.True(f.Window.InputPulseRunning);

            ClickMute(f, Mine);
            ClickMute(f, "b");
            Assert.Empty(f.Waiting());
            Assert.False(f.Section.IsVisible);
            Assert.False(f.Window.InputPulseRunning);
            Assert.DoesNotContain("input-pending", f.Window.FindControl<Control>("AppHeader")!.Classes);
            Assert.Equal(["1"], f.Session.InputQuestions().RequestIds); // the request itself is untouched

            // Ordinary rules apply again: a plain row, hidden by search like any other.
            Assert.Contains(Mine, f.Listed());
            Assert.All(f.Rows(f.List), r => Assert.Null(Part<Border>(r, "input-pulse-layer").Background));
            f.Model.Query = "traffic";
            f.Settle();
            Assert.Equal(["a"], f.Listed());
            f.Model.Query = "";

            // Opening a muted chat, returning to the window and reading the list again change nothing.
            f.Model.Selected = f.Model.Chats.Single(c => c.Id == "a");
            await f.Model.HistoryLoaded;
            await f.Model.RefreshMetadataAsync();
            f.Settle();
            Assert.Empty(f.Waiting());

            // "b" was answered elsewhere and paused again; "a" never ran.
            listed[2].AutonomyPaused = false;
            await f.Model.RefreshMetadataAsync();
            listed[2].AutonomyPaused = true;
            await f.Model.RefreshMetadataAsync();
            f.Settle();
            Assert.Equal(["b"], f.Waiting());
            Assert.True(f.Window.InputPulseRunning);
        });
    }

    [AvaloniaTheory]
    [InlineData("prose")]
    [InlineData("permission")]
    public async Task AnsweringAMutedRequestLetsTheNextOneNotify(string kind)
    {
        await WithWindow([Chat(Mine, "Mine", "/work/cercano")], async f =>
        {
            await f.Ask("1", kind);
            ClickMute(f, Mine);
            // Another request in a chat that is still blocked stays quiet.
            await f.Changes.WriteAsync(new() { ConversationId = Mine,
                Opened = { new Wire.InputRequest { Id = "2", Kind = kind, Question = "And this?" } } });
            for (var i = 0; i < 100 && f.Session.InputQuestions().RequestIds.Length != 2; i++) await Task.Delay(20);
            Assert.Equal(2, f.Session.InputQuestions().RequestIds.Length);
            await Task.Delay(50);
            f.Settle();
            Assert.Empty(f.Waiting());

            await f.Close("1"); // answered: the chat continues and the other request is announced
            Assert.Equal([Mine], f.Waiting());
            await f.Close("2");
            Assert.Empty(f.Waiting());
            await f.Ask("3", kind);
            Assert.Equal([Mine], f.Waiting());
        });
    }

    private const string UnmuteLabel = "Unmute this chat";

    [AvaloniaFact]
    public async Task AMutedRowOffersUnmuteInTheMuteSlotAndClickingItRestoresTheAlert()
    {
        var chat = Chat("a", "Traffic lab", "/work/lunie", paused: true);
        chat.SessionProfile = "autonomous";
        await WithWindow([Chat(Mine, "Mine", "/work/cercano"), chat, Chat("c", "Calm", "/work/lunie")], async f =>
        {
            f.Model.Query = "traffic"; // search rows carry the action too
            f.Settle();
            ClickMute(f, "a");
            Assert.Empty(f.Waiting());
            var row = ListedRow(f, "a");
            f.Window.MouseMove(Center(row, f.Window));
            f.Settle();
            var (unmute, pin, archive) = (Part<Button>(row, "chat-unmute"), Part<Button>(row, "pin"), Part<Button>(row, "chat-archive"));
            Assert.False(Part<Button>(row, "chat-mute").IsVisible);
            Assert.True(unmute.IsEffectivelyVisible);
            Assert.Equal(UnmuteLabel, ToolTip.GetTip(unmute));
            Assert.Equal(UnmuteLabel, AutomationProperties.GetName(unmute));
            var mode = row.GetVisualDescendants().OfType<SidebarModeIcon>().Single();
            double[] lefts = [Center(mode, f.Window).X, Center(unmute, f.Window).X, Center(pin, f.Window).X, Center(archive, f.Window).X];
            Assert.Equal(lefts.Order(), lefts);
            Assert.Equal(pin.Bounds.Size, unmute.Bounds.Size);
            foreach (var name in Palette.Names)
            {
                Palette.Apply(f.Window, name);
                f.Settle();
                Assert.Equal(f.Window.Resources["Pin"], unmute.GetVisualDescendants().OfType<Path>().Single().Stroke);
            }

            // Rows that are not muted have no Unmute.
            f.Model.Query = "";
            f.Settle();
            Assert.All(f.Rows(f.List).Where(r => Id(r) != "a"), r => Assert.False(Part<Button>(r, "chat-unmute").IsVisible));

            f.Model.Query = "traffic";
            f.Settle();
            f.Window.MouseMove(Center(ListedRow(f, "a"), f.Window));
            f.Settle();
            var point = Center(Part<Button>(ListedRow(f, "a"), "chat-unmute"), f.Window);
            f.Window.MouseMove(point);
            f.Window.MouseDown(point, MouseButton.Left);
            f.Window.MouseUp(point, MouseButton.Left);
            f.Settle();
            Assert.Equal(["a"], f.Waiting());
            Assert.Equal(Mine, f.Model.Selected?.Id);
            Assert.True(Part<Button>(f.Row("a"), "chat-mute").IsVisible);
            Assert.False(Part<Button>(f.Row("a"), "chat-unmute").IsVisible);
            await Task.CompletedTask;
        });

        static Border ListedRow(Fixture f, string id) => f.Rows(f.List).Single(r => Id(r) == id);
    }

    private static Point Center(Control control, Window window) =>
        control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;

    private static void ClickMute(Fixture f, string id)
    {
        f.Window.MouseMove(Center(f.Row(id), f.Window));
        f.Settle();
        var point = Center(Part<Button>(f.Row(id), "chat-mute"), f.Window);
        f.Window.MouseMove(point);
        f.Window.MouseDown(point, MouseButton.Left);
        f.Window.MouseUp(point, MouseButton.Left);
        f.Settle();
    }

    // The title bar pulses only for a window in the background.
    private static void Background(Fixture f)
    {
        var deactivated = (Action?)typeof(Avalonia.Platform.IWindowBaseImpl).GetProperty("Deactivated")!.GetValue(f.Window.PlatformImpl);
        deactivated!();
        f.Settle();
    }
}
