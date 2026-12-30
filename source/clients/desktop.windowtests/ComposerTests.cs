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
            Assert.Equal(KeyModifiers.None, editor.SendGesture.KeyModifiers);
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
    public void ShiftEnterInsertsNewlineAndEnterDoesNotEditWhenOffline()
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
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.Shift);
            window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.Shift);
            Assert.Equal("first" + Environment.NewLine, vm.Draft);
            // Enter is the send gesture: offline it is handled and never edits the draft.
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.Equal("first" + Environment.NewLine, vm.Draft);
            Assert.True(field.CanUndo);
            field.Undo();
            Assert.Equal("first", vm.Draft);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void ControlCClearsOnlyTheFocusedDraft()
    {
        var vm = new WorkspaceViewModel();
        var window = new MainWindow { DataContext = vm };
        window.Show();
        try
        {
            var editor = window.FindControl<ChatEditor>("Composer")!;
            vm.Selected = new("other", "Other", "", "");
            vm.Draft = "other draft";
            vm.NewChat();
            var field = Assert.IsAssignableFrom<TextBox>(editor.Child);
            Assert.True(field.Focus());
            window.KeyTextInput("one");
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.Shift);
            window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.Shift);
            window.KeyTextInput("two");
            var multiline = "one" + Environment.NewLine + "two";

            // Other modifiers and unrelated keys never clear the draft.
            foreach (var (key, modifiers) in new[]
                     {
                         (PhysicalKey.C, RawInputModifiers.Meta), (PhysicalKey.C, RawInputModifiers.Control | RawInputModifiers.Shift),
                         (PhysicalKey.C, RawInputModifiers.Control | RawInputModifiers.Alt), (PhysicalKey.X, RawInputModifiers.Control),
                         (PhysicalKey.ArrowLeft, RawInputModifiers.None),
                     })
            {
                window.KeyPressQwerty(key, modifiers);
                window.KeyReleaseQwerty(key, modifiers);
                Assert.Equal(multiline, vm.Draft);
            }

            field.SelectionStart = 0;
            field.SelectionEnd = 3;
            window.KeyPressQwerty(PhysicalKey.C, RawInputModifiers.Control);
            window.KeyReleaseQwerty(PhysicalKey.C, RawInputModifiers.Control);
            if (OperatingSystem.IsMacOS()) Assert.Equal("", vm.Draft);
            else
            {
                // Ctrl+C is the system copy chord here: a selection is copied, not cleared.
                Assert.Equal(multiline, vm.Draft);
                field.SelectionStart = field.SelectionEnd = 0;
                window.KeyPressQwerty(PhysicalKey.C, RawInputModifiers.Control);
                window.KeyReleaseQwerty(PhysicalKey.C, RawInputModifiers.Control);
                Assert.Equal("", vm.Draft);
            }
            Assert.Equal("", field.Text);
            Assert.True(field.IsFocused);
            field.Undo();
            Assert.Equal(multiline, vm.Draft);

            vm.Selected = new("other", "Other", "", "");
            Assert.Equal("other draft", vm.Draft);
        }
        finally { window.Close(); }
    }
}
