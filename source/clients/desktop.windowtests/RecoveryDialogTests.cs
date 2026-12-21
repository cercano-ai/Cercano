using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public class RecoveryDialogTests
{
    [AvaloniaTheory]
    [InlineData(PhysicalKey.Enter, false)]
    [InlineData(PhysicalKey.Escape, false)]
    [InlineData(PhysicalKey.N, false)]
    [InlineData(PhysicalKey.Y, true)]
    public async Task RequiresExplicitConsent(PhysicalKey key, bool expected)
    {
        var owner = new Window();
        owner.Show();
        try
        {
            var dialog = new RecoveryDialog(new("chat-id", "old-host", "epoch-id", "operation-id", "new-host"));
            var answer = dialog.ShowDialog<bool>(owner);
            dialog.UpdateLayout();
            var text = string.Join(" ", dialog.GetVisualDescendants().OfType<TextBlock>().Select(b => b.Text));
            foreach (var part in new[] { "chat-id", "old-host", "epoch-id", "operation-id", "new-host", "All conversations and tasks", "Unsaved output" })
                Assert.Contains(part, text);
            Assert.False(answer.IsCompleted);
            dialog.KeyPressQwerty(key, RawInputModifiers.None);
            Assert.Equal(expected, await answer.WaitAsync(TimeSpan.FromSeconds(3)));
        }
        finally { owner.Close(); }
    }
}
