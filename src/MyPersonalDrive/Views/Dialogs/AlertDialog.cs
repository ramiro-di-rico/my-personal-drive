using Avalonia.Controls;
using MyPersonalDrive.Services.Localization;

namespace MyPersonalDrive.Views.Dialogs;

/// <summary>
/// A blocking, single-button notice — for a rejection the user has to actually see.
/// Extracted from MainWindow's code-behind (docs/archive/PLAN-UX-ROUND-4.md Z6), which held seventeen
/// dialogs and about eleven hundred lines of them.
/// </summary>
public static class AlertDialog
{
    private static Localizer Loc => Localizer.Instance;

    /// <summary>
    /// A blocking, single-button notice — for a rejection the user has to actually see, not a
    /// <c>StatusMessage</c> line that can change again (or scroll away) before anyone reads it.
    /// Mirrors <see cref="AskAsync"/>'s shape with the "Cancel" button dropped: there's nothing to
    /// decide here, only something to acknowledge (docs/PLAN-CLOUD-PROVIDERS.md P10 Appendix A2 —
    /// a rejected sync-pair-direction change looked indistinguishable from a silently-failed save).
    /// </summary>
    public static async Task ShowAsync(Window owner, string message)
    {
        var ok = DialogParts.Primary(DialogParts.Button(Loc.T(StringKeys.Common.Ok), 100));
        ok.IsCancel = true;
        ok.IsDefault = true;

        // A rejection: the error glyph beside the title, so the notice never rests on colour alone.
        var dialog = DialogParts.Window(
            Loc.T(StringKeys.Dialog.AlertTitle),
            480,
            height: null,
            DialogParts.Stack(
                16,
                DialogParts.Heading(Loc.T(StringKeys.Dialog.AlertTitle), DialogParts.Tone.Error),
                DialogParts.Text(message),
                DialogParts.Buttons(ok)));

        ok.Click += (_, _) => dialog.Close();

        await dialog.ShowDialog(owner);
    }
}
