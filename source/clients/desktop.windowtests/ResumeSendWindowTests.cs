using System.Text.Json;
using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public sealed class ResumeSendWindowTests(ITestOutputHelper output)
{
    [AvaloniaTheory]
    [InlineData("button")]
    [InlineData("enter")]
    [InlineData("refused")]
    [InlineData("unavailable")]
    public async Task SavedComposerShowsAccessAndResumesOnlyOnSubmit(string scenario)
    {
        using var a = new Session("a");
        using var b = new Session("b");
        var pending = new TaskCompletionSource<IAgentSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new List<string>();
        var vm = new WorkspaceViewModel();
        SetInternal(vm, "AdoptChat", new Action<IAgentSession>(_ => { }));
        if (scenario != "unavailable")
            SetInternal(vm, "ResumeOwner", new Func<string, CancellationToken, Task<IAgentSession>>((id, _) =>
            {
                requests.Add(id);
                return pending.Task;
            }));
        await vm.LoadAsync(a, "fixture", default);
        await vm.HistoryLoaded;
        vm.Selected = vm.Chats.Single(c => c.Id == "b");
        await vm.HistoryLoaded;
        vm.Draft = "continue";
        var window = new MainWindow { Width = 1200, Height = 800, DataContext = vm };
        window.Show();
        try
        {
            Settle(window);
            var access = window.FindControl<TextBlock>("ComposerAccess")!;
            var send = Assert.Single(window.GetVisualDescendants().OfType<Button>(), IsSend);
            Assert.True(access.IsEffectivelyVisible);
            Assert.Empty(requests);
            if (scenario == "unavailable")
            {
                Assert.Equal("Read-only · this session cannot resume saved chats", access.Text);
                Assert.False(send.IsEffectivelyEnabled);
                return;
            }
            Assert.Equal("Will resume on Send", access.Text);
            Assert.True(send.IsEffectivelyEnabled);
            var editor = window.FindControl<ChatEditor>("Composer")!;
            editor.SendGesture = new KeyGesture(Key.Enter);
            if (scenario == "button") Click(window, send);
            else
            {
                Assert.IsAssignableFrom<TextBox>(editor.Child).Focus();
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                Settle(window);
            }
            Assert.Equal("b", Assert.Single(requests));
            Assert.Equal("Resuming chat…", access.Text);
            Assert.False(send.IsEffectivelyEnabled);
            Assert.Empty(b.Sends);
            if (scenario == "refused") pending.SetException(new IOException("private"));
            else pending.SetResult(b);
            await FinishResume(vm, window);
            Assert.Empty(a.Sends);
            if (scenario == "refused")
            {
                Assert.Equal("Not sent · check ownership before retrying", access.Text);
                Assert.Equal("continue", vm.Draft);
                Assert.Empty(b.Sends);
            }
            else
            {
                Assert.False(access.IsEffectivelyVisible);
                Assert.Equal(("b", "continue"), Assert.Single(b.Sends));
                Assert.Empty(vm.Draft);
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task ReturningToAnAcquiredChatSendsWithoutResume()
    {
        using var app = new CancellationTokenSource();
        using var a = new Session("a");
        using var fresh = new Session("fresh");
        var resumes = new List<string>();
        var vm = new WorkspaceViewModel
        {
            AcquireChat = _ => Task.FromResult<IAgentSession>(fresh),
            AdoptChat = _ => { },
            ResumeOwner = (id, _) => { resumes.Add(id); throw new InvalidOperationException(); }
        };
        await vm.LoadAsync(a, "fixture", app.Token);
        await vm.HistoryLoaded.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(await vm.StartChat());
        await vm.HistoryLoaded.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("fresh", vm.Selected?.Id);

        var window = new MainWindow { Width = 1200, Height = 800, DataContext = vm };
        window.Show();
        try
        {
            Settle(window);
            var row = Assert.Single(window.GetVisualDescendants().OfType<Button>(), button =>
                button.Classes.Contains("chat-open") && button.DataContext is SidebarEntry { Chat.Id: "a" } &&
                button.IsEffectivelyVisible);
            Click(window, row);
            await vm.HistoryLoaded.WaitAsync(TimeSpan.FromSeconds(5));
            Settle(window);
            Assert.Equal("a", vm.Selected?.Id);
            Assert.False(window.FindControl<TextBlock>("ComposerAccess")!.IsEffectivelyVisible);
            vm.Draft = "continue A";
            Settle(window);
            var send = Assert.Single(window.GetVisualDescendants().OfType<Button>(), IsSend);
            Assert.True(send.IsEffectivelyEnabled);
            Click(window, send);
            Assert.Equal(("a", "continue A"), Assert.Single(a.Sends));
            Assert.Empty(fresh.Sends);
            Assert.Empty(resumes);
        }
        finally { window.Close(); app.Cancel(); vm.DisposeRetainedSessions(); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendingAfterSidebarSwitchAndResumeUsesOnlyTheResumedSession(bool failDispatch)
    {
        const string prompt = "Continue with the saved chat";
        using var app = new CancellationTokenSource();
        using var a = new Session("a");
        using var b = new Session("b", failDispatch);
        IAgentSession current = a;
        var resumes = new List<string>();
        var root = Directory.CreateTempSubdirectory("desktop-interactions-");
        var diagnostics = new InteractionDiagnostics(() => root.FullName);
        var vm = new WorkspaceViewModel { Diagnostics = diagnostics };
        SetInternal(vm, "AdoptChat", new Action<IAgentSession>(session => current = session));
        SetInternal(vm, "ResumeOwner", new Func<string, CancellationToken, Task<IAgentSession>>((id, _) =>
        {
            resumes.Add(id);
            if (resumes.Count == 1) throw new IOException("private-resume-token");
            return Task.FromResult<IAgentSession>(b);
        }));
        await vm.LoadAsync(a, "fixture", app.Token);
        await vm.HistoryLoaded.WaitAsync(TimeSpan.FromSeconds(5));

        var window = new MainWindow { Width = 1200, Height = 800, DataContext = vm };
        window.Show();
        try
        {
            Settle(window);
            Assert.Equal("a", vm.Selected?.Id);
            var savedRow = Assert.Single(Buttons(), button => button.Classes.Contains("chat-open") &&
                button.DataContext is SidebarEntry { Chat.Id: "b" } && button.IsEffectivelyVisible);
            Click(window, savedRow);
            await vm.HistoryLoaded.WaitAsync(TimeSpan.FromSeconds(5));
            Settle(window);
            Probe("after sidebar click");
            Assert.Equal("b", vm.Selected?.Id);
            Assert.Same(a, current);
            Assert.True(vm.CanResumeChat);
            Assert.Empty(resumes);

            var resume = Assert.Single(Buttons(), button => button.Content is "Resume chat");
            Click(window, resume);
            Settle(window);
            Assert.Same(a, current);
            Assert.True(vm.CanResumeChat);
            Click(window, resume);
            await vm.HistoryLoaded.WaitAsync(TimeSpan.FromSeconds(5));
            Settle(window);
            Probe("after Resume chat click");
            Assert.Equal(new[] { "b", "b" }, resumes);
            Assert.Same(b, current);
            Assert.Equal("b", vm.Selected?.Id);
            Assert.False(vm.CanResumeChat);
            Assert.Equal("b", Assert.Single(b.HistoryReads));

            var field = Assert.IsAssignableFrom<TextBox>(window.FindControl<ChatEditor>("Composer")?.Child);
            window.KeyTextInput(prompt);
            Settle(window);
            Probe("after typing without refocusing");
            Assert.Equal(prompt, field.Text);
            Assert.Same(field, window.FocusManager?.GetFocusedElement());
            Assert.Equal(prompt, vm.Draft);
            Assert.Empty(a.Sends);
            Assert.Empty(b.Sends);

            var editor = window.FindControl<ChatEditor>("Composer")!;
            editor.SendGesture = new KeyGesture(Key.Enter);
            vm.Draft = "";
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.Empty(b.Sends);
            window.KeyTextInput(prompt);
            Settle(window);

            var send = Assert.Single(Buttons(), IsSend);
            Assert.True(vm.CanSend);
            var clicks = 0;
            send.Click += (_, _) => clicks++;
            if (failDispatch)
            {
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            }
            else Click(window, send);
            // The fake returns a final response; wait for the turn to leave the busy state.
            for (var i = 0; i < 150 && vm.CanStop; i++)
            {
                await Task.Delay(20);
                Settle(window);
            }
            Probe($"after Send click (routed clicks={clicks})");
            Assert.Equal(failDispatch ? 0 : 1, clicks);
            Assert.False(vm.CanStop);
            Assert.Empty(a.Sends);
            Assert.Equal(("b", prompt), Assert.Single(b.Sends));
            await diagnostics.CompleteAsync();
            var jsonl = await File.ReadAllTextAsync(Path.Combine(root.FullName, "Cercano", "Diagnostics", InteractionDiagnostics.FileName));
            foreach (var secret in new[] { prompt, "Earlier prompt", "Saved B", "fixture", "private-error-token", "private-resume-token", root.FullName })
                Assert.DoesNotContain(secret, jsonl, StringComparison.Ordinal);
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
            var records = jsonl.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line =>
                {
                    using var json = JsonDocument.Parse(line);
                    var record = json.RootElement;
                    Assert.All(record.EnumerateObject(), property =>
                        Assert.Contains(property.Name, new[] { "utc", "event", "scope", "outcome", "state" }));
                    Assert.True(record.TryGetProperty("scope", out var scope));
                    Assert.Equal(JsonValueKind.Object, scope.ValueKind);
                    Assert.All(scope.EnumerateObject(), property =>
                    {
                        Assert.Contains(property.Name, new[] { "selection", "action" });
                        Assert.NotEqual(Guid.Empty, property.Value.GetGuid());
                    });
                    if (record.TryGetProperty("state", out var state))
                        Assert.Equal(new[] { "canSubmit", "history", "ownership", "sendDisabled" },
                            state.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
                    return JsonSerializer.Deserialize<InteractionRecord>(line, options);
                }).ToArray();
            InteractionRecord Event(InteractionEvent kind, InteractionOutcome? outcome = null) =>
                Assert.Single(records, r => r.Event == kind && (outcome == null || r.Outcome == outcome));
            static InteractionScope RequiredScope(InteractionRecord record)
            {
                Assert.NotNull(record.Scope);
                return record.Scope.Value;
            }

            Assert.All(records, r => Assert.Equal(TimeSpan.Zero, r.Utc.Offset));
            var selection = RequiredScope(Event(InteractionEvent.SidebarSelection, InteractionOutcome.Changed)).Selection;
            Assert.NotEqual(Guid.Empty, selection);
            var attempts = records.Where(r => r.Event == InteractionEvent.ResumeAttempt).ToArray();
            Assert.Equal(2, attempts.Length);
            Assert.All(attempts, r => Assert.Equal(InteractionOutcome.Allowed, r.Outcome));
            var failedScope = RequiredScope(attempts[0]);
            Assert.Equal(failedScope, RequiredScope(Event(InteractionEvent.ResumeOutcome, InteractionOutcome.Failed)));
            var resumeAttempt = attempts[1];
            var resumeScope = RequiredScope(resumeAttempt);
            Assert.NotEqual(failedScope.Action, resumeScope.Action);
            Assert.Equal(ChatOwnership.ReadOnly, resumeAttempt.State?.Ownership);
            Assert.Equal(ChatHistoryReadiness.Ready, resumeAttempt.State?.History);
            Assert.Equal(selection, resumeScope.Selection);
            Assert.NotNull(resumeScope.Action);
            Assert.Equal(resumeScope, RequiredScope(Event(InteractionEvent.ResumeOutcome, InteractionOutcome.Succeeded)));
            var blocked = Event(InteractionEvent.ShortcutAttempt, InteractionOutcome.Blocked);
            Assert.Equal(SendDisabled.EmptyDraft, blocked.State?.SendDisabled);
            var submittedScope = RequiredScope(Event(InteractionEvent.Submit, InteractionOutcome.Sending));
            Assert.NotNull(submittedScope.Action);
            Assert.NotEqual(RequiredScope(blocked), submittedScope);
            Assert.Equal(selection, submittedScope.Selection);
            if (failDispatch) Assert.Equal(submittedScope, RequiredScope(Event(InteractionEvent.ShortcutAttempt, InteractionOutcome.Allowed)));
            Assert.Equal(submittedScope, RequiredScope(Event(InteractionEvent.Dispatch)));
            Assert.Equal(submittedScope, RequiredScope(Event(InteractionEvent.DispatchOutcome,
                failDispatch ? InteractionOutcome.Failed : InteractionOutcome.Completed)));
            var states = records.Where(r => r.Event == InteractionEvent.ComposerState)
                .Select(r => (Scope: RequiredScope(r), r.State)).ToArray();
            Assert.Contains(states, r => r.Scope.Selection == selection && r.State?.History == ChatHistoryReadiness.Loading);
            Assert.Contains(states, r => r.Scope.Selection == selection && r.State is { Ownership: ChatOwnership.Owned, History: ChatHistoryReadiness.Ready });
            Assert.DoesNotContain(states.Zip(states.Skip(1)), pair => pair.First.Scope == pair.Second.Scope && pair.First.State == pair.Second.State);
        }
        catch
        {
            Probe("failure");
            throw;
        }
        finally
        {
            window.Close();
            app.Cancel();
            await diagnostics.CompleteAsync();
            root.Delete(recursive: true);
        }

        IEnumerable<Button> Buttons() => window.GetVisualDescendants().OfType<Button>();

        void Probe(string phase)
        {
            var focused = window.FocusManager?.GetFocusedElement();
            var field = window.FindControl<ChatEditor>("Composer")?.Child as TextBox;
            var buttons = Buttons().Where(button => button.Content is "Resume chat" || IsSend(button))
                .Select(button => $"{button.Content}: visible={button.IsEffectivelyVisible}, " +
                    $"enabled={button.IsEffectivelyEnabled}, bounds={button.Bounds}");
            output.WriteLine($"{phase}: selected={vm.Selected?.Id}, owner={((Session)current).PinnedConversation}, " +
                $"history={vm.HistoryLoaded.Status}, status='{vm.Status}', changing={vm.ChangingChat}, " +
                $"resume={vm.CanResumeChat}, composer={vm.ShowComposer}, send={vm.CanSend}, " +
                $"submit={vm.CanSubmit}, stop={vm.CanStop}, draft='{vm.Draft}', " +
                $"field visible={field?.IsEffectivelyVisible}, enabled={field?.IsEffectivelyEnabled}, " +
                $"readOnly={field?.IsReadOnly}, text='{field?.Text}', focus={focused?.GetType().Name}, " +
                $"field focused={field?.IsFocused}, resumes=[{string.Join(", ", resumes)}], " +
                $"A sends=[{string.Join(", ", a.Sends)}], B sends=[{string.Join(", ", b.Sends)}]; " +
                string.Join("; ", buttons));
        }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DelayedResumeKeepsTypingInTheSavedDraft(bool succeeds)
    {
        using var app = new CancellationTokenSource();
        using var a = new Session("a");
        using var b = new Session("b");
        IAgentSession owner = a;
        // Hold the simulated seven-second ownership check open across input, without a wall-clock sleep.
        var completion = new TaskCompletionSource<IAgentSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = new WorkspaceViewModel();
        SetInternal(vm, "AdoptChat", new Action<IAgentSession>(session => owner = session));
        SetInternal(vm, "ResumeOwner", new Func<string, CancellationToken, Task<IAgentSession>>((id, token) =>
        {
            Assert.Equal("b", id);
            return completion.Task.WaitAsync(token);
        }));
        await vm.LoadAsync(a, "fixture", app.Token);
        vm.Draft = "owner draft";
        vm.Selected = vm.Chats.Single(chat => chat.Id == "b");
        vm.Draft = "saved draft:";
        await vm.HistoryLoaded.WaitAsync(TimeSpan.FromSeconds(5));

        var window = new MainWindow { Width = 1200, Height = 800, DataContext = vm };
        window.Show();
        try
        {
            Settle(window);
            var resume = Assert.Single(window.GetVisualDescendants().OfType<Button>(), button => button.Content is "Resume chat");
            var field = Assert.IsAssignableFrom<TextBox>(window.FindControl<ChatEditor>("Composer")?.Child);
            var editor = Assert.IsType<ChatEditor>(window.FindControl<ChatEditor>("Composer"));
            editor.SendGesture = new KeyGesture(Key.Enter);
            var send = Assert.Single(window.GetVisualDescendants().OfType<Button>(), IsSend);
            var ownerRow = Assert.Single(window.GetVisualDescendants().OfType<Button>(), button =>
                button.Classes.Contains("chat-open") && button.DataContext is SidebarEntry { Chat.Id: "a" });
            Assert.True(ownerRow.IsEffectivelyVisible && ownerRow.IsEffectivelyEnabled);
            field.CaretIndex = vm.Draft.Length;
            Click(window, resume, settle: false);
            Assert.True(vm.ChangingChat);
            Assert.False(vm.CanSend);
            Assert.Same(a, owner);
            Type(PhysicalKey.A, "a");
            var disabled = field.GetVisualAncestors().OfType<Control>().Where(control => !control.IsEnabled)
                .Select(control => $"{control.GetType().Name}#{control.Name}");
            output.WriteLine($"Pending Resume: locally disabled ancestors=[{string.Join(", ", disabled)}], " +
                $"field enabled={field.IsEffectivelyEnabled}, readOnly={field.IsReadOnly}, focused={field.IsFocused}, draft='{vm.Draft}'");
            Assert.Equal("saved draft:a", field.Text);
            Assert.Equal(field.Text, vm.Draft);
            Assert.Same(field, window.FocusManager?.GetFocusedElement());
            Assert.True(field.IsEffectivelyEnabled);
            Assert.False(field.IsReadOnly);

            Settle(window);
            Type(PhysicalKey.B, "b");
            Assert.Equal("saved draft:ab", field.Text);
            Assert.Equal(field.Text, vm.Draft);
            Assert.True(vm.ChangingChat);
            Assert.False(vm.CanSubmit);
            Assert.False(send.IsEffectivelyEnabled);
            Assert.False(ownerRow.IsEffectivelyEnabled);
            Assert.False(window.FindControl<TextBox>("ChatSearch")!.IsEffectivelyEnabled);
            Click(window, ownerRow, requireEnabled: false);
            Assert.Equal("b", vm.Selected?.Id);
            Assert.Same(field, window.FocusManager?.GetFocusedElement());
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.Equal("saved draft:ab", vm.Draft);
            Assert.Equal("b", vm.Selected?.Id);
            Assert.Empty(a.Sends);
            Assert.Empty(b.Sends);

            if (succeeds) completion.SetResult(b);
            else completion.SetException(new IOException("Ownership refused"));
            await FinishResume(vm, window);
            Assert.Same(field, window.FocusManager?.GetFocusedElement());
            Type(PhysicalKey.C, "c");

            Assert.Same(succeeds ? b : a, owner);
            Assert.Equal("b", vm.Selected?.Id);
            Assert.Equal(succeeds, vm.CanSend);
            Assert.Equal(!succeeds, vm.CanResumeChat);
            if (succeeds) Assert.Equal("b", Assert.Single(b.HistoryReads));
            else Assert.Empty(b.HistoryReads);
            Assert.Equal("saved draft:abc", field.Text);
            Assert.Equal(field.Text, vm.Draft);
            Assert.Empty(a.Sends);
            Assert.Empty(b.Sends);

            vm.Selected = vm.Chats.Single(chat => chat.Id == "a");
            Assert.Equal("owner draft", vm.Draft);
            await vm.HistoryLoaded.WaitAsync(TimeSpan.FromSeconds(5));

            void Type(PhysicalKey key, string text)
            {
                window.KeyPressQwerty(key, RawInputModifiers.None);
                window.KeyTextInput(text);
                window.KeyReleaseQwerty(key, RawInputModifiers.None);
            }
        }
        finally { window.Close(); app.Cancel(); }
    }

    [AvaloniaTheory]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    public async Task PendingResumeKeepsDraftFocusUnlessSuperseded(
        bool succeeds, bool moveFocus, bool switchSelection)
    {
        using var app = new CancellationTokenSource();
        using var a = new Session("a");
        using var b = new Session("b");
        var completion = new TaskCompletionSource<IAgentSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = new WorkspaceViewModel();
        SetInternal(vm, "AdoptChat", new Action<IAgentSession>(_ => { }));
        SetInternal(vm, "ResumeOwner", new Func<string, CancellationToken, Task<IAgentSession>>(
            (_, token) => completion.Task.WaitAsync(token)));
        await vm.LoadAsync(a, "fixture", app.Token);
        vm.Selected = new ChatSummary("b", "Saved B", "", "");
        await vm.HistoryLoaded.WaitAsync(TimeSpan.FromSeconds(5));

        var window = new MainWindow { Width = 1200, Height = 800, DataContext = vm };
        window.Show();
        try
        {
            Settle(window);
            var resume = Assert.Single(window.GetVisualDescendants().OfType<Button>(), button => button.Content is "Resume chat");
            var field = Assert.IsAssignableFrom<TextBox>(window.FindControl<ChatEditor>("Composer")?.Child);
            var toggle = Assert.IsType<ToggleButton>(window.FindControl<ToggleButton>("ProjectsToggle"));
            Click(window, resume);
            Assert.True(vm.ChangingChat);
            Assert.Same(field, window.FocusManager?.GetFocusedElement());
            if (moveFocus)
            {
                Click(window, toggle);
                Assert.Same(toggle, window.FocusManager?.GetFocusedElement());
            }
            if (switchSelection)
            {
                var saved = vm.Selected;
                vm.Selected = new ChatSummary("a", "Pinned A", "", "");
                Assert.Equal("a", vm.Selected?.Id);
                Assert.False(Assert.IsAssignableFrom<TextBox>(window.FindControl<ChatEditor>("Composer")?.Child).IsEffectivelyEnabled);
                vm.Selected = saved;
            }

            if (succeeds) completion.SetResult(b);
            else completion.SetException(new InvalidOperationException());
            await FinishResume(vm, window);

            Assert.Equal(!succeeds, vm.CanResumeChat);
            var focused = window.FocusManager?.GetFocusedElement();
            output.WriteLine($"After pending Resume: success={succeeds}, movedFocus={moveFocus}, " +
                $"switchedSelection={switchSelection}, focus={focused?.GetType().Name}, draftFocused={field.IsFocused}");
            if (moveFocus) Assert.Same(toggle, focused);
            else if (!switchSelection) Assert.Same(field, focused);
            else Assert.NotSame(field, focused);
        }
        finally { window.Close(); app.Cancel(); }
    }

    private static async Task FinishResume(WorkspaceViewModel vm, MainWindow window)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (vm.ChangingChat) await Task.Delay(10, timeout.Token);
        await vm.HistoryLoaded.WaitAsync(timeout.Token);
        Settle(window);
    }

    private static bool IsSend(Button button) => button.Content is string text &&
        text.StartsWith("Send  ", StringComparison.Ordinal);

    private static void SetInternal(WorkspaceViewModel vm, string name, object value) =>
        typeof(WorkspaceViewModel).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, value);

    private static void Settle(MainWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static void Click(MainWindow window, Control button, bool requireEnabled = true, bool settle = true)
    {
        Assert.True(button.IsEffectivelyVisible && (!requireEnabled || button.IsEffectivelyEnabled),
            $"'{(button as Button)?.Content ?? button.Name}' visible={button.IsEffectivelyVisible}, enabled={button.IsEffectivelyEnabled}");
        Assert.True(button.Bounds.Width > 0 && button.Bounds.Height > 0, $"Click target bounds: {button.Bounds}");
        var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window);
        Assert.NotNull(point);
        window.MouseMove(point.Value);
        window.MouseDown(point.Value, MouseButton.Left);
        window.MouseUp(point.Value, MouseButton.Left);
        if (settle) Settle(window);
    }

    private sealed class Session(string pin, bool failDispatch = false) : IAgentSession, ITurnSession
    {
        public string? PinnedConversation => pin;
        public List<string> HistoryReads { get; } = [];
        public List<(string ChatId, string Text)> Sends { get; } = [];

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("a", "Pinned A", "", ""), new("b", "Saved B", "", "")]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id,
            [EnumeratorCancellation] CancellationToken token)
        {
            HistoryReads.Add(id);
            await Task.Yield();
            if (id == "b")
                yield return new HistoryPage(false, [new() { Id = "b1", Role = "user", Content = "Earlier prompt" }]);
        }

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token)
        {
            Sends.Add((id, text));
            if (failDispatch) throw new IOException("private-error-token");
            return AsyncEnumerable.Repeat(new Agent.StreamProcessResponse
            {
                FinalResponse = new Agent.ProcessRequestResponse { Output = "Done" }
            }, 1);
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
