using Avalonia.Headless;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public class ComposerTests
{
    [AvaloniaFact]
    public void ChatSwitchKeepsSelectionAndIsolatesLateEdits()
    {
        var vm = new WorkspaceViewModel();
        var window = new MainWindow { DataContext = vm };
        window.Show();
        try
        {
            var editor = window.FindControl<ChatEditor>("Composer")!;
            Assert.Equal(Key.Enter, editor.SendGesture!.Key);
            Assert.Equal(OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control, editor.SendGesture.KeyModifiers);
            var first = Assert.IsAssignableFrom<TextBox>(editor.Child);
            first.Focus();
            first.Text = "two\nlines";
            first.SelectionStart = 4;
            first.SelectionEnd = 9;
            vm.Selected = new("other", "Other", "", "");
            var second = Assert.IsAssignableFrom<TextBox>(editor.Child);
            Assert.NotSame(first, second);
            second.Text = "other draft";
            vm.NewChat();
            Assert.Same(first, editor.Child);
            Assert.Equal("lines", first.SelectedText);
            second.Text = "late edit";
            Assert.Equal("two\nlines", vm.Draft);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void EnterInsertsNewlineAndSendGestureDoesNotEditWhenOffline()
    {
        var vm = new WorkspaceViewModel();
        var window = new MainWindow { DataContext = vm };
        window.Show();
        try
        {
            var editor = window.FindControl<ChatEditor>("Composer")!;
            var field = Assert.IsAssignableFrom<TextBox>(editor.Child);
            Assert.True(field.Focus());
            window.KeyTextInput("first");
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.Equal("first" + Environment.NewLine, vm.Draft);
            var modifier = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
            window.KeyPressQwerty(PhysicalKey.Enter, modifier);
            window.KeyReleaseQwerty(PhysicalKey.Enter, modifier);
            Assert.Equal("first" + Environment.NewLine, vm.Draft);
            Assert.True(field.CanUndo);
            field.Undo();
            Assert.Equal("first", vm.Draft);
        }
        finally { window.Close(); }
    }
}
