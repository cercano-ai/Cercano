using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Phase 5 final task: synthetic, isolated end-to-end run through the real desktop window and an
// isolated agent process (source/server/cmd/cercano/desktop_organizer_fixture_test.go).
//
// Real: MainWindow, WorkspaceViewModel, and the production AgentSession over loopback gRPC with no
// adapter: GetOrganizerCounts, AnalyzeProjectOrganization, ApplyOrganizerReview (reviewed batch),
// MutateProjects (Move) and UndoProjectAction, served by the real agent Server on a temporary
// SQLite store, including its organizer route selection, snapshot, Analyze, validation and review
// registry. Fake: only the model (a deterministic inference.Provider installed by the fixture as
// the Project organizer route). Stdin carries test control only (seeding, call count), never
// analysis. Synthetic chats, temporary HOME, config and store only; credentials disabled.
public sealed class OrganizerEndToEndWindowTests
{
    [AvaloniaFact]
    public async Task ReviewApplyMoveUndoAndSecondRunMatchesExistingProjects()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        await using var f = await Fixture.StartAsync();
        var (window, model, agent) = (f.Window, f.Model, f.Agent);

        Assert.True(model.NamedProjects);
        Assert.Empty(model.Projects.Projects);
        Assert.Equal(32, model.Chats.Count());
        Assert.Null(UndoButton(window));

        // ---- Run 1: opened by the first-time invitation, analyze, review, confirm, Apply ----
        // First launch: the scope step opens by itself with the welcome.
        await WaitAsync(window, () => model.OrganizerStep == OrganizerStep.Scope);
        Assert.Contains(Texts(window), t => t.StartsWith("Welcome to Cercano Desktop. We found 32 unfiled chats. "));
        Assert.Equal(32, model.OrganizerCandidateCount);
        Assert.Equal(0, await agent.ProviderCallsAsync()); // counts and opening never call the model
        Click(window, Tagged(window, "organizer-analyze"));
        await WaitAsync(window, () => model.OrganizerStep == OrganizerStep.Review);
        Assert.True(await agent.ProviderCallsAsync() >= 1);

        var review = model.OrganizerReview!;
        Assert.NotNull(review.Binding); // the agent issued this review; Apply goes by its references
        Assert.StartsWith("or_", review.Binding!.ReviewId);
        Assert.Empty(review.ExistingGroups);
        Assert.Equal(["Billing", "Docs", "Infra"], review.NewGroups.Select(g => g.Name).Order());
        Assert.All(review.NewGroups, g => Assert.Equal(10, g.Members.Count));
        Assert.Equal(["term-31", "term-32"], review.NeedsReview.Order());
        Assert.Contains("30 chats would move; 2 chats would stay unfiled.", Texts(window));
        Assert.Empty(model.Projects.Projects); // review-only: nothing written yet
        Assert.Null(model.ProjectUndoLabel);

        Click(window, Tagged(window, "organizer-continue"));
        await WaitAsync(window, () => model.OrganizerStep == OrganizerStep.Confirm);
        var confirm = Texts(window);
        Assert.Contains("Create 3 projects", confirm);
        Assert.Contains("Move 30 chats", confirm);
        Click(window, Tagged(window, "organizer-apply"));
        await WaitAsync(window, () => model.OrganizerStep == OrganizerStep.Closed && model.Projects.Projects.Count == 3);

        const string batchUndo = "Undo Organize 30 chats (3 new projects)";
        Assert.Equal(batchUndo, model.ProjectUndoLabel);
        Assert.Null(UndoButton(window)); // history only: no visible Undo row
        var billing = ProjectId(model, "Billing");
        var docs = ProjectId(model, "Docs");
        var infra = ProjectId(model, "Infra");
        for (var i = 1; i <= 30; i++)
            Assert.Equal(new[] { billing, docs, infra }[(i - 1) % 3], model.Projects.ProjectOf($"term-{i:00}"));
        Assert.Null(model.Projects.ProjectOf("term-31"));
        Assert.Null(model.Projects.ProjectOf("term-32"));
        var filed = Memberships(model);

