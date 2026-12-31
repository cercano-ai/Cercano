using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Dialogs are separate windows, so they must take the palette the user chose for the main window.
public sealed class DialogThemeTests
{
    public static TheoryData<string> Themes => new(Palette.Names);

    [AvaloniaTheory]
    [MemberData(nameof(Themes))]
    public void TakeoverUsesOwnerPalette(string theme) => Check(theme,
        owner => _ = new TakeoverDialog("chat-id").ShowDialog<bool>(owner),
        ("Cancel", "action-secondary"), ("Take over here", "action-primary"));

    [AvaloniaTheory]
    [MemberData(nameof(Themes))]
    public void RecoveryUsesOwnerPalette(string theme) => Check(theme,
        owner => _ = new RecoveryDialog(new RecoveryWarning("chat-id", "old", "1", "op", "new")).ShowDialog<bool>(owner),
        ("Cancel", "action-secondary"), ("Terminate old host and recover", "action-danger"));

    [AvaloniaTheory]
    [MemberData(nameof(Themes))]
    public void StopTaskUsesOwnerPalette(string theme) => Check(theme,
        owner => Invoke(owner, "ConfirmTaskStopAsync", new TaskStopTarget("parent", "task", "child", 1), CancellationToken.None),
        ("Cancel", "action-secondary"), ("Request stop", "action-danger"));

    [AvaloniaTheory]
    [MemberData(nameof(Themes))]
    public void RenameUsesOwnerPalette(string theme) => Check(theme,
        owner => Invoke(owner, "RenameChatAsync", new ChatSummary("id", "Title", "", ""), owner.DataContext!),
        ("Cancel", "action-secondary"), ("Rename", "action-primary"));

    [AvaloniaFact]
    public void CustomPaletteReachesDialogs()
    {
        var owner = new MainWindow { DataContext = new WorkspaceViewModel() };
        owner.Show();
        var dialog = new TakeoverDialog("chat-id");
        try
        {
            Palette.Apply(owner, "mine", new() { ["bg_deep"] = "#102030", ["primary"] = "#40C0FF" });
            _ = dialog.ShowDialog<bool>(owner);
            dialog.UpdateLayout();
            AssertPalette(owner, dialog, "custom");
            Assert.Equal(Color.Parse("#102030"), ((ISolidColorBrush)dialog.Background!).Color);
        }
        finally { dialog.Close(); owner.Close(); }
    }

    internal static void AssertPalette(Window owner, Window dialog, string theme)
    {
        Color Probe(Window window, object key) => window.TryFindResource(key, window.ActualThemeVariant, out var value)
            ? ((ISolidColorBrush)value!).Color : throw new Xunit.Sdk.XunitException($"[{theme}] missing {key}");
        foreach (var key in Palette.Dark.Keys)
            Assert.True(Probe(owner, key) == Probe(dialog, key), $"[{theme}] {key}: owner {Probe(owner, key)}, dialog {Probe(dialog, key)}");
        Assert.Equal(owner.ActualThemeVariant, dialog.ActualThemeVariant);
        Assert.Equal(Probe(owner, "Deep"), ((ISolidColorBrush)dialog.Background!).Color);
        Assert.Equal(Probe(owner, "Body"), ((ISolidColorBrush)dialog.Foreground!).Color);
    }

    private static void Check(string theme, Action<MainWindow> open, params (string Text, string Kind)[] buttons)
    {
        var owner = new MainWindow { DataContext = new WorkspaceViewModel() };
        owner.Show();
        try
        {
            Palette.Apply(owner, theme);
            open(owner);
            var dialog = Assert.Single(owner.OwnedWindows);
            dialog.UpdateLayout();
            AssertPalette(owner, dialog, theme);
            foreach (var (text, kind) in buttons)
            {
                var button = ActionButtonProbe.Find(dialog, text);
                button.IsEnabled = true; // Rename starts disabled; only its appearance is checked here.
                ActionButtonProbe.Check(dialog, button, kind);
            }
        }
        finally
        {
            foreach (var owned in owner.OwnedWindows.ToArray()) owned.Close();
            owner.Close();
        }
    }

    // These dialogs are built inside private MainWindow methods.
    private static void Invoke(MainWindow owner, string method, params object[] args) =>
        typeof(MainWindow).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(owner, args);
}
