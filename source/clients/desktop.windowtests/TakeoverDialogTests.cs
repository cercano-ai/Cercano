using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public class TakeoverDialogTests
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
            var dialog = new TakeoverDialog("chat-id");
            var answer = dialog.ShowDialog<bool>(owner);
            dialog.UpdateLayout();
            Assert.Equal("This conversation is open in another client. Take over here?", dialog.Title);
            var text = string.Join(" ", dialog.GetVisualDescendants().OfType<TextBlock>().Select(b => b.Text));
            foreach (var part in new[] { "chat-id", "The previous client will lose control", "Running work will continue on its current host", "Attached viewers disconnect" })
                Assert.Contains(part, text);
            Assert.False(answer.IsCompleted);
            dialog.KeyPressQwerty(key, RawInputModifiers.None);
            Assert.Equal(expected, await answer.WaitAsync(TimeSpan.FromSeconds(3)));
        }
        finally { owner.Close(); }
    }
}
