using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// The real window and session against two successive chat-bound agent processes over one saved store. The first is
// killed while a plan running in its own chat waits for approval. Needs the Go toolchain; the hosts are
// serveDesktopRestartHost in source/server/cmd/cercano.
public sealed class NewChatRestartWindowTests(ITestOutputHelper output)
{
    [AvaloniaFact]
    public async Task AKilledAgentLeavesNoApprovalAndBothChatsResumeOnlyOnSend()
    {
        if (!OperatingSystem.IsMacOS()) return; // only there can the agent prove that the killed host is gone
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        var token = deadline.Token;
        // Short: the agent limits the length of its resource folder.
        var root = Directory.CreateDirectory($"/tmp/cnr-{Guid.NewGuid().ToString("N")[..8]}").FullName;
        File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var binary = await BuildAsync(root, token);
            string child, first, project;
            await using (var host = await Host.StartAsync(binary, root, "original", token))
            {
                (first, project) = (host.Id, host.Values["project"]);
                using var desktop = await Desktop.OpenAsync(host, token);
                child = await StartRunAsync(desktop, project, token);
                var stale = desktop.Model.CurrentPrompt!;
                Assert.True(desktop.Model.NeedsInput(child));

                await host.KillAsync(token);
                await desktop.Until(() => !desktop.Model.NeedsInput(child), "attention cleared after the agent died", token);
                Report("window of the killed agent", desktop, child);
                await stale.AllowOnce(); // a click that was already under way
                Assert.Null(desktop.Model.CurrentPrompt);
                Assert.False(desktop.Model.HasPendingInput);
            }
            var worktree = project + "-big-change";
            void NothingRan()
            {
                Assert.False(File.Exists(Path.Combine(worktree, "done.txt")));
                Assert.False(File.Exists(Path.Combine(project, "done.txt")));
            }
            NothingRan();

            await using (var host = await Host.StartAsync(binary, root, "fresh", token))
            {
                string[] Calls() => File.Exists(Path.Combine(root, "calls-" + host.Id))
                    ? File.ReadAllLines(Path.Combine(root, "calls-" + host.Id)) : [];
                Assert.NotEqual(first, host.Id);
                using var desktop = await Desktop.OpenAsync(host, token);
                var vm = desktop.Model;
                Assert.Contains(vm.Chats, c => c.Id == child);
                Assert.Contains(vm.Chats, c => c.Id == "original");
                Assert.Equal(ChatMode.Autonomous, vm.ChatModeOf(child)); // the unfinished run is still marked

                // Reading the run's chat neither asks for the lost approval nor takes the chat over.
                await desktop.OpenChatAsync(child, token);
                await Task.Delay(500, token);
                desktop.Settle();
                Report("run after restart", desktop, child);
                Assert.Equal(1, desktop.Shown("Reading the plan."));
                AssertNoApproval(desktop, child);
                Assert.Equal("Will resume on Send", desktop.Access);
                Assert.Empty(desktop.Resumed);
                Assert.Empty(Calls());
                NothingRan();

                // The chat that approved the plan works again, and answering there does not touch the run.
                await desktop.OpenChatAsync("original", token);
                desktop.Settle();
                Report("original after restart", desktop, child);
                Assert.Equal(1, desktop.Shown("Shall I start?"));
                AssertNoApproval(desktop, child);
                Assert.Equal("Will resume on Send", desktop.Access);
                await desktop.SendAsync("Are you there?", token);
                await desktop.Until(() => desktop.Shown("Answer in the original chat.") == 1, "original chat answered", token);
                Report("original after Send", desktop, child);
                Assert.Equal(["original"], desktop.Resumed);
                Assert.Null(desktop.Access);
                AssertNoApproval(desktop, child);
                Assert.Equal("original: \"Are you there?\"", Assert.Single(Calls()));
                NothingRan();

                // The run continues only with a new message, and its lost step is not repeated.
                await desktop.OpenChatAsync(child, token);
                desktop.Settle();
                Assert.Equal("Will resume on Send", desktop.Access);
                await desktop.SendAsync("Carry on", token);
                // The scripted model does no work, so the agent pauses the resumed run after three turns.
                await desktop.Until(() => desktop.Shown("autonomous continuation paused") == 1 && !vm.CanStop, "run paused", token);
                await Task.Delay(500, token);
                desktop.Settle();
                Report("run after Send", desktop, child);
                foreach (var call in Calls()) output.WriteLine(call);
                Assert.Equal(["original", child], desktop.Resumed);
                Assert.Null(desktop.Access);
                Assert.Null(vm.CurrentPrompt);
                Assert.Equal(1, desktop.Shown("Reading the plan."));
                Assert.Single(desktop.Rows(), r => r.Kind == TranscriptKind.Tool); // the lost step, not a second one
                var run = Calls()[1..];
                Assert.Equal(3, run.Length);
                Assert.All(run, call => Assert.StartsWith("run: ", call));
                Assert.Contains("Carry on", run[0]);
                Assert.False(vm.NeedsInput("original"));
                NothingRan();
            }
        }
        finally { Directory.Delete(root, true); }
    }

    private static async Task<string> StartRunAsync(Desktop desktop, string project, CancellationToken token)
    {
        var vm = desktop.Model;
        vm.Transcript.DevWorkDir = project;
        await desktop.SendAsync("Plan it", token);
        await desktop.Until(() => vm.CurrentPrompt != null, "plan approval", token);
        var plan = vm.CurrentPrompt!;
        await plan.AllowOnce();
        await desktop.Until(() => vm.CurrentPrompt is { HasNewChat: true } next && next != plan, "new chat offer", token);
        desktop.Click(desktop.Button("Execute in new chat"));
        await desktop.Until(() => vm.CurrentExecution is { CanOpen: true }, "new chat started", token);
        await desktop.Until(() => !vm.CanStop, "original reply ended", token);
        desktop.Click(desktop.Button("Open new chat"));
        await desktop.Until(() => vm.Selected?.Id != "original" && vm.CurrentPrompt != null, "run waits for approval", token);
        Assert.Equal(1, desktop.Shown("Reading the plan."));
        return vm.Selected!.Id;
    }

    // Neither chat asks for anything, in the model or on screen.
    private static void AssertNoApproval(Desktop desktop, string child)
    {
        Assert.Null(desktop.Model.CurrentPrompt);
        foreach (var chat in new[] { "original", child, "fresh" }) Assert.False(desktop.Model.NeedsInput(chat), chat);
        Assert.False(desktop.Model.HasPendingInput);
        Assert.False(desktop.Window.InputPulseRunning);
        Assert.False(desktop.Model.IsChatWorking(child));
        var labels = desktop.Visible<Button>().Select(b => b.Content as string).ToArray();
        foreach (var label in new[] { "Execute in new chat", "Start autonomous run", "Allow once", "Deny", "Not now" })
            Assert.DoesNotContain(label, labels);
    }

    private void Report(string phase, Desktop desktop, string child)
    {
        var vm = desktop.Model;
        output.WriteLine($"{phase}: selected={(vm.Selected?.Id == child ? "run" : vm.Selected?.Id)}, access='{desktop.Access}', " +
            $"prompt={vm.CurrentPrompt?.Heading}, attention={vm.HasPendingInput}, runWorking={vm.IsChatWorking(child)}, " +
            $"mode={vm.ChatModeOf(child)}, strip={vm.CurrentExecution?.Heading}/{vm.CurrentExecution?.Status}/{vm.CurrentExecution?.Detail}, " +
            $"sidebar=[{string.Join(" | ", vm.Sidebar.Select(e => $"{e.Label}:{(e.Chat?.Id == child ? "run" : e.Chat?.Id)}"))}], " +
            $"status='{vm.Status}', rows=[{string.Join(" | ", desktop.Rows().Select(r => $"{r.Kind}:{r.Text}"))}], " +
            $"buttons=[{string.Join(", ", desktop.Visible<Button>().Select(b => b.Content as string).Where(l => l != null))}]");
        if (Environment.GetEnvironmentVariable("CERCANO_CAPTURE_VISUALS") != "1") return;
        using var frame = desktop.Window.CaptureRenderedFrame();
        frame!.Save($"/tmp/cercano-new-chat-restart-{phase.Replace(' ', '-')}.png", Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
    }

    private static async Task<string> BuildAsync(string root, CancellationToken token, [CallerFilePath] string here = "")
    {
        var binary = Path.Combine(root, "hosts.test");
        using var build = Process.Start(new ProcessStartInfo("go")
        {
            ArgumentList = { "test", "-c", "-o", binary, "./cmd/cercano" }, RedirectStandardError = true,
            WorkingDirectory = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "../../server"))
        })!;
        var errors = await build.StandardError.ReadToEndAsync(token);
        await build.WaitForExitAsync(token);
        Assert.True(build.ExitCode == 0, errors);
        return binary;
    }

    // One window on one agent, connected as DesktopApp connects it.
    private sealed class Desktop : IDisposable
    {
        private readonly CancellationTokenSource lifetime = new();
        private readonly List<AgentSession> sessions = [];
        private AgentSession session = null!;
        public WorkspaceViewModel Model { get; } = new() { LateTitleDelays = [] };
        public MainWindow Window { get; private set; } = null!;
        public List<string> Resumed { get; } = [];

        public static async Task<Desktop> OpenAsync(Host host, CancellationToken token)
        {
            var desktop = new Desktop();
            var vm = desktop.Model;
            desktop.Adopt(await AgentSession.AttachPinnedAsync(host.Values["selection"], token));
            vm.AcquireChat = async cancel => await desktop.session.AcquireFreshAsync(cancel);
            vm.ResumeOwner = async (id, cancel) =>
            {
                desktop.Resumed.Add(id);
                return await desktop.session.ReopenAsync(id, _ => throw new Xunit.Sdk.XunitException("Termination offered"), cancel,
                    _ => throw new Xunit.Sdk.XunitException("Takeover offered"));
            };
            vm.AdoptChat = next => desktop.Adopt((AgentSession)next);
            // Never the user's own preferences file.
            await vm.ConfigureNavigationAsync(desktop.session.NavigationIdentity, new(Path.Combine(host.Root, "navigation.json")));
            await vm.LoadAsync(desktop.session, desktop.session.Address, desktop.lifetime.Token);
            await vm.HistoryLoaded.WaitAsync(token);
            vm.AnswerOrganizerInvitation(); // its first-time welcome covers the window and is not under test
            desktop.Window = new MainWindow { Width = 1400, Height = 1000, DataContext = vm };
            Palette.Apply(desktop.Window, Palette.Names[0]);
            desktop.Window.Show();
            desktop.Settle();
            return desktop;
        }

        private void Adopt(AgentSession next)
        {
            session = next;
            sessions.Add(next);
        }

        public string? Access => Window.FindControl<TextBlock>("ComposerAccess") is { IsEffectivelyVisible: true } access ? access.Text : null;
        public IEnumerable<TranscriptRow> Rows() => Enumerable.Range(0, Model.Transcript.Count).Select(i => Model.Transcript[i]);
        public int Shown(string text) => Rows().Count(r => r.Text.Contains(text, StringComparison.Ordinal));
        public IEnumerable<T> Visible<T>() where T : Control => Window.GetVisualDescendants().OfType<T>().Where(c => c.IsEffectivelyVisible);
        public Button Button(string label) => Assert.Single(Visible<Button>(), b => Equals(b.Content, label));

        public async Task OpenChatAsync(string id, CancellationToken token)
        {
            // A recent chat is listed under Recents and again in its project.
            Button Row() => Visible<Button>().First(b =>
                b.Classes.Contains("chat-open") && b.DataContext is SidebarEntry { Chat: { } chat } && chat.Id == id);
            await Until(() => Row().IsEffectivelyEnabled, "sidebar row enabled", token);
            Click(Row());
            await Until(() => Model.Selected?.Id == id, "chat opened", token);
            await Model.HistoryLoaded.WaitAsync(token);
            Settle();
        }

        public async Task SendAsync(string text, CancellationToken token)
        {
            Assert.True(Assert.IsAssignableFrom<TextBox>(Window.FindControl<ChatEditor>("Composer")!.Child).Focus());
            Window.KeyTextInput(text);
            Settle();
            Assert.Equal(text, Model.Draft);
            Click(Assert.Single(Visible<Button>(), b => b.Content is string label && label.StartsWith("Send  ")));
            await Until(() => Model.Draft.Length == 0 && !Model.ChangingChat, "message sent", token);
        }

        public void Click(Button button)
        {
            Assert.True(button.IsEffectivelyEnabled, $"{button.Content} disabled");
            var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), Window)!.Value;
            Window.MouseMove(point);
            Window.MouseDown(point, MouseButton.Left);
            Window.MouseUp(point, MouseButton.Left);
            Settle();
        }

        public void Settle()
        {
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
        }

        public async Task Until(Func<bool> ready, string what, CancellationToken token)
        {
            for (var limit = Stopwatch.StartNew(); !ready(); await Task.Delay(20, token))
                if (limit.Elapsed > TimeSpan.FromSeconds(20))
                    Assert.Fail($"Timed out: {what}. status='{Model.Status}', access='{Access}', strip={Model.CurrentExecution}, " +
                        $"prompt={Model.CurrentPrompt?.Heading}, rows=[{string.Join(" | ", Rows().Select(r => r.Text))}]");
            Settle();
        }

        public void Dispose()
        {
            Window?.Close();
            lifetime.Cancel();
            Model.DisposeRetainedSessions();
            foreach (var each in sessions) each.Dispose();
        }
    }

    private sealed class Host(Process process, string root, string id, Dictionary<string, string> values) : IAsyncDisposable
    {
        public string Root => root;
        public string Id => id;
        public Dictionary<string, string> Values => values;

        public static async Task<Host> StartAsync(string binary, string root, string chat, CancellationToken token)
        {
            var id = Guid.NewGuid().ToString("N");
            var start = new ProcessStartInfo(binary)
            {
                ArgumentList = { "-test.run=^TestDesktopNewChatFixture$", "-test.timeout=150s", "--", "--host=" + id, chat },
                WorkingDirectory = root, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("CERCANO_", StringComparison.Ordinal)).ToArray())
                start.Environment.Remove(name);
            start.Environment["CERCANO_DESKTOP_NEW_CHAT"] = "restart";
            start.Environment["CERCANO_DESKTOP_NEW_CHAT_STATE"] = root;
            start.Environment["CERCANO_DISABLE_CREDENTIALS"] = "1";
            var process = Process.Start(start)!;
            var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
            var log = "";
            while (await process.StandardOutput.ReadLineAsync(token) is { } line)
            {
                if (line.StartsWith("READY "))
                {
                    _ = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
                    return new(process, root, id, JsonSerializer.Deserialize<Dictionary<string, string>>(line[6..])!);
                }
                log += line + "\n";
            }
            throw new Xunit.Sdk.XunitException(log + await errors);
        }

        public async Task KillAsync(CancellationToken token)
        {
            process.Kill(true); // SIGKILL: no clean shutdown
            await process.WaitForExitAsync(token);
        }

        public async ValueTask DisposeAsync()
        {
            if (!process.HasExited)
            {
                process.StandardInput.Close();
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try { await process.WaitForExitAsync(limit.Token); }
                catch (OperationCanceledException) { process.Kill(true); }
            }
            process.Dispose();
        }
    }
}
