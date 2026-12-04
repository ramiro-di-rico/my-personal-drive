using Avalonia.Controls;
using Avalonia.Styling;

namespace MyPersonalDrive.Views;

/// <summary>The window-level alert strip (docs/archive/PLAN-UX-ROUND-3.md X1): the status banner and its dismiss/action buttons.</summary>
public partial class AlertStrip : UserControl
{
    public AlertStrip()
    {
        InitializeComponent();
        ApplyThemeClass();
        ActualThemeVariantChanged += (_, _) => ApplyThemeClass();
    }

    /// <summary>
    /// Text on a soft background is TextPrimary in light and the status colour in dark (02 §2.4).
    /// A style cannot ask which theme is active and a per-theme alias of a brush cannot be declared
    /// without a hex, so the theme is a class on the panel the styles key off.
    /// </summary>
    private void ApplyThemeClass() => Root.Classes.Set("dark", ActualThemeVariant == ThemeVariant.Dark);
}
