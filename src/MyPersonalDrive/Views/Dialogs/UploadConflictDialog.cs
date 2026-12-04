using Avalonia.Controls;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Localization;

namespace MyPersonalDrive.Views.Dialogs;

/// <summary>
/// What to do about files that already exist at the upload target: overwrite, skip, or cancel.
/// Extracted from MainWindow's code-behind (docs/archive/PLAN-UX-ROUND-4.md Z6), which held seventeen
/// dialogs and about eleven hundred lines of them.
/// </summary>
public static class UploadConflictDialog
{
    private static Localizer Loc => Localizer.Instance;

    private static Button Choice(string label, UploadConflictStrategy strategy)
    {
        var button = DialogParts.Button(label);
        button.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        button.Tag = strategy;
        return button;
    }

    public static async Task<UploadConflictStrategy> ShowAsync(Window owner, IReadOnlyList<string> conflictingFiles)
    {
        var filesList = string.Join("\n", conflictingFiles.Take(10).Select(f => "- " + f));
        if (conflictingFiles.Count > 10)
        {
            filesList += Loc.Plural(StringKeys.Common.More, conflictingFiles.Count - 10);
        }

        // Three outcomes with sentence-long labels do not fit one right-aligned row, so they stay a
        // stacked list of choices; Cancel closes the window from the footer, right-aligned. Keeping
        // both is the one outcome that loses nothing, so it takes the accent.
        var keepBoth = DialogParts.Primary(Choice(Loc.T(StringKeys.Dialog.UploadConflictKeepBoth), UploadConflictStrategy.KeepBoth));
        var replace = Choice(Loc.T(StringKeys.Dialog.UploadConflictReplace), UploadConflictStrategy.Replace);
        var skip = Choice(Loc.T(StringKeys.Dialog.UploadConflictSkip), UploadConflictStrategy.Skip);
        var cancel = DialogParts.Button(Loc.T(StringKeys.Common.Cancel), 90);
        cancel.Tag = UploadConflictStrategy.None;

        var fileList = DialogParts.Well(new ScrollViewer
        {
            MaxHeight = 180,
            Content = DialogParts.Text(filesList, "mono"),
        });

        var dialog = DialogParts.Window(
            Loc.T(StringKeys.Dialog.UploadConflictTitle),
            520,
            height: null,
            DialogParts.Stack(
                12,
                DialogParts.ConflictHeading(Loc.T(StringKeys.Dialog.UploadConflictIntro)),
                fileList,
                DialogParts.Text(Loc.T(StringKeys.Dialog.UploadConflictQuestion), "label"),
                DialogParts.Stack(8, keepBoth, replace, skip),
                DialogParts.Buttons(cancel)));

        var result = UploadConflictStrategy.None;
        foreach (var button in new[] { keepBoth, replace, skip, cancel })
        {
            button.Click += (_, _) =>
            {
                result = (UploadConflictStrategy)button.Tag!;
                dialog.Close();
            };
        }

        await dialog.ShowDialog(owner);
        return result;
    }
}
