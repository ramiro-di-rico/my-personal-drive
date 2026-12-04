using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Localization;
using MyPersonalDrive.ViewModels;

namespace MyPersonalDrive.Views.Dialogs;

/// <summary>
/// "Copy to another drive" (docs/archive/PLAN-CLOUD-TRANSFER.md T2): which signed-in account, which folder
/// there, and what to do with a file that is already there. The folder is chosen with
/// <see cref="RemoteFolderPickerDialog"/> over the chosen account, starting at its root; each
/// account remembers its own pick while the dialog is open. Skip is the default because it makes
/// running the same copy again a cheap way to finish an interrupted one.
/// </summary>
public static class CopyToDriveDialog
{
    private static Localizer Loc => Localizer.Instance;

    /// <param name="canKeepInSync">Whether "Keep in sync" can be offered: the selection is a single folder.</param>
    public static async Task<CopyToDriveRequest?> ShowAsync(Window owner, string what, IReadOnlyList<CopyDestination> destinations, bool canKeepInSync = false)
    {
        var chosenPaths = destinations.Select(destination => destination.RootPath).ToArray();

        var driveBox = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = destinations.Select(destination => destination.DisplayName).ToArray(),
            SelectedIndex = 0,
        };
        AutomationProperties.SetName(driveBox, Loc.T(StringKeys.Dialog.CopyToDriveDrive));

        var pathText = DialogParts.Text(chosenPaths[0], "mono");
        pathText.VerticalAlignment = VerticalAlignment.Center;
        var chooseButton = DialogParts.Button(Loc.T(StringKeys.Dialog.CopyToDriveChooseFolder), 100);
        AutomationProperties.SetName(chooseButton, Loc.T(StringKeys.Dialog.CopyToDriveFolder));
        var folderRow = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(chooseButton, Dock.Right);
        chooseButton.Margin = new Avalonia.Thickness(8, 0, 0, 0);
        folderRow.Children.Add(chooseButton);
        folderRow.Children.Add(pathText);

        var skip = new RadioButton { Content = Loc.T(StringKeys.Dialog.CopyToDriveSkip), GroupName = "copy-if-exists", IsChecked = true };
        var replace = new RadioButton { Content = Loc.T(StringKeys.Dialog.CopyToDriveReplace), GroupName = "copy-if-exists" };
        var keepBoth = new RadioButton { Content = Loc.T(StringKeys.Dialog.CopyToDriveKeepBoth), GroupName = "copy-if-exists" };

        var keepInSync = new CheckBox { Content = Loc.T(StringKeys.Dialog.CopyToDriveKeepInSync), IsEnabled = canKeepInSync };
        if (!canKeepInSync)
        {
            ToolTip.SetTip(keepInSync, Loc.T(StringKeys.Dialog.CopyToDriveKeepInSyncOneFolder));
            ToolTip.SetShowOnDisabled(keepInSync, true);
        }

        var mirror = new CheckBox { Content = Loc.T(StringKeys.Dialog.CopyToDriveMirror), IsChecked = true, IsVisible = false, Margin = new Avalonia.Thickness(24, 0, 0, 0) };
        keepInSync.IsCheckedChanged += (_, _) => mirror.IsVisible = keepInSync.IsChecked == true;

        var copyButton = DialogParts.Primary(DialogParts.Button(Loc.T(StringKeys.Dialog.CopyToDriveCopy), 120));
        copyButton.IsDefault = true;
        var cancelButton = DialogParts.Button(Loc.T(StringKeys.Common.Cancel), 90);
        cancelButton.IsCancel = true;

        var dialog = DialogParts.Window(
            Loc.T(StringKeys.Dialog.CopyToDriveTitle),
            520,
            height: null,
            DialogParts.Stack(
                10,
                DialogParts.Text(Loc.F(StringKeys.Dialog.CopyToDrivePrompt, what), "title"),
                DialogParts.Text(Loc.T(StringKeys.Dialog.CopyToDriveDrive), "label"),
                driveBox,
                DialogParts.Text(Loc.T(StringKeys.Dialog.CopyToDriveFolder), "label"),
                folderRow,
                DialogParts.Text(Loc.T(StringKeys.Dialog.CopyToDriveIfExists), "label"),
                skip,
                replace,
                keepBoth,
                keepInSync,
                mirror,
                DialogParts.Text(Loc.T(StringKeys.Dialog.CopyToDriveNote), "secondary"),
                DialogParts.Buttons(cancelButton, copyButton)));

        driveBox.SelectionChanged += (_, _) =>
        {
            if (driveBox.SelectedIndex >= 0)
            {
                pathText.Text = chosenPaths[driveBox.SelectedIndex];
            }
        };

        chooseButton.Click += async (_, _) =>
        {
            var index = Math.Max(0, driveBox.SelectedIndex);
            var destination = destinations[index];
            var picked = await RemoteFolderPickerDialog.ShowAsync(
                dialog,
                destination.ListFolderAsync,
                Loc.F(StringKeys.Dialog.CopyToDrivePickerPrompt, destination.DisplayName),
                destination.RootPath,
                Loc.T(StringKeys.Dialog.CopyToDriveTitle));
            if (picked is not null)
            {
                chosenPaths[index] = picked;
                pathText.Text = picked;
            }
        };

        CopyToDriveRequest? result = null;
        copyButton.Click += (_, _) =>
        {
            var index = Math.Max(0, driveBox.SelectedIndex);
            var strategy = replace.IsChecked == true ? UploadConflictStrategy.Replace
                : keepBoth.IsChecked == true ? UploadConflictStrategy.KeepBoth
                : UploadConflictStrategy.Skip;
            result = new CopyToDriveRequest(destinations[index].Id, chosenPaths[index], strategy, keepInSync.IsChecked == true, mirror.IsChecked == true);
            dialog.Close();
        };
        cancelButton.Click += (_, _) => dialog.Close();

        await dialog.ShowDialog(owner);
        return result;
    }
}
