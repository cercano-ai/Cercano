using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Cercano.Desktop.TestFixtures;
using Cercano.Desktop.Tests;
using Grpc.Core;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.WindowTests;

// Exact sub-agent detail leaves the window and memory when the real pinned session loses its chat.
// The host is an isolated loopback agent; no live user data.
public sealed class ChildDetailRevocationWindowTests
{
    private const string Canary = "hunter2canary";
    private static readonly Wire.GetToolCallResponse Settled = new()
    { Found = true, ToolName = "Bash", ArgsJson = """{"cmd":["mysql","-phunter2canary"]}""", Result = "rows for hunter2canary" };

    [AvaloniaTheory]
    [InlineData("control-lost")]
    [InlineData("closing")]
    public Task OpenAndCollapsedDetailIsClearedWhenOwnershipEnds(string path) => RunAsync(async f =>
    {
        f.Host.ToolCall = (_, _) => Task.FromResult((StatusCode.OK, (Wire.GetToolCallResponse?)Settled));
        await f.ToggleAsync(0);
        await f.UntilAsync(() => f.Row("c1").HasDetail);
        await f.ToggleAsync(1);
        await f.UntilAsync(() => f.Row("c2").HasDetail);
        await f.ToggleAsync(1); // collapsed, still cached
        Assert.Contains(Canary, Accessible(f.Window));

        if (path == "control-lost") f.Host.Revoke.SetResult();
        else f.Session.Dispose();
        await f.UntilAsync(() => !f.Row("c1").HasDetail);

        foreach (var id in new[] { "c1", "c2" }) AssertCleared(f.Row(id));
        Assert.DoesNotContain(Canary, Accessible(f.Window));
        Assert.All(f.Toggles("Toggle tool detail"), toggle => Assert.False(toggle.IsChecked));
        var reads = f.Host.ToolCallReads.Count;
        await f.ToggleAsync(0);
        AssertCleared(f.Row("c1"));
        Assert.Equal(reads, f.Host.ToolCallReads.Count);
    });

