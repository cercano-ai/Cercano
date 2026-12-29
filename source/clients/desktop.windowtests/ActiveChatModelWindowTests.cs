using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Google.Protobuf;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// The chat-model chip stays in place while its chat works, and its picker never
// blocks that chat's approvals or Stop.
public class ActiveChatModelWindowTests
{
    [AvaloniaFact]
    public async Task WorkingChatKeepsChipAndPickerLeavesApprovalAndStopUsable()
    {
        using var agent = new Working();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(agent, "fixture", default);
        await vm.HistoryLoaded;
        var window = new MainWindow { Width = 1200, Height = 800, DataContext = vm };
        window.Show();
        Task? running = null;
        try
        {
            var chip = window.FindControl<Button>("ChatModelButton")!;
            var popover = window.FindControl<Popup>("ModelPopover")!;
            vm.Draft = "work";
            running = vm.Submit();
            await Until(() => vm.CurrentPrompt != null);
            Assert.True(vm.CanStop);
            window.UpdateLayout();
            Assert.True(chip.IsEffectivelyVisible && chip.IsEffectivelyEnabled);

            // Apply a choice while the reply runs.
            Click(window, chip);
            await Until(() => popover.IsOpen && Choices(window).Count == 2);
            Assert.True(chip.IsEffectivelyVisible);
            Click(window, Choices(window)[1]);
            await Until(() => agent.Writes == 1 && !popover.IsOpen && vm.CanPickSessionModel);
            Assert.Contains("next message", vm.Status);
            Assert.True(vm.CanStop);
            Assert.False(agent.Token.IsCancellationRequested);

            // With the picker open, the approval and Stop still take real clicks.
            Click(window, chip);
            await Until(() => popover.IsOpen && Choices(window).Count == 2);
            Click(window, Button(window, "Approve plan"));
            await Until(() => agent.Decisions.Count == 1);
            Assert.True(agent.Decisions[0]);
            Click(window, chip);
            await Until(() => popover.IsOpen && Choices(window).Count == 2);
            Click(window, Button(window, "Stop"));
            await Until(() => running.IsCompleted && !popover.IsOpen);
            Assert.True(agent.Token.IsCancellationRequested);
            Assert.Equal(1, agent.Writes); // The abandoned picker changed nothing.
        }
        finally
        {
            vm.Stop();
            window.Close();
            if (running != null) await running;
        }
    }

    private static List<Button> Choices(MainWindow window)
    {
        window.UpdateLayout();
        return window.FindControl<Border>("ModelPopoverCard")!.GetVisualDescendants().OfType<Button>()
            .Where(b => b.Classes.Contains("model-choice") && b.IsEffectivelyVisible).ToList();
    }

    private static Button Button(Window window, string content)
    {
        window.UpdateLayout();
        return window.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == content && b.IsEffectivelyVisible);
    }

    private static void Click(Window window, Button button)
    {
        window.UpdateLayout();
        var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 150 && !done(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(done());
    }

    private sealed class Working : IAgentSession, ITurnSession, IPromptSession, ISessionModelSession
    {
        public string? PinnedConversation => "mine";
        public int Writes { get; private set; }
        public List<bool> Decisions { get; } = [];
        public CancellationToken Token { get; private set; }

        public Task<SessionModelOffer> ReadSessionModelAsync(string id, string workDir, CancellationToken token) =>
            Task.FromResult(new SessionModelOffer(new(new("profile", "model"), null, [new SessionModelTier("economy", "small")]), true,
                (_, _) =>
                {
                    Writes++;
                    return Task.FromResult(new SessionModelStatus(new("profile", "small"), new("profile", "small"), null));
                }));

        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            Token = token;
            yield return new() { ToolUseStart = new() { ToolUseId = "tool", ToolName = "request_plan_approval" } };
            yield return new() { PermissionRequired = new()
            {
                ToolName = "request_plan_approval", ToolUseId = "tool", InputRequestId = "prompt",
                ArgsJson = """{"summary":"Stage it.","effort":"e","spec_path":"spec.md","plan_path":"plan.md"}""",
                SupportsExactDecision = true, DecisionProof = ByteString.CopyFrom(new byte[32])
            }};
            await Task.Delay(Timeout.Infinite, token);
        }

        public Task<bool> DecideAsync(string chat, string tool, string prompt, bool allow, ByteString proof, CancellationToken token)
        {
            Decisions.Add(allow);
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("mine", "Mine", "", "")]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => AsyncEnumerable.Empty<HistoryPage>();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
