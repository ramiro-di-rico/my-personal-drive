using Avalonia.Controls;
using MyPersonalDrive.Services.Localization;

namespace MyPersonalDrive.Views.Dialogs;

/// <summary>
/// The blocking yes/no every destructive action goes through. Cancel is the default button.
/// Extracted from MainWindow's code-behind (docs/archive/PLAN-UX-ROUND-4.md Z6), which held seventeen
/// dialogs and about eleven hundred lines of them.
/// </summary>
public static class ConfirmDialog
{
    private static Localizer Loc => Localizer.Instance;

    /// <summary>
    /// A plain yes/no. "Cancel" is the default button, not "Continue": every question routed here is
    /// a warning about doing something big, so the safe answer should be the one a stray Enter picks.
    /// </summary>
    public static async Task<bool> ShowAsync(Window owner, string question)
    {
        // The destructive answer takes the primary slot (the last one, in the accent) and keeps its
        // wording; the safe answer stays the default button, so a stray Enter still picks it.
        var yes = DialogParts.Primary(DialogParts.Button(Loc.T(StringKeys.Common.Continue), 100));
        var no = DialogParts.Button(Loc.T(StringKeys.Common.Cancel), 100);
        no.IsCancel = true;
        no.IsDefault = true;

        var dialog = DialogParts.Window(
            Loc.T(StringKeys.Dialog.ConfirmTitle),
            480,
            height: null,
            DialogParts.Stack(
                16,
                DialogParts.Heading(Loc.T(StringKeys.Dialog.ConfirmTitle), DialogParts.Tone.Warning),
                DialogParts.Text(question),
                DialogParts.Buttons(no, yes)));

        var confirmed = false;
        yes.Click += (_, _) =>
        {
            confirmed = true;
            dialog.Close();
        };
        no.Click += (_, _) => dialog.Close();

        await dialog.ShowDialog(owner);
        return confirmed;
    }
}
