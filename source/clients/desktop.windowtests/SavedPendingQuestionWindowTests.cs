using System.Collections.Concurrent;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Cercano.Desktop.TestFixtures;
using Cercano.Desktop.Tests;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.WindowTests;

public sealed class SavedPendingQuestionWindowTests(ITestOutputHelper output)
{
    private const string A = "owner-a", B = "saved-b", QuestionId = "release-checks";
    private const string Intro = "Before running the release checks:", Outro = "Which check should run first?";
    private const string Cell = "Integration suite", Reply = "Run the integration suite first", Done = "Checks scheduled.";
    private const string Question = Intro + "\n\n| Check | Environment |\n| --- | --- |\n| " + Cell +
        " | Staging |\n\n" + Outro;
    private static readonly string[] Prose = [Intro, Outro];
    private static readonly string[] Cells = ["Check", "Environment", Cell, "Staging"];

    [AvaloniaFact]
    public async Task SavedPendingQuestionTableIsInViewportBeforeAndAfterSend()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var root = WorkspaceTestFolder.Create("desktop-saved-question-").FullName;
        AgentSession? owner = null;
        try
        {
            var identity = new Wire.LifecycleIdentity
            { Host = "fixture", Contract = "contract", Schema = 1, Build = "build", Store = Path.Combine(root, "store") };
            var aSnapshot = new Wire.InputRequestState { ConversationId = A, Snapshot = true };
            // Already pending on the host before the window opens. Every observation of B
            // gets this snapshot; neither the history read nor Send creates the question.
            var bSnapshot = new Wire.InputRequestState { ConversationId = B, Snapshot = true,
                Opened = { new Wire.InputRequest { Id = QuestionId, Kind = "prose", Question = Question } } };
            var reopened = new ConcurrentQueue<string>();
            await using var host = await LoopbackAgent.StartAsync(token, credentialsDisabled: true,
                viewer: new(new() { HostInstance = identity.Host, Contract = identity.Contract, SchemaVersion = identity.Schema }),
                conversations: [new() { Id = A, Title = "Owner A" }, new() { Id = B, Title = "Saved B" }],
                inputs: new()
                {
                    SnapshotForConversation = id => id == B ? bSnapshot : aSnapshot,
                    // Persisted turns and the live input-request registry are separate RPC surfaces.
                    HistoryForConversation = id => new() { Turns = { new Wire.PersistedTurn
                    {
                        Id = id + "-prompt", ConversationId = id, Role = "user",
                        Content = id == B ? "Plan the release checks" : "Review the build notes"
                    } } },
                    Reopen = request =>
                    {
                        reopened.Enqueue(request.Owner.Conversation);
                        return new() { Identity = identity, Ready = true, CurrentOwner = true,
                            Owner = new() { Host = identity.Host, Conversation = request.Owner.Conversation, Epoch = "resumed" } };
                    },
                    Turn = (response, _, ct) => LoopbackAgent.WriteMessageAsync(response,
                        new Wire.StreamProcessResponse { FinalResponse = new() { Output = Done } }, ct)
                });
            var tokenFile = Path.Combine(root, "token");
            File.WriteAllText(tokenFile, new string('a', 64));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tokenFile, UnixFileMode.UserRead);
            File.WriteAllText(Path.Combine(root, "current-target.json"), JsonSerializer.Serialize(new
            { Identity = identity, Endpoint = host.Address, TokenFile = tokenFile }));
            var selection = Path.Combine(root, "owner.json");
            File.WriteAllText(selection, JsonSerializer.Serialize(new
            { Identity = identity, Endpoint = host.Address, TokenFile = tokenFile, Conversation = A, Epoch = "original" }));
            var original = owner = await AgentSession.AttachPinnedAsync(selection, token);
            var adoptions = new List<string?>();
            var vm = new WorkspaceViewModel
            {
                ResumeOwner = async (id, ct) => await owner!.ReopenAsync(id, _ => Task.FromResult(false), ct),
                AdoptChat = next =>
                {
                    owner = (AgentSession)next;
                    adoptions.Add(owner.PinnedConversation);
                }
            };
            await vm.LoadAsync(original, host.Address, token);
            await vm.HistoryLoaded.WaitAsync(token);
            await Until(() => original.InputQuestions().HasSnapshot, "A did not receive its snapshot.", token);
            var window = new MainWindow { Width = 1400, Height = 1000, DataContext = vm };
            Palette.Apply(window, Palette.Names[0]);
            try
            {
                window.Show();
                Settle(window);
                Assert.Equal(A, vm.Selected?.Id);
                var saved = Assert.Single(window.GetVisualDescendants().OfType<Button>(), button =>
                    button.IsEffectivelyVisible && button.Classes.Contains("chat-open") &&
                    button.DataContext is SidebarEntry { Chat.Id: B });
                Click(window, saved);
                await vm.HistoryLoaded.WaitAsync(token);
                Settle(window);
                Assert.Equal(B, vm.Selected?.Id);
                Assert.Contains("Plan the release checks", Rows(vm).Select(row => row.Text));
                Assert.DoesNotContain("Review the build notes", Rows(vm).Select(row => row.Text));

                var field = Assert.IsAssignableFrom<TextBox>(window.FindControl<ChatEditor>("Composer")?.Child);
                Assert.True(field.Focus());
                window.KeyTextInput(Reply);
                Settle(window);
                Assert.Equal(Reply, vm.Draft);
                var access = window.FindControl<TextBlock>("ComposerAccess")!;
                Assert.True(access.IsEffectivelyVisible);
                Assert.Equal("Will resume on Send", access.Text);
                var send = Assert.Single(window.GetVisualDescendants().OfType<Button>(), button =>
                    button.IsEffectivelyVisible && button.Content is string label && label.StartsWith("Send  "));
                Assert.Same(original, owner);
                Assert.Equal(A, owner.PinnedConversation);
                Assert.Empty(adoptions);
                Assert.Empty(reopened);
                Assert.Empty(host.OwnerSendRequests);
                Assert.Contains(host.AttachRequests, request => request.ConversationId == A && request.ObserveInputRequests);
                output.WriteLine($"Before Send: observing B={host.AttachRequests.Any(request =>
                    request.ConversationId == B && request.ObserveInputRequests)}");
                var before = Probe("before Send", window, vm);