        // ---- Two manual moves through the sidebar's keyboard menu ----
        await MoveWithMenuAsync(window, model, "Billing", "Billing: synthetic task 01", "Docs");
        Assert.Equal(docs, model.Projects.ProjectOf("term-01"));
        Assert.Equal("Undo Move chat to “Docs”", model.ProjectUndoLabel);
        await MoveWithMenuAsync(window, model, "Docs", "Docs: synthetic task 02", "Infra");
        Assert.Equal(infra, model.Projects.ProjectOf("term-02"));
        Assert.Equal("Undo Move chat to “Infra”", model.ProjectUndoLabel);
        Assert.Null(UndoButton(window));

        // ---- Undo the moves one at a time (newest first) with Cmd/Ctrl+Z, then the batch ----
        UndoByKey(window);
        await WaitAsync(window, () => model.Projects.ProjectOf("term-02") == docs);
        Assert.Equal(docs, model.Projects.ProjectOf("term-01")); // only the newest move was undone
        Assert.Equal("Undo Move chat to “Docs”", model.ProjectUndoLabel);

        UndoByKey(window);
        await WaitAsync(window, () => model.Projects.ProjectOf("term-01") == billing);
        Assert.Equal(filed, Memberships(model));
        Assert.Equal(batchUndo, model.ProjectUndoLabel);

        UndoByKey(window);
        await WaitAsync(window, () => model.Projects.Projects.Count == 0);
        Assert.Empty(Memberships(model)); // batch-created projects removed, every chat Unfiled
        Assert.Equal(32, model.Chats.Count()); // no chat is deleted
        Assert.Null(model.ProjectUndoLabel);

        // ---- Apply run 1 again so there are existing projects to match ----
        Click(window, window.ProjectsHeadingAction("SidebarOrganizeProjects")!);
        await WaitAsync(window, () => model.OrganizerStep == OrganizerStep.Scope);
        Assert.DoesNotContain(Texts(window), t => t.StartsWith("Welcome to")); // first time only
        Click(window, Tagged(window, "organizer-analyze"));
        await WaitAsync(window, () => model.OrganizerStep == OrganizerStep.Review);
        Click(window, Tagged(window, "organizer-continue"));
        await WaitAsync(window, () => model.OrganizerStep == OrganizerStep.Confirm);
        Click(window, Tagged(window, "organizer-apply"));
        await WaitAsync(window, () => model.OrganizerStep == OrganizerStep.Closed && model.Projects.Projects.Count == 3);
        billing = ProjectId(model, "Billing");
        docs = ProjectId(model, "Docs");
        infra = ProjectId(model, "Infra");

        // ---- Run 2: new terminal chats arrive; analysis matches existing projects, skips filed chats ----
        var seeded = await agent.SeedNewTerminalChatsAsync();
        Assert.Equal(["term-33", "term-34", "term-35", "term-36"], seeded);
        await model.RefreshMetadataAsync();
        await WaitAsync(window, () => model.Chats.Count() == 36);
        Click(window, Header(window, "Unfiled"));
        var unfiledMenu = OpenMenu(window, Header(window, "Unfiled"));
        Activate(Assert.Single(unfiledMenu.Items.OfType<MenuItem>(), i => (string?)i.Header == "Organize projects…"));
        await WaitAsync(window, () => model.OrganizerStep == OrganizerStep.Scope);
        Assert.Equal(6, model.OrganizerCandidateCount); // 2 left in review + 4 new; the 30 filed are out of scope
        Click(window, Tagged(window, "organizer-analyze"));
        await WaitAsync(window, () => model.OrganizerStep == OrganizerStep.Review);

        review = model.OrganizerReview!;
        Assert.Equal(["term-31", "term-32", "term-33", "term-34", "term-35", "term-36"], review.Binding!.ChatRefs.Keys.Order());
        Assert.Empty(review.NewGroups); // "BILLING"-style labels were consolidated into the existing project
        Assert.Equal(new[] { billing, docs, infra }.Order(), review.ExistingGroups.Select(g => g.ProjectId!).Order());
        Assert.Equal(["term-33", "term-36"], review.ExistingGroups.Single(g => g.ProjectId == billing).Members.Order());
        Assert.Equal(["term-35"], review.ExistingGroups.Single(g => g.ProjectId == docs).Members);
        Assert.Equal(["term-34"], review.ExistingGroups.Single(g => g.ProjectId == infra).Members);
        Assert.Equal(["term-31", "term-32"], review.NeedsReview.Order());

