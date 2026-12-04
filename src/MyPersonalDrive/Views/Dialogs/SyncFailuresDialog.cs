using System.Linq;
using Avalonia.Controls;
using Avalonia.Layout;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Localization;
using MyPersonalDrive.Services.Sync;
using MyPersonalDrive.ViewModels.Sync;

namespace MyPersonalDrive.Views.Dialogs;

/// <summary>
/// The per-action detail behind a pair's failure count, with retry and discard
/// (docs/archive/PLAN-UX-ROUND-2.md §6).
/// Extracted from MainWindow's code-behind (docs/archive/PLAN-UX-ROUND-4.md Z6).
/// </summary>
public static class SyncFailuresDialog
{
    private static Localizer Loc => Localizer.Instance;

    /// <summary>
    /// The failures view (docs/archive/PLAN-UX-ROUND-2.md §6). Same shape as
    /// <see cref="ShowConflictsAsync"/>, because it is the same kind of decision: here is what
    /// happened per file, choose per file. The pair row previously showed only "N acción(es)
    /// fallaron" and a blind retry-everything button, while the per-action reason sat unread in
    /// the queue.
    /// </summary>
    public static async Task<IReadOnlyDictionary<long, SyncFailureDecision>> ShowAsync(Window owner, IReadOnlyList<SyncFailureViewModel> failures)
    {
        var chosen = new Dictionary<long, SyncFailureDecision>();
        var selectors = new List<ComboBox>();
        var rows = new StackPanel { Spacing = 12, Margin = new Avalonia.Thickness(0, 0, 12, 0) };

        foreach (var failure in failures)
        {
            var selector = new ComboBox
            {
                Width = 260,
                ItemsSource = new[]
                {
                    Loc.T(StringKeys.Dialog.FailuresChoiceLeave),
                    Loc.T(StringKeys.Dialog.FailuresChoiceRetry),
                    Loc.T(StringKeys.Dialog.FailuresChoiceDiscard),
                },
                SelectedIndex = 0,
            };

            var id = failure.Id;
            selector.SelectionChanged += (_, _) =>
            {
                switch (selector.SelectedIndex)
                {
                    case 1: chosen[id] = SyncFailureDecision.Retry; break;
                    case 2: chosen[id] = SyncFailureDecision.Discard; break;
                    default: chosen.Remove(id); break;
                }
            };
            selectors.Add(selector);

            rows.Children.Add(DialogParts.Row(DialogParts.Stack(
                4,
                DialogParts.Text(failure.RelativePath, "label"),
                DialogParts.Text(failure.Summary, "caption"),
                // The provider's own words, verbatim and wrapped rather than trimmed: this is
                // the sentence that tells the user whether it is their problem or ours.
                DialogParts.Text(failure.ReasonText, "secondary"),
                selector)));
        }

        // One choice for every row at once: with dozens of failures, deciding file by file is the
        // exception, not the rule. Picking an option here just drives each row's own selector, so
        // the existing per-row plumbing (and a later manual override) keeps working unchanged.
        var globalSelector = new ComboBox
        {
            Width = 260,
            ItemsSource = new[]
            {
                Loc.T(StringKeys.Dialog.FailuresChoiceLeave),
                Loc.T(StringKeys.Dialog.FailuresChoiceRetry),
                Loc.T(StringKeys.Dialog.FailuresChoiceDiscard),
            },
            SelectedIndex = -1,
        };
        globalSelector.SelectionChanged += (_, _) =>
        {
            if (globalSelector.SelectedIndex < 0)
            {
                return;
            }

            foreach (var selector in selectors)
            {
                selector.SelectedIndex = globalSelector.SelectedIndex;
            }
        };

        var globalLabel = DialogParts.Text(Loc.T(StringKeys.Dialog.FailuresGlobalLabel), "label");
        globalLabel.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;

        var globalRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Children =
            {
                globalLabel,
                globalSelector,
            }
        };

        // Grouped by the provider's own wording, so "44 acciones fallaron" becomes readable at a
        // glance instead of forcing a scroll through every row to spot the pattern.
        var summaryPanel = new StackPanel { Spacing = 2 };
        foreach (var group in failures.GroupBy(f => f.ReasonText).OrderByDescending(g => g.Count()))
        {
            summaryPanel.Children.Add(DialogParts.Text(Loc.Plural(StringKeys.Dialog.FailuresSummaryLine, group.Count(), group.Key), "secondary"));
        }

        var retryAllButton = DialogParts.Button(Loc.T(StringKeys.Dialog.FailuresRetryAll), 160);
        var applyButton = DialogParts.Primary(DialogParts.Button(Loc.T(StringKeys.Common.Apply), 100));
        applyButton.IsDefault = true;
        var cancelButton = DialogParts.Button(Loc.T(StringKeys.Common.Cancel), 100);
        cancelButton.IsCancel = true;

        // The list takes what the window has left, so the buttons stay on the bottom edge.
        var title = Loc.Plural(StringKeys.Dialog.FailuresTitle, failures.Count);
        var dialog = DialogParts.Window(
            title,
            620,
            height: 500,
            DialogParts.Docked(
                DialogParts.Stack(
                    8,
                    DialogParts.Heading(title, DialogParts.Tone.Error),
                    DialogParts.Text(Loc.T(StringKeys.Dialog.FailuresIntro), "secondary"),
                    globalRow,
                    DialogParts.Text(Loc.T(StringKeys.Dialog.FailuresSummaryTitle), "section"),
                    summaryPanel),
                new ScrollViewer { Content = rows },
                DialogParts.Buttons(retryAllButton, cancelButton, applyButton)));

        var apply = false;

        // The old one-click behavior, kept: deciding file by file is the new capability, not a new
        // obligation.
        retryAllButton.Click += (_, _) =>
        {
            foreach (var failure in failures)
            {
                chosen[failure.Id] = SyncFailureDecision.Retry;
            }

            apply = true;
            dialog.Close();
        };

        applyButton.Click += (_, _) =>
        {
            apply = true;
            dialog.Close();
        };
        cancelButton.Click += (_, _) => dialog.Close();

        await dialog.ShowDialog(owner);
        return apply ? chosen : new Dictionary<long, SyncFailureDecision>();
    }
}
