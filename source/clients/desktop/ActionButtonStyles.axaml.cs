using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;

namespace Cercano.Desktop;

/// <summary>App-wide action button styles; see ActionButtonStyles.axaml.</summary>
public sealed partial class ActionButtonStyles : Styles
{
    public ActionButtonStyles() => AvaloniaXamlLoader.Load(this);
}

internal enum ActionKind { Secondary, Primary, Danger }

internal static class ActionButtonExtensions
{
    /// <summary>Applies one shared action style, replacing any earlier one.</summary>
    internal static Button As(this Button button, ActionKind kind)
    {
        button.Classes.Set("action-primary", kind == ActionKind.Primary);
        button.Classes.Set("action-secondary", kind == ActionKind.Secondary);
        button.Classes.Set("action-danger", kind == ActionKind.Danger);
        return button;
    }
}