                var clicks = 0;
                send.Click += (_, _) => clicks++;
                Click(window, send);
                // Wait for the real transport's turn to complete, not for the table
                // assertion to become true (which could mask a pre-Send failure).
                await Until(() => !vm.ChangingChat && !vm.CanStop && Rows(vm).Any(row => row.Text == Done),
                    "The Send click did not complete B’s turn.", token);
                Settle(window);
                var after = Probe("after Send", window, vm);
                Assert.Equal(1, clicks);
                Assert.Equal(B, vm.Selected?.Id);
                Assert.Equal(B, owner.PinnedConversation);
                Assert.Equal(B, Assert.Single(reopened));
                Assert.Equal(B, Assert.Single(adoptions));
                Assert.Contains(host.AttachRequests, request => request.ConversationId == B && request.ObserveInputRequests);
                Assert.Contains(QuestionId, owner.InputQuestions().RequestIds);
                var request = Assert.Single(host.OwnerSendRequests);
                Assert.Equal((B, Reply), (request.ConversationId, request.Input));
                Assert.Single(Rows(vm), row => row.Kind == TranscriptKind.User && row.Text == Reply);
                AssertQuestion(after);
                // Assert the saved-state observation last so the same run exercises the
                // real click and verifies the post-Send behavior even on a regression.
                AssertQuestion(before);
            }
            finally { window.Close(); }
        }
        finally
        {
            await deadline.CancelAsync();
            owner?.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed record QuestionProbe(string Phase, int Rows, int Grids, string[] ViewportProse, string[] ViewportCells)
    {
        public override string ToString() => $"{Phase}: question rows={Rows}, realized tables={Grids}, " +
            $"viewport prose=[{string.Join(", ", ViewportProse)}], viewport cells=[{string.Join(", ", ViewportCells)}]";
    }

    private QuestionProbe Probe(string phase, MainWindow window, WorkspaceViewModel vm)
    {
        var history = window.FindControl<MainChatHistoryView>("MainHistory")!;
        var grids = history.GetVisualDescendants().OfType<Grid>().Where(grid => grid.Name == "MarkdownTable").ToArray();
        IEnumerable<string> VisibleText(Control parent) => parent.GetVisualDescendants().OfType<SelectableTextBlock>()
            .Where(block => InViewport(block, history))
            .Select(block => block.Inlines is { Count: > 0 } inlines
                ? string.Concat(inlines.OfType<Run>().Select(run => run.Text)) : block.Text ?? "");
        var probe = new QuestionProbe(phase,
            Rows(vm).Count(row => row.Id == "q:" + QuestionId || row.Text.Contains(Intro, StringComparison.Ordinal)),
            grids.Length, VisibleText(history).Where(Prose.Contains).ToArray(), grids.SelectMany(VisibleText).ToArray());
        output.WriteLine(probe.ToString());
        return probe;
    }

    private static void AssertQuestion(QuestionProbe probe)
    {
        Assert.True(probe.Rows == 1 && probe.Grids == 1 && probe.ViewportProse.SequenceEqual(Prose) &&
            probe.ViewportCells.SequenceEqual(Cells), probe.ToString());
    }

    private static async Task Until(Func<bool> done, string message, CancellationToken token)
    {
        try { while (!done()) await Task.Delay(20, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { Assert.Fail(message); }
    }

    private static bool InViewport(Control control, MainChatHistoryView history)
    {
        if (!control.IsEffectivelyVisible || control.Bounds.Width <= 0 || control.Bounds.Height <= 0) return false;
        var center = control.Bounds.Size / 2;
        var point = new Point(center.Width, center.Height);
        foreach (var ancestor in control.GetVisualAncestors())
        {
            if ((ancestor.ClipToBounds || ancestor == history) &&
                (control.TranslatePoint(point, ancestor) is not { } relative || !new Rect(ancestor.Bounds.Size).Contains(relative)))
                return false;
        }
        return true;
    }

    private static IEnumerable<TranscriptRow> Rows(WorkspaceViewModel vm) =>
        Enumerable.Range(0, vm.Transcript.Count).Select(i => vm.Transcript[i]);

    private static void Settle(MainWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static void Click(MainWindow window, Button button)
    {
        Assert.True(button.IsEffectivelyVisible && button.IsEffectivelyEnabled);
        Assert.True(button.Bounds.Width > 0 && button.Bounds.Height > 0);
        var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Settle(window);
    }
}