    [AvaloniaFact]
    public Task DetailArrivingAfterControlIsLostIsNeitherShownNorKept() => RunAsync(async f =>
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Host.ToolCall = async (_, token) =>
        {
            await gate.Task.WaitAsync(token);
            return (StatusCode.OK, Settled);
        };
        await f.ToggleAsync(0);
        await f.UntilAsync(() => f.Host.ToolCallReads.Count == 1);
        Assert.True(f.Row("c1").Expanded);
        f.Host.Revoke.SetResult();
        await f.UntilAsync(() => !f.Row("c1").Expanded); // closed before the reply arrives
        gate.SetResult();
        for (var i = 0; i < 10; i++) { await Task.Delay(20, f.Token); f.Settle(); }
        AssertCleared(f.Row("c1"));
        Assert.DoesNotContain(Canary, Accessible(f.Window));
    });

    // The host can refuse a read before the client learns that it lost the chat.
    [AvaloniaFact]
    public Task RefusedRereadClearsTheEarlierPartialDetail() => RunAsync(async f =>
    {
        f.Host.ToolCall = (_, _) => Task.FromResult((StatusCode.OK, (Wire.GetToolCallResponse?)new Wire.GetToolCallResponse
        { Found = true, ToolName = "Bash", ArgsJson = Settled.ArgsJson }));
        await f.ToggleAsync(0);
        await f.UntilAsync(() => f.Row("c1").HasDetail);
        Assert.Contains(Canary, Accessible(f.Window));
        f.Host.ToolCall = (_, _) => Task.FromResult((StatusCode.PermissionDenied, (Wire.GetToolCallResponse?)null));
        var row = f.Row("c1");
        row.ToggleDetail!(row, true);
        await f.UntilAsync(() => !row.HasDetail);
        AssertCleared(row);
        Assert.DoesNotContain(Canary, Accessible(f.Window));
    });

    private static void AssertCleared(TranscriptRow row)
    {
        Assert.False(row.HasDetail);
        Assert.False(row.Expanded);
        Assert.Null(row.DetailArgs);
        Assert.Null(row.DetailResult);
        Assert.Equal("Bash", row.Text);
    }

    private sealed record Fixture(LoopbackAgent Host, AgentSession Session, WorkspaceViewModel Model, MainWindow Window, CancellationToken Token)
    {
        internal TranscriptRow Row(string call)
        {
            var rows = Model.TaskTabs.Single().Rows;
            return Enumerable.Range(0, rows.Count).Select(i => rows[i]).Single(r => r.ToolUseId == call);
        }

        internal ToggleButton[] Toggles(string name)
        {
            var history = Window.FindControl<HistoryView>("TaskHistory")!;
            return history.GetVisualDescendants().OfType<ToggleButton>()
                .Where(t => t.IsEffectivelyVisible && AutomationProperties.GetName(t) == name)
                .OrderBy(t => t.TranslatePoint(default, history)!.Value.Y).ToArray();
        }

        internal async Task ToggleAsync(int index)
        {
            Click(Toggles("Toggle tool detail")[index]);
            await Task.Delay(20, Token);
            Settle();
        }

        internal void Click(Control button)
        {
            var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), Window)!.Value;
            Window.MouseMove(point);
            Window.MouseDown(point, MouseButton.Left);
            Window.MouseUp(point, MouseButton.Left);
            Settle();
        }

        internal void Settle()
        {
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
        }

        internal async Task UntilAsync(Func<bool> condition)
        {
            for (var i = 0; i < 150 && !condition(); i++)
            {
                await Task.Delay(20, Token);
                Settle();
            }
            Assert.True(condition());
        }
    }

    private static async Task RunAsync(Func<Fixture, Task> test)
    {
        if (OperatingSystem.IsWindows()) return; // pinned sessions need private Unix token files
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var root = WorkspaceTestFolder.Create("desktop-child-detail-loss-").FullName;
        AgentSession? session = null;
        MainWindow? window = null;
        try
        {
            var identity = new Wire.LifecycleIdentity
            { Host = "fixture", Contract = "contract", Schema = 1, Build = "build", Store = Path.Combine(root, "store") };
            await using var host = await LoopbackAgent.StartAsync(token, credentialsDisabled: true,
                viewer: new(new() { HostInstance = identity.Host, Build = identity.Build, Contract = identity.Contract, SchemaVersion = 1 }),
                conversations: [new() { Id = "parent", Title = "Parent" }]);
            host.Tasks = new();
            var tokenFile = Path.Combine(root, "token");
            File.WriteAllText(tokenFile, new string('a', 64));
            File.SetUnixFileMode(tokenFile, UnixFileMode.UserRead);
            var pin = Path.Combine(root, "pin.json");
            File.WriteAllText(pin, JsonSerializer.Serialize(new
            { Identity = identity, Endpoint = host.Address, TokenFile = tokenFile, Conversation = "parent", Epoch = "epoch" }));
            session = await AgentSession.AttachPinnedAsync(pin, token);
            var model = new WorkspaceViewModel();
            await model.LoadAsync(session, host.Address, token);
            await model.HistoryLoaded.WaitAsync(token);
            window = new MainWindow { Width = 1200, Height = 900, DataContext = model };
            window.Show();
            var fixture = new Fixture(host, session, model, window, token);
            await fixture.UntilAsync(() => host.Tasks.Open("parent") == 1);
            Wire.TaskSubscriptionEvent Progress(long sequence, string kind, object payload) => new()
            {
                Progress = new() { TaskId = "t", ChildId = "child", Sequence = sequence, Kind = kind, PayloadJson = JsonSerializer.Serialize(payload) }
            };
            Wire.TaskSubscriptionEvent[] events =
            [
                new() { Task = new() { ParentId = "parent", TaskId = "t", ChildId = "child", Status = "running", Task = "Work" } },
                Progress(1, "tool_call", new { tool_use_id = "c1", tool_name = "Bash", args = "{}" }),
                Progress(2, "tool_result", new { tool_use_id = "c1", tool_name = "Bash", content = "ok" }),
                Progress(3, "tool_call", new { tool_use_id = "c2", tool_name = "Bash", args = "{}" }),
                Progress(4, "tool_result", new { tool_use_id = "c2", tool_name = "Bash", content = "ok" }),
                new() { SnapshotComplete = true }
            ];
            foreach (var item in events) Assert.True(host.Tasks.TryPublish("parent", item));
            await fixture.UntilAsync(() => model.TaskTabs.Length == 1 && model.TaskTabs[0].Sequence == 4);
            model.TaskTabs[0].Open();
            fixture.Settle();
            fixture.Click(Assert.Single(fixture.Toggles("Toggle tool group")));
            Assert.Equal(2, fixture.Toggles("Toggle tool detail").Length);
            await test(fixture);
        }
        finally
        {
            window?.Close();
            await deadline.CancelAsync();
            session?.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    // Everything on screen or reachable by a screen reader or tooltip.
    private static string Accessible(Control root)
    {
        var found = new List<string?>();
        void Visit(AutomationPeer peer)
        {
            found.Add(peer.GetName());
            found.Add(peer.GetHelpText());
            found.Add(peer.GetProvider<IValueProvider>()?.Value);
            foreach (var child in peer.GetChildren()) Visit(child);
        }
        Visit(ControlAutomationPeer.CreatePeerForElement(root));
        found.AddRange(root.GetVisualDescendants().OfType<Control>().Select(c => ToolTip.GetTip(c)?.ToString()));
        found.AddRange(root.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible)
            .Select(t => string.IsNullOrEmpty(t.Text) ? string.Concat(t.Inlines?.OfType<Run>().Select(r => r.Text) ?? []) : t.Text));
        return string.Join("\n", found);
    }
}
