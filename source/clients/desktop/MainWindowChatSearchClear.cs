using Avalonia.Input;
using Avalonia.Interactivity;

namespace Cercano.Desktop;

// The circled X inside the sidebar search field. Clearing goes through the TextBox's
// existing Query binding, so the normal sidebar list returns exactly as if the user had
// erased the text, and focus stays in the field for the next search.
public partial class MainWindow
{
    private void ClearChatSearch(object? sender, RoutedEventArgs e)
    {
        ChatSearch.Text = "";
        ChatSearch.Focus(NavigationMethod.Pointer);
        e.Handled = true;
    }
}
