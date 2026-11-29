using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;

namespace MyPersonalDrive.Views.Debug;

/// <summary>Every control class and icon in every state, rendered by the capture harness to review the material. Not shown by the app.</summary>
public partial class StyleGallery : UserControl
{
    public StyleGallery()
    {
        InitializeComponent();
        Loaded += (_, _) => ForceStates();
    }

    /// <summary>
    /// Pointer and focus cannot be reached in a headless render, so each control marks the state it
    /// stands for with a Tag ("hover", "pressed", "focus", "keyfocus") and this puts the matching
    /// pseudo-classes on it. The style selectors under test are the real ones; nothing here is a
    /// test-only code path in the styles.
    /// </summary>
    private void ForceStates()
    {
        Control? keyboardFocused = null;

        foreach (var node in this.GetLogicalDescendants())
        {
            if (node is not Control { Tag: string state } control)
            {
                continue;
            }

            var pseudo = (IPseudoClasses)control.Classes;
            switch (state)
            {
                case "hover":
                    pseudo.Set(":pointerover", true);
                    break;
                case "pressed":
                    pseudo.Set(":pointerover", true);
                    pseudo.Set(":pressed", true);
                    break;
                case "focus":
                    pseudo.Set(":focus", true);
                    pseudo.Set(":focus-visible", true);
                    break;
                case "keyfocus":
                    keyboardFocused = control;
                    break;
            }
        }

        // One real keyboard focus, so the focus ring (the adorner) is exercised once.
        if (keyboardFocused is not null)
        {
            Dispatcher.UIThread.Post(() =>
            {
                keyboardFocused.Focus(NavigationMethod.Tab);
                // The adorner is laid out against the control's bounds, which exist only after a layout pass.
                Dispatcher.UIThread.Post(() => AdornerLayer.GetAdornerLayer(keyboardFocused)?.InvalidateArrange(), DispatcherPriority.Background);
            });
        }
    }
}
