using Avalonia.Controls;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Localization;
using MyPersonalDrive.Services.Sync;
using MyPersonalDrive.ViewModels.Sync;

namespace MyPersonalDrive.Views.Dialogs;

/// <summary>
/// Per-file conflict resolution — the flow U6 later copied for failures.
/// Extracted from MainWindow's code-behind (docs/archive/PLAN-UX-ROUND-4.md Z6).
/// </summary>
public static class SyncConflictsDialog
{
    private static Localizer Loc => Localizer.Instance;

    /// <summary>
    /// §5.6's per-file resolution panel. Every file starts on "Decide later" rather than a default
    /// action: these are the cases the engine refused to guess at, so the dialog must not guess
    /// either. Closing without choosing anything therefore changes nothing.
    /// </summary>
    public static async Task<IReadOnlyDictionary<long, ConflictResolution>> ShowAsync(Window owner, IReadOnlyList<QueuedSyncAction> conflicts)
    {
        var chosen = new Dictionary<long, ConflictResolution>();
        var rows = new StackPanel { Spacing = 12, Margin = new Avalonia.Thickness(0, 0, 12, 0) };

        foreach (var conflict in conflicts)
        {
            var selector = new ComboBox
            {
                Width = 260,
                ItemsSource = new[]
                {
                    Loc.T(StringKeys.Dialog.ConflictsChoiceLater),
                    Loc.T(StringKeys.Dialog.ConflictsChoiceKeepBoth),
                    Loc.T(StringKeys.Dialog.ConflictsChoiceKeepLocal),
                    Loc.T(StringKeys.Dialog.ConflictsChoiceKeepRemote),
                },
                SelectedIndex = 0,
            };

            var id = conflict.Id;
            selector.SelectionChanged += (_, _) =>
            {
                switch (selector.SelectedIndex)
                {
                    case 1: chosen[id] = ConflictResolution.KeepBoth; break;
                    case 2: chosen[id] = ConflictResolution.KeepLocal; break;
                    case 3: chosen[id] = ConflictResolution.KeepRemote; break;
                    default: chosen.Remove(id); break;
                }
            };

            rows.Children.Add(DialogParts.Row(DialogParts.Stack(
                4,
                DialogParts.Text(conflict.RelativePath, "label"),
                DialogParts.Text(DescribeReason(conflict.LastError), "caption"),
                selector)));
        }

        var applyButton = DialogParts.Primary(DialogParts.Button(Loc.T(StringKeys.Common.Apply), 100));
        applyButton.IsDefault = true;
        var cancelButton = DialogParts.Button(Loc.T(StringKeys.Common.Cancel), 100);
        cancelButton.IsCancel = true;

        // The list takes what the window has left, so the buttons stay on the bottom edge.
        var title = Loc.Plural(StringKeys.Dialog.ConflictsTitle, conflicts.Count);
        var dialog = DialogParts.Window(
            title,
            560,
            height: 460,
            DialogParts.Docked(
                DialogParts.Stack(
                    8,
                    DialogParts.ConflictHeading(title),
                    DialogParts.Text(Loc.T(StringKeys.Dialog.ConflictsIntro), "secondary")),
                new ScrollViewer { Content = rows },
                DialogParts.Buttons(cancelButton, applyButton)));

        var apply = false;
        applyButton.Click += (_, _) =>
        {
            apply = true;
            dialog.Close();
        };
        cancelButton.Click += (_, _) => dialog.Close();

        await dialog.ShowDialog(owner);
        return apply ? chosen : new Dictionary<long, ConflictResolution>();
    }

    private static string DescribeReason(string? reason) => reason switch
    {
        nameof(ConflictReason.BothChanged) => Loc.T(StringKeys.Dialog.ConflictsReasonBothChanged),
        nameof(ConflictReason.BothAppearedDiffering) => Loc.T(StringKeys.Dialog.ConflictsReasonBothAppeared),
        nameof(ConflictReason.RemoteDeletedLocalChanged) => Loc.T(StringKeys.Dialog.ConflictsReasonRemoteDeleted),
        nameof(ConflictReason.LocalDeletedRemoteChanged) => Loc.T(StringKeys.Dialog.ConflictsReasonLocalDeleted),
        _ => Loc.T(StringKeys.Dialog.ConflictsReasonDefault),
    };
}
