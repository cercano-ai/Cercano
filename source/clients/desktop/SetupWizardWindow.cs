using System;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Cercano.Desktop;

/// <summary>
/// Dedicated owned setup wizard window, opened by /setup and "Processing
/// setup…". One instance per owner window: reopening focuses the existing
/// wizard so progress (and an interrupted run) is never forked. Routing
/// settings remain independently available in Settings. Nothing here writes
/// configuration directly — every write goes through the agent session.
/// </summary>
internal sealed class SetupWizardWindow : Window
{
    private readonly SetupWizardFlow flow;
    private readonly ISetupWizardSession session;
    private readonly CancellationTokenSource lifetime = new();
    private bool accountBusy;
    private TextBox? keyField;
    private TextBox? loginCode;
    private Action? commitQualityChoices;
    private readonly TextBlock stepTitle = new();
    private readonly TextBlock stepText = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 520 };
    private readonly StackPanel choices = new() { Spacing = 8, MaxWidth = 520 };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 520 };
    private readonly Button backButton = new Button { Content = "Back" }.As(ActionKind.Secondary);
    private readonly Button nextButton = new Button { Content = "Next" }.As(ActionKind.Primary);
    private readonly Button applyButton = new Button { Content = "Apply setup", IsVisible = false }.As(ActionKind.Primary);
    private readonly Button cancelButton = new Button { Content = "Cancel" }.As(ActionKind.Secondary);

    public SetupWizardWindow(ISetupWizardSession session, SetupWizardFlow flow)
    {
        this.session = session;
        this.flow = flow;
        Title = "Cercano setup";
        Width = 640;
        Height = 560;
        MinWidth = 520;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        backButton.Click += (_, _) => Back();
        nextButton.Click += async (_, _) => await NextAsync();
        applyButton.Click += async (_, _) => await ApplyAsync();
        cancelButton.Click += (_, _) => AbandonAndClose();

        var body = new StackPanel { Spacing = 12, Margin = new Thickness(24) };
        body.Children.Add(stepTitle);
        body.Children.Add(stepText);
        body.Children.Add(choices);
        body.Children.Add(status);
        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        footer.Children.Add(backButton);
        footer.Children.Add(nextButton);
        footer.Children.Add(applyButton);
        footer.Children.Add(cancelButton);
        var root = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(new ScrollViewer { Content = body });
        Content = root;
        Render();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (Owner is { } owner) owner.Activated += OwnerActivated;
    }

    protected override void OnClosed(EventArgs e)
    {
        if (Owner is { } owner) owner.Activated -= OwnerActivated;
        ClearKey();
        ClearLoginCode();
        lifetime.Cancel();
        base.OnClosed(e);
    }

    private void OwnerActivated(object? sender, EventArgs e)
    {
        if (IsVisible && !accountBusy && commitQualityChoices is null) Render();
    }

    private void ClearLoginCode()
    {
        if (loginCode != null) loginCode.Text = "";
        loginCode = null;
    }

    private void ClearKey()
    {
        if (keyField != null) keyField.Text = "";
        keyField = null;
    }

    private void Render()
    {
        ClearKey();
        commitQualityChoices = null;
        choices.IsEnabled = nextButton.IsEnabled = !accountBusy;
        var step = flow.State.Step;
        stepTitle.Text = flow.Resumed
            ? $"Setup — resuming ({step})"
            : $"Setup — {step}";
        stepText.Text = StepDescription(step);
        status.Text = flow.Status;
        choices.Children.Clear();
        backButton.IsEnabled = !accountBusy && step != SetupWizardState.StepResources;
        nextButton.IsVisible = step is not (SetupWizardState.StepPreference or SetupWizardState.StepDone);
        applyButton.IsVisible = step == SetupWizardState.StepDone;

        switch (step)
        {
            case SetupWizardState.StepResources:
            case SetupWizardState.StepCloud:
                RenderAccounts();
                break;
            case SetupWizardState.StepPreference:
                RenderPreferences();
                break;
            case SetupWizardState.StepOpen:
                RenderOpenModels();
                break;
            case SetupWizardState.StepDone:
                RenderReview();
                break;
        }
    }

    private static string StepDescription(string step) => step switch
    {
        SetupWizardState.StepResources or SetupWizardState.StepCloud => "Choose the cloud account to use, or add one. Connected accounts stay connected even if you cancel.",
        SetupWizardState.StepPreference => "Choose how work is processed: cloud, local helpers, or a mix.",
        SetupWizardState.StepOpen => "Local helper models (auto-suggested from the runtime catalog).",
        SetupWizardState.StepDone => "Review before anything is applied.",
        _ => "",
    };

    private void RenderAccounts()
    {
        foreach (var account in flow.Profiles.Where(p => p.HasKey))
        {
            var accountName = account.Name;
            var button = new Button
            {
                Content = $"Use {flow.AccountLabel(accountName)}" + (accountName == flow.ActiveProfile ? " (active)" : ""),
                Tag = accountName,
            }.As(ActionKind.Secondary);
            button.Click += (_, _) =>
            {
                flow.SelectExistingAccount(accountName);
                flow.Status = "";
                Render();
            };
            choices.Children.Add(button);
        }
        if (choices.Children.Count == 0)
            stepText.Text = "No connected cloud accounts yet. Connected accounts stay connected even if you cancel.";
        var claude = new Button { Content = "Add account (Claude sign-in)", IsEnabled = session.CanLogin && !session.IsPinned }.As(ActionKind.Secondary);
        claude.Click += async (_, _) => await RunLoginAsync(claude: true);
        var chatgpt = new Button { Content = "Add account (ChatGPT sign-in)", IsEnabled = session.CanLogin && !session.IsPinned }.As(ActionKind.Secondary);
        chatgpt.Click += async (_, _) => await RunLoginAsync(claude: false);
        choices.Children.Add(claude);
        choices.Children.Add(chatgpt);
        RenderQualityChoices();
        if (!flow.CanConnectKey || accountBusy) return;

        var providers = flow.KeyProviders;
        var picker = new ComboBox
        {
            PlaceholderText = "Choose API key provider",
            ItemsSource = providers.Select(p => p.Label.Length == 0 ? p.Id : p.Label).Append("Custom endpoint").ToArray(),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var name = new TextBox { PlaceholderText = "Custom account name" };
        var endpoint = new TextBox { PlaceholderText = "Base URL (HTTP or HTTPS)", IsUndoEnabled = false };
        var flavor = new ComboBox { ItemsSource = new[] { "chat_completions", "messages" }, SelectedIndex = 0 };
        var backends = new[] { "Auto", "openai", "gemini", "groq" };
        var backend = new ComboBox { ItemsSource = backends, SelectedIndex = 0 };
        var custom = new StackPanel { IsVisible = false, Spacing = 8, Children = { name, endpoint, flavor, backend } };
        var field = new TextBox
        {
            PlaceholderText = "API key", PasswordChar = '•', IsUndoEnabled = false, IsEnabled = false,
        };
        keyField = field;
        var connect = new Button { Content = "Connect", IsEnabled = false }.As(ActionKind.Primary);
        void UpdateConnect() => connect.IsEnabled = field.IsEnabled && !string.IsNullOrWhiteSpace(field.Text) &&
            (!custom.IsVisible || (!string.IsNullOrWhiteSpace(name.Text) &&
                SetupWizardFlow.IsCustomEndpoint(endpoint.Text?.Trim() ?? "")));
        picker.SelectionChanged += (_, _) =>
        {
            field.Text = "";
            var isCustom = picker.SelectedIndex == providers.Count;
            if (isCustom && !choices.Children.Contains(custom)) choices.Children.Insert(choices.Children.IndexOf(field), custom);
            if (!isCustom)
            {
                endpoint.Text = "";
                choices.Children.Remove(custom);
            }
            custom.IsVisible = isCustom;
            field.IsEnabled = picker.SelectedIndex >= 0;
            UpdateConnect();
        };
        flavor.SelectionChanged += (_, _) => backend.IsVisible = flavor.SelectedIndex == 0;
        name.TextChanging += (_, _) => UpdateConnect();
        endpoint.TextChanging += (_, _) => UpdateConnect();
        field.TextChanging += (_, _) => UpdateConnect();
        connect.Click += async (_, _) =>
        {
            if (accountBusy || keyField != field || picker.SelectedIndex < 0 || !connect.IsEnabled) return;
            var index = picker.SelectedIndex;
            var key = field.Text ?? "";
            ClearKey();
            accountBusy = true;
            flow.Status = "Connecting…";
            Render();
            try
            {
                if (index == providers.Count)
                    await flow.ConnectCustomKeyAsync(name.Text?.Trim() ?? "", endpoint.Text?.Trim() ?? "",
                        (string)flavor.SelectedItem!, backend.IsVisible && backend.SelectedIndex > 0 ? backends[backend.SelectedIndex] : "",
                        key, lifetime.Token);
                else
                    await flow.ConnectKeyAsync(providers[index].Id, key, lifetime.Token);
            }
            finally
            {
                accountBusy = false;
                if (!lifetime.IsCancellationRequested) Render();
            }
        };
        choices.Children.Add(new TextBlock
        {
            Text = "Connect sends the key to the chosen provider, creates an account, and activates it immediately. Only use endpoints you trust. The account stays connected if you cancel.",
            TextWrapping = TextWrapping.Wrap,
        });
        choices.Children.Add(picker);
        choices.Children.Add(field);
        choices.Children.Add(connect);
    }

    private void RenderQualityChoices()
    {
        var profile = flow.Profiles.FirstOrDefault(p => p.Name == flow.State.CloudProfile && p.HasKey);
        if (profile is null || !session.CanLogin || session.IsPinned ||
            profile.Flavor is not ("chat_completions" or "messages" or "responses")) return;
        var edit = new Button { Content = "Edit provider quality models" }.As(ActionKind.Secondary);
        choices.Children.Add(edit);
        edit.Click += (_, _) =>
        {
            edit.IsEnabled = false;
            var editor = new StackPanel { Spacing = 8 };
            choices.Children.Insert(choices.Children.IndexOf(edit) + 1, editor);
            PopulateQualityEditor(editor, profile);
        };
    }

    private void PopulateQualityEditor(StackPanel editor, global::Agent.CloudProfileInfo profile)
    {
        editor.Children.Add(new TextBlock { Text = "Provider model IDs by quality (blank inherits; saved on Apply)", TextWrapping = TextWrapping.Wrap });
        foreach (var (tier, quality) in new[] { ("most_capable", "premium"), ("everyday", "standard"), ("fast_light", "economy") })
        {
            var current = flow.QualityOverride(profile, tier);
            var field = new TextBox { Text = current, PlaceholderText = quality };
            var recommendation = profile.RecommendedQualityModels.GetValueOrDefault(quality, "");
            editor.Children.Add(new TextBlock { Text = recommendation.Length > 0 ? $"{quality} (default: {recommendation})" : quality, TextWrapping = TextWrapping.Wrap });
            editor.Children.Add(field);
            commitQualityChoices += () =>
            {
                var value = field.Text?.Trim() ?? "";
                if (value == current) return;
                flow.PickCloudModel(tier, value);
                if (tier == "fast_light") flow.PickCloudModel("fast_light_text", value);
            };
        }
    }

    private async Task RunLoginAsync(bool claude)
    {
        if (!session.CanLogin || session.IsPinned) { flow.Status = "Sign-in is unavailable for this session."; Render(); return; }
        if (accountBusy) return;
        accountBusy = true;
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = attempt.Token;
        var profile = $"cercano-{(claude ? "claude" : "chatgpt")}";
        try
        {
            flow.Status = "Starting sign-in…";
            Render();
            ShowLoginStep(null);
            await foreach (var step in session.LoginAsync(claude, profile, setActive: true, token))
            {
                if (token.IsCancellationRequested) return;
                if (step.Done)
                {
                    ClearLoginCode();
                    choices.IsEnabled = false;
                    flow.Status = step.Ok ? "Sign-in confirmed. Refreshing accounts…" : "Sign-in was not confirmed.";
                    status.Text = flow.Status;
                    if (step.Ok)
                    {
                        await flow.DiscoverAsync(token);
                        if (token.IsCancellationRequested) return;
                        if (flow.Profiles.Any(p => p.Name == profile && p.HasKey))
                        {
                            flow.SelectExistingAccount(profile);
                            flow.Status = "Sign-in confirmed.";
                        }
                        else flow.Status = "Sign-in confirmed, but the account could not be refreshed.";
                    }
                    return;
                }
                if (step.Url.Length > 0 || step.ManualUrl.Length > 0) ShowLoginStep(step);
            }
            flow.Status = "Sign-in was not confirmed.";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { flow.Status = "Sign-in canceled."; }
        catch (Exception ex) when (ex is InvalidOperationException or Grpc.Core.RpcException or TimeoutException)
        {
            flow.Status = "Could not complete cloud sign-in.";
        }
        finally
        {
            ClearLoginCode();
            choices.Children.Clear();
            accountBusy = false;
            if (!lifetime.IsCancellationRequested)
            {
                if (token.IsCancellationRequested) flow.Status = "Sign-in canceled.";
                Render();
            }
        }

        void ShowLoginStep(LoginStep? step)
        {
            ClearLoginCode();
            choices.Children.Clear();
            choices.IsEnabled = true;
            var cancel = new Button { Content = "Cancel sign-in" }.As(ActionKind.Secondary);
            cancel.Click += (_, _) => { ClearLoginCode(); choices.IsEnabled = false; attempt.Cancel(); };
            choices.Children.Add(cancel);
            if (step is null) return;
            status.Text = "Finish sign-in in the browser.";
            AddPage(ProviderPage(step.Url, claude), "Open sign-in page");
            if (!claude && step.UserCode.Length > 0)
                choices.Children.Add(new SelectableTextBlock { Text = step.UserCode });
            var manual = claude ? ProviderPage(step.ManualUrl, true) : null;
            if (manual is null || step.LoginId.Length == 0) return;
            AddPage(manual, "Open manual sign-in page (paste the returned code below)");
            var code = new TextBox { PlaceholderText = "Sign-in code", PasswordChar = '•', IsUndoEnabled = false };
            loginCode = code;
            var submit = new Button { Content = "Submit code", IsEnabled = false }.As(ActionKind.Primary);
            code.TextChanging += (_, _) => submit.IsEnabled = !string.IsNullOrWhiteSpace(code.Text);
            submit.Click += async (_, _) =>
            {
                if (loginCode != code || !code.IsEnabled || token.IsCancellationRequested || !session.CanLogin || session.IsPinned ||
                    string.IsNullOrWhiteSpace(code.Text)) return;
                code.IsEnabled = submit.IsEnabled = false;
                var value = code.Text.Trim();
                code.Text = "";
                bool accepted = false;
                try { accepted = await session.SubmitLoginCodeAsync(step.LoginId, value, token); }
                catch (Exception ex) when (ex is InvalidOperationException or Grpc.Core.RpcException or TimeoutException or OperationCanceledException) { }
                if (loginCode != code || token.IsCancellationRequested) return;
                code.IsEnabled = !accepted;
                status.Text = accepted ? "Code submitted. Waiting for confirmation…" : "Code not accepted. Try again.";
            };
            choices.Children.Add(code);
            choices.Children.Add(submit);
        }

        void AddPage(Uri? page, string label)
        {
            if (page is null) return;
            var open = new Button { Content = label }.As(ActionKind.Secondary);
            open.Click += async (_, _) =>
            {
                if (token.IsCancellationRequested) return;
                try { if (await Launcher.LaunchUriAsync(page)) return; }
                catch (Exception) { /* Launcher errors can contain the grant URL. */ }
                if (accountBusy && !token.IsCancellationRequested) status.Text = "Could not open the browser. Copy the link below.";
            };
            choices.Children.Add(open);
            choices.Children.Add(new SelectableTextBlock { Text = page.AbsoluteUri, TextWrapping = TextWrapping.Wrap });
        }
    }

    private static Uri? ProviderPage(string url, bool claude)
    {
        var expected = claude ? "https://claude.ai/oauth/authorize" : "https://auth.openai.com/codex/device";
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.UserInfo.Length == 0 &&
            uri.GetLeftPart(UriPartial.Path) == expected && uri.Fragment.Length == 0 && !url.Any(char.IsControl) ? uri : null;
    }

    private void RenderPreferences()
    {
        var accounts = flow.Profiles.Where(p => p.HasKey).ToList();
        if (accounts.Count > 0)
        {
            var cloud = new Button { Content = "Cloud processing" }.As(ActionKind.Secondary);
            cloud.Click += (_, _) =>
            {
                flow.ChoosePreference("cloud_open", useLocal: false, secondary: "");
                Render();
            };
            choices.Children.Add(cloud);
            var names = flow.BalancedSecondaryAccounts().ToArray();
            var selected = flow.InitialBalancedSecondary(names);
            var secondary = new ComboBox
            {
                Tag = "secondary",
                ItemsSource = new[] { "None (use primary)" }.Concat(names.Select(flow.AccountLabel)).ToArray(),
                SelectedIndex = Array.IndexOf(names, selected) + 1,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            if (names.Length > 0)
            {
                choices.Children.Add(new TextBlock { Text = "Secondary cloud account for Cloud + local helpers" });
                choices.Children.Add(secondary);
            }
            var balanced = new Button { Content = "Cloud + local helpers" }.As(ActionKind.Secondary);
            balanced.Click += (_, _) =>
            {
                flow.ChoosePreference("balanced", useLocal: true,
                    secondary: secondary.SelectedIndex > 0 ? names[secondary.SelectedIndex - 1] : "");
                Render();
            };
            choices.Children.Add(balanced);
        }
        var localBlock = flow.LocalResourceBlock();
        var local = new Button { Content = "Local only", IsEnabled = localBlock.Length == 0 }.As(ActionKind.Secondary);
        local.Click += (_, _) =>
        {
            flow.ChoosePreference("local", useLocal: true, secondary: "");
            Render();
        };
        choices.Children.Add(local);
        if (localBlock.Length > 0)
            stepText.Text = localBlock + " Cloud processing stays available.";
    }

    private void RenderOpenModels()
    {
        foreach (var tier in SetupWizardFlow.OpenTierOrder)
        {
            const string defaultOption = "No model change";
            var current = flow.OpenPickValue(tier);
            var candidates = flow.OpenModelCandidates(tier).ToArray();
            var match = candidates.FirstOrDefault(m => m.Id == current || SetupWizardFlow.ModelName(m) == current);
            var selected = match is null ? current : SetupWizardFlow.ModelName(match);
            var names = candidates.Select(SetupWizardFlow.ModelName).Distinct().ToList();
            // Keep a configured or resumed value visible even if it isn't in the catalog.
            if (selected.Length > 0 && !names.Contains(selected)) names.Insert(0, selected);
            var picker = new ComboBox
            {
                Tag = tier,
                ItemsSource = new[] { defaultOption }.Concat(names).ToArray(),
                SelectedIndex = selected.Length == 0 ? 0 : names.IndexOf(selected) + 1,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            picker.SelectionChanged += (_, _) =>
            {
                if (picker.SelectedIndex == 0) flow.PickOpenModel(tier, "");
                else if (picker.SelectedItem is string model)
                    flow.PickOpenModel(tier, model == selected ? current : model);
            };
            choices.Children.Add(new TextBlock { Text = SetupWizardFlow.Label(tier) });
            choices.Children.Add(picker);
        }
    }

    private void RenderReview()
    {
        stepText.Text = flow.ReviewText();
        var replace = new CheckBox
        {
            Content = "Apply template task assignments",
            IsChecked = flow.State.ReplaceTaskOverrides,
        };
        replace.Click += (_, _) =>
        {
            flow.State.ReplaceTaskOverrides = replace.IsChecked == true;
            flow.Persist();
            Render();
        };
        choices.Children.Add(replace);
    }

    private void Back()
    {
        if (!flow.Back())
            Close(); // First screen: keep progress for resume and close.
        Render();
    }

    private async Task NextAsync()
    {
        commitQualityChoices?.Invoke();
        if (flow.State.Step == SetupWizardState.StepOpen)
            flow.AutofillTiers();
        if (!flow.Next()) { Render(); return; }
        if (flow.State.Step == SetupWizardState.StepDone)
        {
            // Direct entry to review from a chosen preference is fine.
        }
        Render();
    }

    private async Task ApplyAsync()
    {
        applyButton.IsEnabled = false;
        cancelButton.IsEnabled = false;
        try
        {
            if (await flow.ApplyAsync(lifetime.Token))
            {
                flow.Status = "Setup applied.";
                Close();
                return;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Grpc.Core.RpcException or TimeoutException)
        {
            flow.Status = "Setup could not be applied. Progress was kept for retry.";
        }
        finally
        {
            applyButton.IsEnabled = true;
            cancelButton.IsEnabled = true;
        }
        Render();
    }

    private void AbandonAndClose()
    {
        flow.Abandon();
        Close();
    }
}