        Click(window, Tagged(window, "organizer-continue"));
        await WaitAsync(window, () => model.OrganizerStep == OrganizerStep.Confirm);
        Assert.DoesNotContain(Texts(window), t => t.StartsWith("Create "));
        Click(window, Tagged(window, "organizer-apply"));
        await WaitAsync(window, () => model.OrganizerStep == OrganizerStep.Closed && model.Projects.ProjectOf("term-33") == billing);
        Assert.Equal("Undo Organize 4 chats", model.ProjectUndoLabel);
        Assert.Equal(3, model.Projects.Projects.Count);
        Assert.Equal(billing, model.Projects.ProjectOf("term-36"));
        Assert.Equal(docs, model.Projects.ProjectOf("term-35"));
        Assert.Equal(infra, model.Projects.ProjectOf("term-34"));
        Assert.Equal(34, Memberships(model).Count);

        // ---- The agent's own record: directories untouched, fake provider saw no IDs, transcripts or paths ----
        var final = await agent.FinishAsync();
        Assert.Equal(0, final.GetProperty("violations") is { ValueKind: JsonValueKind.Array } v ? v.GetArrayLength() : 0);
        Assert.True(final.GetProperty("providerCalls").GetInt32() >= 3); // three analyses, at least one model call each
        Assert.Equal(34, final.GetProperty("memberships").EnumerateObject().Count());
        Assert.Equal(["Billing", "Docs", "Infra"], final.GetProperty("projects").EnumerateArray().Select(p => p.GetString()!).Order());
    }

    // The real agent accepts a project the user added to its review, as part of the same one-step Undo.
    [AvaloniaFact]
    public async Task ProjectCreatedFromNeedsReviewIsAppliedByTheAgentAndUndone()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        await using var f = await Fixture.StartAsync();
        var (window, model) = (f.Window, f.Model);
        await WaitAsync(window, () => model.OrganizerStep == OrganizerStep.Scope);
        Click(window, Tagged(window, "organizer-analyze"));
        await WaitAsync(window, () => model.OrganizerStep == OrganizerStep.Review);
        Assert.NotNull(model.OrganizerReview!.Binding);

        var move = Tagged(window, "move:term-31");
        Assert.True(move.Focus(NavigationMethod.Tab));
        Press(window, PhysicalKey.Enter);
        Activate(Assert.Single(move.ContextMenu!.Items.OfType<MenuItem>(), i => (string?)i.Header == "Create new project…"));
        await WaitAsync(window, () => window.OwnedWindows.Count == 1);
        var dialog = window.OwnedWindows[0];
        await WaitAsync(dialog, () => dialog.FocusManager?.GetFocusedElement() is TextBox);
        ((TextBox)dialog.FocusManager!.GetFocusedElement()!).Text = "Research";
        dialog.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None); // closes the dialog
        await WaitAsync(window, () => window.OwnedWindows.Count == 0);
        Assert.Empty(model.Projects.Projects); // still only a draft

        Click(window, Tagged(window, "organizer-continue"));
        await WaitAsync(window, () => model.OrganizerStep == OrganizerStep.Confirm);
        Click(window, Tagged(window, "organizer-apply"));
        await WaitAsync(window, () => model.OrganizerStep == OrganizerStep.Closed && model.Projects.Projects.Count == 4);
        var research = ProjectId(model, "Research");
        Assert.Equal(["term-31"], Memberships(model).Where(m => m.Value == research).Select(m => m.Key));
        Assert.Null(model.Projects.ProjectOf("term-32"));

        UndoByKey(window);
        await WaitAsync(window, () => model.Projects.Projects.Count == 0);
        Assert.Empty(Memberships(model));
    }

    // The real agent gives references for projects it suggested nothing for, accepts a whole group moved
    // to one, and undoes that in one step without touching the chat already filed there.
    [AvaloniaFact]
    public async Task SuggestedGroupMovesToAnExistingProjectWithNoSuggestionsAndIsUndone()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        await using var f = await Fixture.StartAsync();
        var (window, model) = (f.Window, f.Model);
        await WaitAsync(window, () => model.OrganizerStep == OrganizerStep.Scope);
        Assert.Equal(ProjectOutcome.Applied, await model.ChangeProjectsAsync(ProjectChange.Create("Ledger")));
        var ledger = ProjectId(model, "Ledger");
        Assert.Equal(ProjectOutcome.Applied, await model.ChangeProjectsAsync(ProjectChange.Move("term-31", ledger)));
        Settle(window); // the scope step redraws with the new count
        Click(window, Tagged(window, "organizer-analyze"));
        await WaitAsync(window, () => model.OrganizerStep == OrganizerStep.Review);
        var review = model.OrganizerReview!;
        Assert.Empty(review.ExistingGroups);
        Assert.Contains("No suggested additions", Texts(window)); // not the one chat Ledger already holds

        var more = Tagged(window, $"more:{review.NewGroups.Single(g => g.Name == "Billing").Key}");
        Assert.True(more.Focus(NavigationMethod.Tab));
        Press(window, PhysicalKey.Enter);
        var all = Assert.Single(more.ContextMenu!.Items.OfType<MenuItem>(), i => (string?)i.Header == "Move all chats to…");
        Activate(Assert.Single(all.Items.OfType<MenuItem>(), i => (string?)i.Header == "Ledger"));
        Settle(window);
        Assert.Contains("10 suggested additions", Texts(window));
        Assert.Single(Memberships(model)); // still only a draft

        Click(window, Tagged(window, "organizer-continue"));
        await WaitAsync(window, () => model.OrganizerStep == OrganizerStep.Confirm);
        Assert.Contains("• Ledger: 10 chats", Texts(window));
        Click(window, Tagged(window, "organizer-apply"));
        await WaitAsync(window, () => model.OrganizerStep == OrganizerStep.Closed && model.Projects.Projects.Count == 3);
        Assert.Equal(11, Memberships(model).Count(m => m.Value == ledger));
        Assert.Equal(31, Memberships(model).Count);

        UndoByKey(window);
        await WaitAsync(window, () => model.Projects.Projects.Count == 1);
        Assert.Equal(new Dictionary<string, string> { ["term-31"] = ledger }, Memberships(model));
    }

    // ---- window helpers ----

    private static async Task MoveWithMenuAsync(Window window, WorkspaceViewModel model, string project, string title, string target)
    {
        // Keep only the source group open so its rows are realized in the virtualized sidebar.
        foreach (var other in Buttons(window).Where(b => b.DataContext is SidebarEntry { FoldableHeader: true, ArchiveHeader: false } &&
                     Name(b) is { } n && n.StartsWith("Collapse ") && n != "Collapse " + project).ToArray())
            Click(window, other);
        var header = Header(window, project);
        if (Name(header) == "Expand " + project) Click(window, header);
        var chat = ChatRow(window, title, model.Projects.Projects.Single(p => p.Name == project).Id);
        Assert.True(chat.Focus(NavigationMethod.Tab));
        var menu = OpenMenu(window, chat);
        var move = Assert.Single(menu.Items.OfType<MenuItem>(), i => (string?)i.Header == "Move to project");
        var label = model.ProjectUndoLabel;
        Activate(Assert.Single(move.Items.OfType<MenuItem>(), i => (string?)i.Header == target));
        await WaitAsync(window, () => model.ProjectUndoLabel != label);
    }

    // A chat row in the sidebar; pages in more rows through "Show N more" when the group is long.
    private static Button ChatRow(Window window, string title, string project)
    {
        for (var page = 0; page < 5; page++)
        {
            var rows = Buttons(window).Where(b => b.Classes.Contains("chat-open") && b.DataContext is SidebarEntry { Chat: not null }).ToArray();
            if (rows.SingleOrDefault(b => ((SidebarEntry)b.DataContext!).Chat!.Title == title) is { } row) return row;
            if (Buttons(window).FirstOrDefault(b => b.DataContext is SidebarEntry { Paging: true, ShowFewer: false } e && e.PagingProject == project) is not { } more)
                Assert.Fail($"No row “{title}”. Visible: {string.Join(" | ", rows.Select(b => ((SidebarEntry)b.DataContext!).Chat!.Title))}");
            else Click(window, more);
        }
        Assert.Fail($"No row “{title}”.");
        return null!;
    }

    private static string ProjectId(WorkspaceViewModel model, string name) => model.Projects.Projects.Single(p => p.Name == name).Id;

    private static Dictionary<string, string> Memberships(WorkspaceViewModel model) =>
        model.Chats.Where(c => model.Projects.ProjectOf(c.Id) != null).ToDictionary(c => c.Id, c => model.Projects.ProjectOf(c.Id)!);

    private static string? Name(Control c) => AutomationProperties.GetName(c);

    private static Button[] Buttons(Window window) =>
        window.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToArray();

    private static Button Tagged(Window window, string tag) =>
        Assert.Single(Buttons(window), b => b.Tag as string == tag && b.IsEffectivelyEnabled);

    private static string[] Texts(Window window) =>
        window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && t.Text != null).Select(t => t.Text!).ToArray();

    private static Button Header(Window window, string name) =>
        Assert.Single(Buttons(window), b => b.DataContext is SidebarEntry { FoldableHeader: true, ArchiveHeader: false } &&
            Name(b) is { } n && (n == "Expand " + name || n == "Collapse " + name));

    private static Button? UndoButton(Window window) =>
        window.FindControl<Button>("SidebarProjectUndo") is { IsEffectivelyVisible: true } b ? b : null;

    // The platform Undo chord (Cmd+Z on macOS, Ctrl+Z elsewhere) with focus on a sidebar row, not a text field.
    private static void UndoByKey(Window window)
    {
        var list = window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "ChatList");
        Assert.True(list.GetVisualDescendants().OfType<Button>().First(b => b.IsEffectivelyVisible).Focus(NavigationMethod.Tab));
        Settle(window);
        Assert.IsNotAssignableFrom<TextBox>(window.FocusManager!.GetFocusedElement());
        var gesture = Application.Current?.PlatformSettings?.HotkeyConfiguration.Undo.FirstOrDefault()
            ?? new KeyGesture(Key.Z, KeyModifiers.Control);
        var raw = (gesture.KeyModifiers.HasFlag(KeyModifiers.Control) ? RawInputModifiers.Control : 0) |
                  (gesture.KeyModifiers.HasFlag(KeyModifiers.Meta) ? RawInputModifiers.Meta : 0);
        window.KeyPress(gesture.Key, raw, PhysicalKey.Z, null);
        window.KeyRelease(gesture.Key, raw, PhysicalKey.Z, null);
        Settle(window);
    }

    private static ContextMenu OpenMenu(Window window, Control target)
    {
        Assert.True(target.Focus(NavigationMethod.Tab));
        Press(window, PhysicalKey.F10, RawInputModifiers.Shift);
        var menu = Assert.IsType<ContextMenu>(target.ContextMenu);
        Assert.True(menu.IsOpen);
        return menu;
    }

    private static void Activate(MenuItem item)
    {
        Settle(item);
        if (item.Parent is MenuItem parent)
        {
            parent.IsSubMenuOpen = true;
            Settle(parent);
        }
        Assert.True(item.Focus(NavigationMethod.Tab));
        var top = Assert.IsAssignableFrom<TopLevel>(TopLevel.GetTopLevel(item));
        top.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        top.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Settle(Visual visual)
    {
        Dispatcher.UIThread.RunJobs();
        TopLevel.GetTopLevel(visual)?.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    private static void Press(TopLevel top, PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        top.KeyPressQwerty(key, modifiers);
        top.KeyReleaseQwerty(key, modifiers);
        Settle(top);
    }

    private static void Click(Window window, Control c)
    {
        Settle(window);
        c.BringIntoView();
        Settle(window);
        var p = c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), window)!.Value;
        window.MouseMove(p);
        window.MouseDown(p, MouseButton.Left);
        window.MouseUp(p, MouseButton.Left);
        Settle(window);
    }

    private static async Task WaitAsync(Window window, Func<bool> condition, [CallerArgumentExpression(nameof(condition))] string what = "")
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        do
        {
            Settle(window);
            if (condition()) return;
            await Task.Delay(20);
        } while (DateTime.UtcNow < deadline);
        Assert.Fail("Timed out waiting for: " + what);
    }

    // ---- isolated agent ----

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly HomeScope home;
        private readonly CancellationTokenSource lifetime = new();
        private Fixture(HomeScope home) => this.home = home;
        public AgentProcess Agent { get; private set; } = null!;
        public WorkspaceViewModel Model { get; } = new() { LateTitleDelays = [] };
        public MainWindow Window { get; private set; } = null!;
        private AgentSession? session;

        public static async Task<Fixture> StartAsync()
        {
            var binary = await AgentProcess.BuildOnceAsync(); // before HOME moves, so Go uses the developer's module cache
            var f = new Fixture(new HomeScope());
            try
            {
                f.Agent = await AgentProcess.StartAsync(binary, f.home.Folder.FullName);
                f.session = await AgentSession.AttachAsync(f.Agent.Address, f.lifetime.Token);
                var nav = new ChatNavigation(Path.Combine(f.home.Folder.FullName, "nav", "chat-navigation.json"));
                await f.Model.ConfigureNavigationAsync("organizer-e2e", nav);
                await f.Model.LoadAsync(f.session, f.Agent.Address, f.lifetime.Token);
                await f.Model.HistoryLoaded;
                await f.Model.RefreshProjectsAsync();
                f.Window = new MainWindow { DataContext = f.Model, Width = 1440, Height = 900 };
                f.Window.Show();
                Settle(f.Window);
                return f;
            }
            catch
            {
                await f.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            lifetime.Cancel();
            foreach (var owned in Window?.OwnedWindows.ToArray() ?? []) owned.Close();
            Window?.Close();
            session?.Dispose();
            if (Agent != null) await Agent.DisposeAsync();
            lifetime.Dispose();
            home.Dispose();
        }
    }

    private sealed class AgentProcess : IAsyncDisposable
    {
        private static readonly Lazy<Task<string>> Binary = new(BuildAsync);
        private static readonly string BuildRoot = Directory.CreateTempSubdirectory("cercano-organizer-e2e-build-").FullName;
        private readonly Process process;
        private readonly Channel<string> lines = Channel.CreateUnbounded<string>();
        private readonly Task<string> errors;
        private readonly SemaphoreSlim gate = new(1, 1);
        private string log = "";
        public string Address { get; private set; } = "";

        private AgentProcess(Process process)
        {
            this.process = process;
            errors = process.StandardError.ReadToEndAsync();
            _ = Task.Run(async () =>
            {
                string? line;
                while ((line = await process.StandardOutput.ReadLineAsync()) != null) await lines.Writer.WriteAsync(line);
                lines.Writer.Complete();
            });
        }

        public static Task<string> BuildOnceAsync() => Binary.Value;

        public static async Task<AgentProcess> StartAsync(string binary, string home)
        {
            var p = new AgentProcess(Process.Start(new ProcessStartInfo(binary)
            {
                ArgumentList = { "-test.run=^TestDesktopOrganizerFixture$", "-test.timeout=300s" },
                Environment =
                {
                    ["CERCANO_DESKTOP_ORGANIZER"] = "1", ["CERCANO_DISABLE_CREDENTIALS"] = "1",
                    ["HOME"] = home, ["USERPROFILE"] = home, ["CERCANO_CONVERSATIONS_DB"] = "",
                },
                WorkingDirectory = home, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            })!);
            var ready = await p.ReadAsync("READY ", default);
            p.Address = JsonDocument.Parse(ready).RootElement.GetProperty("address").GetString()!;
            Assert.StartsWith("127.0.0.1:", p.Address);
            return p;
        }

        // How many times the fake model has been called (test control only; carries no analysis).
        public async Task<int> ProviderCallsAsync()
        {
            await gate.WaitAsync();
            try
            {
                await process.StandardInput.WriteLineAsync("calls");
                await process.StandardInput.FlushAsync();
                return int.Parse(await ReadAsync("CALLS ", default));
            }
            finally { gate.Release(); }
        }

        public async Task<string[]> SeedNewTerminalChatsAsync()
        {
            await gate.WaitAsync();
            try
            {
                await process.StandardInput.WriteLineAsync("seed2");
                await process.StandardInput.FlushAsync();
                return Ids(JsonDocument.Parse(await ReadAsync("SEEDED ", default)).RootElement);
            }
            finally { gate.Release(); }
        }

        public async Task<JsonElement> FinishAsync()
        {
            process.StandardInput.Close();
            var final = await ReadAsync("FINAL ", default);
            await process.WaitForExitAsync();
            Assert.True(process.ExitCode == 0, log + await errors);
            return JsonDocument.Parse(final).RootElement;
        }

        private static string[] Ids(JsonElement array) =>
            array.ValueKind == JsonValueKind.Array ? array.EnumerateArray().Select(e => e.GetString()!).ToArray() : [];

        private async Task<string> ReadAsync(string prefix, CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                while (await lines.Reader.WaitToReadAsync(timeout.Token))
                    while (lines.Reader.TryRead(out var line))
                    {
                        if (line.StartsWith(prefix, StringComparison.Ordinal)) return line[prefix.Length..];
                        log += line + "\n";
                    }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            Assert.Fail($"No {prefix.Trim()} line from the agent fixture.\n{log}");
            return "";
        }

        public async ValueTask DisposeAsync()
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await process.WaitForExitAsync();
            process.Dispose();
        }

        private static async Task<string> BuildAsync()
        {
            var output = Path.Combine(BuildRoot, "organizer.test");
            using var build = Process.Start(new ProcessStartInfo("go")
            {
                ArgumentList = { "test", "-c", "-o", output, "./cmd/cercano" },
                WorkingDirectory = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Here())!, "../../server")),
                RedirectStandardError = true,
            })!;
            var errors = await build.StandardError.ReadToEndAsync();
            await build.WaitForExitAsync();
            Assert.True(build.ExitCode == 0, errors);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Directory.Delete(BuildRoot, true); } catch (IOException) { } };
            return output;
        }

        private static string Here([CallerFilePath] string path = "") => path;
    }

    // HOME and USERPROFILE point at a throwaway folder; credentials stay disabled for the run.
    private sealed class HomeScope : IDisposable
    {
        private readonly string? home = Environment.GetEnvironmentVariable("HOME");
        private readonly string? profile = Environment.GetEnvironmentVariable("USERPROFILE");
        private readonly string? credentials = Environment.GetEnvironmentVariable("CERCANO_DISABLE_CREDENTIALS");
        private readonly string? launcher = Environment.GetEnvironmentVariable("CERCANO_LAUNCHED_DEVELOPMENT");
        public DirectoryInfo Folder { get; } = new(Path.GetFullPath(Directory.CreateTempSubdirectory("cercano-organizer-e2e-home-").FullName));

        public HomeScope()
        {
            Environment.SetEnvironmentVariable("HOME", Folder.FullName);
            Environment.SetEnvironmentVariable("USERPROFILE", Folder.FullName);
            Environment.SetEnvironmentVariable("CERCANO_DISABLE_CREDENTIALS", "1");
            Environment.SetEnvironmentVariable("CERCANO_LAUNCHED_DEVELOPMENT", null); // attach directly to the loopback fixture
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("HOME", home);
            Environment.SetEnvironmentVariable("USERPROFILE", profile);
            Environment.SetEnvironmentVariable("CERCANO_DISABLE_CREDENTIALS", credentials);
            Environment.SetEnvironmentVariable("CERCANO_LAUNCHED_DEVELOPMENT", launcher);
            try { Folder.Delete(recursive: true); } catch (IOException) { }
        }
    }
}
