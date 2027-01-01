using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Cercano.Desktop.TestFixtures;
using Cercano.Desktop.Tests;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.WindowTests;

// A retained background parent with a running sub-agent ends its sidebar activity when its
// real AgentSession loses control (PermissionDenied on the terminal attachment) or closes
// (Dispose). Each owner runs over its own isolated loopback host; no live user data.
public sealed class SidebarSubagentSessionLossWindowTests
{
    private const string A = "parent-a", B = "owner-b", Saved = "saved-c";

    [AvaloniaTheory]
    [InlineData("control-lost")]
    [InlineData("closing")]
    public async Task BackgroundParentActivityEndsWithItsSession(string path)
    {
        if (OperatingSystem.IsWindows()) return; // pinned sessions need private Unix token files
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var root = WorkspaceTestFolder.Create("desktop-sidebar-session-loss-").FullName;
        AgentSession? a = null, b = null;
        MainWindow? window = null;
        try
        {
            var identity = new Wire.LifecycleIdentity
            { Host = "fixture", Contract = "contract", Schema = 1, Build = "build", Store = Path.Combine(root, "store") };
            Wire.Conversation[] chats = [new() { Id = A, Title = "Parent A" }, new() { Id = B, Title = "Owner B" },
                new() { Id = Saved, Title = "Saved C" }];
            LoopbackAgent.ViewerScript Viewer() =>
                new(new() { HostInstance = identity.Host, Build = identity.Build, Contract = identity.Contract, SchemaVersion = 1 });
            await using var hostA = await LoopbackAgent.StartAsync(token, credentialsDisabled: true, viewer: Viewer(), conversations: chats);
            await using var hostB = await LoopbackAgent.StartAsync(token, credentialsDisabled: true, viewer: Viewer(), conversations: chats);
            hostA.Tasks = new();
            hostB.Tasks = new();
            var tokenFile = Path.Combine(root, "token");
            File.WriteAllText(tokenFile, new string('a', 64));
            File.SetUnixFileMode(tokenFile, UnixFileMode.UserRead);
            string Selection(LoopbackAgent host, string chat)
            {
                var file = Path.Combine(root, chat + ".json");
                File.WriteAllText(file, JsonSerializer.Serialize(new
                { Identity = identity, Endpoint = host.Address, TokenFile = tokenFile, Conversation = chat, Epoch = chat + "-epoch" }));
                return file;
            }
            a = await AgentSession.AttachPinnedAsync(Selection(hostA, A), token);
            var adopted = new List<string?>();
            var model = new WorkspaceViewModel
            {
                ResumeOwner = async (id, ct) =>
                {
                    Assert.Equal(B, id);
                    return b = await AgentSession.AttachPinnedAsync(Selection(hostB, B), ct);
                },
                AdoptChat = next => adopted.Add(((ITurnSession)next).PinnedConversation)
            };
            await model.LoadAsync(a, hostA.Address, token);
            await model.HistoryLoaded.WaitAsync(token);
            window = new MainWindow { Width = 1200, Height = 800, DataContext = model };
            window.Show();
            Settle(window);
            Assert.Equal(A, model.Selected?.Id);

            // A's foreground feed verifies a running sub-agent on the idle parent.
            await Until(window, () => hostA.Tasks.Open(A) == 1, token);
            await PublishAsync(window, hostA, A, Running(A, "ta"), new() { SnapshotComplete = true });
            await Until(window, () => model.IsChatWorking(A), token);
            AssertWorking(window, A, true);
            AssertWorking(window, B, false);

            // Switch away: A keeps a bounded background subscription of its own.
            model.Selected = model.Chats.Single(c => c.Id == B);
            await model.HistoryLoaded.WaitAsync(token);
            await Until(window, () => hostA.Tasks.Opened(A) == 2 && hostA.Tasks.Open(A) == 1 &&
                model.BackgroundActivityCount == 1, token);
            AssertWorking(window, A, true);

            // Resume B on its own transport: A becomes a retained background owner.
            Assert.True(model.CanResumeChat);
            await model.ResumeChat();
            Assert.NotNull(b);
            Assert.Equal([B], adopted);
            Assert.Same(a, Assert.Single(model.RetainedSessions));
            await Until(window, () => hostB.Tasks.Open(B) == 1 && model.BackgroundActivityCount == 1, token);
            Assert.Equal(1, hostA.Tasks.Open(A)); // re-owning B did not disturb A's watch
            await PublishAsync(window, hostA, A, Running(A, "ta"), new() { SnapshotComplete = true });
            await PublishAsync(window, hostB, B, Running(B, "tb"), new() { SnapshotComplete = true });
            await Until(window, () => model.IsChatWorking(B), token);
            AssertWorking(window, A, true);
            AssertWorking(window, B, true);
            AssertWorking(window, Saved, false);

            if (path == "control-lost")
            {
                hostA.Revoke.SetResult(); // the attachment ends PermissionDenied
                await a.ControlLost.WaitAsync(token);
                Assert.False(b.ControlLost.IsCompleted);
            }
            else
            {
                a.Dispose();
                Assert.True(a.Closing.IsCancellationRequested);
                Assert.False(a.ControlLost.IsCompleted);
            }

            // Watcher cleanup: the background subscription is released and the entry is gone.
            await Until(window, () => hostA.Tasks.Open(A) == 0 && model.BackgroundActivityCount == 0 &&
                !model.IsChatWorking(A), token);
            if (path == "control-lost") Assert.Empty(model.RetainedSessions); // revoked owner forgotten
            AssertWorking(window, A, false);
            Assert.Equal(2, hostA.Tasks.Opened(A)); // no resubscription after the loss
            // A late running update has no subscriber, so it cannot revive the stale indicator.
            Assert.False(hostA.Tasks.TryPublish(A, Running(A, "late")));
            for (var i = 0; i < 5; i++) { await Task.Delay(20, token); AssertWorking(window, A, false); }

            // Other chats are unaffected: B keeps its live owner, feed, and animation.
            Assert.Equal(B, model.Selected?.Id);
            Assert.Equal((1, 1), (hostB.Tasks.Opened(B), hostB.Tasks.Open(B)));
            Assert.False(b.Closing.IsCancellationRequested);
            AssertWorking(window, B, true);
            AssertWorking(window, Saved, false);
            await PublishAsync(window, hostB, B, Running(B, "tb", "completed"));
            await Until(window, () => !model.IsChatWorking(B), token);
            AssertWorking(window, B, false);
            AssertWorking(window, A, false);
        }
        finally
        {
            window?.Close();
            await deadline.CancelAsync();
            b?.Dispose();
            a?.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    private static Wire.TaskSubscriptionEvent Running(string parent, string id, string status = "running") => new()
    {
        Task = new() { ParentId = parent, TaskId = id, ChildId = "child-" + id, Status = status, Task = "work " + id }
    };

    // Waits until the loopback host has written each event to the client's open subscription.
    private static async Task PublishAsync(MainWindow window, LoopbackAgent host, string parent,
        params Wire.TaskSubscriptionEvent[] items)
    {
        var target = host.Tasks!.Delivered(parent) + items.Length;
        foreach (var item in items) Assert.True(host.Tasks.TryPublish(parent, item));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Until(window, () => host.Tasks.Delivered(parent) == target, timeout.Token);
        for (var i = 0; i < 3; i++) { await Task.Delay(20, timeout.Token); Settle(window); }
    }

    private static Border Row(MainWindow window, string id) => Assert.Single(window.GetVisualDescendants().OfType<Border>(),
        b => b.IsEffectivelyVisible && b.Classes.Contains("chat-row") && b.DataContext is SidebarEntry e && e.Chat?.Id == id);

    private static void AssertWorking(MainWindow window, string id, bool working)
    {
        Settle(window);
        var row = Row(window, id);
        var glyph = Assert.Single(row.GetVisualDescendants().OfType<SidebarWorkingGlyph>());
        Assert.Equal(working, glyph.IsEffectivelyVisible);
        Assert.Equal(working, glyph.TickerRunning);
        if (!working) Assert.Null(glyph.LastFrame);
        var button = Assert.Single(row.GetVisualDescendants().OfType<Button>(), b => b.Name == "ChatOpen");
        Assert.Equal(working ? "Working" : "", AutomationProperties.GetItemStatus(button) ?? "");
    }

    private static async Task Until(MainWindow window, Func<bool> condition, CancellationToken token)
    {
        for (var attempt = 0; attempt < 200 && !condition(); attempt++)
        {
            Settle(window);
            await Task.Delay(20, token);
        }
        Settle(window);
        Assert.True(condition());
    }

    private static void Settle(MainWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }
}
