using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Layout;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Localization;
using MyPersonalDrive.Services.Sync;
using MyPersonalDrive.ViewModels.Sync;

namespace MyPersonalDrive.Views.Dialogs;

/// <summary>
/// Adding and editing a sync pair, with the remote folder browser as a second face of the same
/// window rather than a modal on top of a modal.
/// Extracted from MainWindow's code-behind (docs/archive/PLAN-UX-ROUND-4.md Z6).
/// </summary>
public static class SyncPairDialog
{
    private static Localizer Loc => Localizer.Instance;

    /// <summary>A text field that takes the row's width, with its browse button at the end.</summary>
    private static Grid FieldWithButton(TextBox box, Button button)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        Grid.SetColumn(button, 1);
        row.Children.Add(box);
        row.Children.Add(button);
        return row;
    }

    /// <summary>
    /// "Add sync pair", with the remote folder browser as a second face of the same dialog
    /// (swapping its Content) instead of a window stacked on top of it — one modal, not two.
    /// </summary>
    public static async Task<NewSyncPairRequest?> ShowAddAsync(Window owner, SyncPanelViewModel syncPanel, string remoteRootPath, SyncPairPrefill? prefill = null)
    {
        var remoteBox = DialogParts.Field(new TextBox { PlaceholderText = Loc.T(StringKeys.Dialog.PairRemoteFolderPlaceholder), Text = prefill?.RemotePath });
        var remoteBrowseButton = new Button { Content = Loc.T(StringKeys.Common.Browse), IsVisible = syncPanel.GetRemoteFolderChildren is not null };
        var localBox = DialogParts.Field(new TextBox { IsReadOnly = true, PlaceholderText = Loc.T(StringKeys.Dialog.PairLocalFolderPlaceholder), Text = prefill?.LocalPath });
        var browseButton = new Button { Content = Loc.T(StringKeys.Common.Browse) };

        // The remote folder normally lands inside the chosen local one under its own name
        // (SyncPairLocalTarget). The preview line shows the folder the pair will actually use.
        var createSubfolderCheckBox = new CheckBox();
        var syncsIntoText = DialogParts.Text("", "secondary");
        var startedFromLocalFolder = prefill?.LocalPath is not null;

        void SyncLocalTarget(bool resetChoice)
        {
            var remoteName = SyncPairLocalTarget.RemoteFolderName(remoteBox.Text);
            var hasLocal = !string.IsNullOrWhiteSpace(localBox.Text);

            if (resetChoice)
            {
                createSubfolderCheckBox.IsChecked = SyncPairLocalTarget.ShouldCreateSubfolderByDefault(localBox.Text, remoteName, startedFromLocalFolder);
            }

            createSubfolderCheckBox.IsVisible = remoteName is not null && hasLocal;
            createSubfolderCheckBox.Content = remoteName is null ? null : Loc.F(StringKeys.Dialog.PairCreateSubfolder, remoteName);

            syncsIntoText.IsVisible = hasLocal;
            syncsIntoText.Text = hasLocal
                ? Loc.F(StringKeys.Dialog.PairSyncsInto, ResolveLocalPath())
                : "";
        }

        string ResolveLocalPath()
            => SyncPairLocalTarget.Resolve(localBox.Text ?? "", SyncPairLocalTarget.RemoteFolderName(remoteBox.Text),
                createSubfolderCheckBox.IsVisible && createSubfolderCheckBox.IsChecked == true);

        // Changing either path re-derives the default; toggling the box only updates the preview,
        // so a choice the user made by hand sticks until they pick a different folder.
        remoteBox.TextChanged += (_, _) => SyncLocalTarget(resetChoice: true);
        localBox.TextChanged += (_, _) => SyncLocalTarget(resetChoice: true);
        createSubfolderCheckBox.IsCheckedChanged += (_, _) => SyncLocalTarget(resetChoice: false);
        SyncLocalTarget(resetChoice: true);

        // RemoteToLocal stays first, and therefore the default: it's the only direction that
        // cannot destroy anything in the cloud (docs/archive/PLAN-LOCAL-SYNC.md §15).
        var directionBox = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[]
            {
                Loc.T(StringKeys.Dialog.PairDirectionDownload),
                Loc.T(StringKeys.Dialog.PairDirectionUpload),
                Loc.T(StringKeys.Dialog.PairDirectionTwoWay),
            },
            SelectedIndex = 0,
        };

        var policyBox = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[]
            {
                Loc.T(StringKeys.Dialog.PairPolicyAsk),
                Loc.T(StringKeys.Dialog.PairPolicyKeepBoth),
                Loc.T(StringKeys.Dialog.PairPolicyPreferLocal),
                Loc.T(StringKeys.Dialog.PairPolicyPreferRemote),
            },
            SelectedIndex = 0,
        };

        var policyLabel = DialogParts.Text(Loc.T(StringKeys.Dialog.PairPolicyLabel), "label");

        // Only meaningful for a one-way pair (SyncPair.MirrorDeletes) — a two-way pair already
        // tracks deletions through its baseline, so there is no "extra file at the destination"
        // for this to opt out of. Checked by default: today's only behavior before this existed
        // was a strict mirror, and every new pair should keep that unless asked otherwise.
        var mirrorDeletesCheckBox = new CheckBox { Content = Loc.T(StringKeys.Dialog.PairMirrorDeletes), IsChecked = true };

        // The conflict policy is only ever consulted in two-way mode — a one-way mirror's source
        // side wins by definition, so showing the choice there would imply a decision that
        // doesn't exist. "Delete extra files" is the opposite: it only means something for a
        // one-way pair, so it's hidden exactly when the policy picker is shown.
        void SyncPolicyVisibility()
        {
            var isTwoWay = directionBox.SelectedIndex == 2;
            policyBox.IsVisible = isTwoWay;
            policyLabel.IsVisible = isTwoWay;
            mirrorDeletesCheckBox.IsVisible = !isTwoWay;
        }

        directionBox.SelectionChanged += (_, _) => SyncPolicyVisibility();
        SyncPolicyVisibility();

        browseButton.Click += async (_, _) =>
        {
            var folders = await TopLevel.GetTopLevel(owner)!.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = Loc.T(StringKeys.Picker.LocalSyncFolderTitle),
                AllowMultiple = false
            });

            if (folders.Count > 0)
            {
                localBox.Text = folders[0].Path.LocalPath;
            }
        };

        var addButton = DialogParts.Primary(DialogParts.Button(Loc.T(StringKeys.Common.Add)));
        addButton.IsDefault = true;
        var cancelButton = DialogParts.Button(Loc.T(StringKeys.Common.Cancel));
        cancelButton.IsCancel = true;

        // The fields take the width of the window; the buttons dock to the bottom edge.
        var formPanel = DialogParts.Docked(
            DialogParts.Stack(
                12,
                DialogParts.Text(Loc.T(StringKeys.Dialog.PairRemotePathLabel), "label"),
                FieldWithButton(remoteBox, remoteBrowseButton),
                DialogParts.Text(Loc.T(StringKeys.Dialog.PairLocalFolderLabel), "label"),
                FieldWithButton(localBox, browseButton),
                createSubfolderCheckBox,
                syncsIntoText,
                DialogParts.Text(Loc.T(StringKeys.Dialog.PairDirectionLabel), "label"),
                directionBox,
                policyLabel,
                policyBox,
                mirrorDeletesCheckBox),
            new Border(),
            DialogParts.Buttons(cancelButton, addButton));

        var dialog = DialogParts.Window(Loc.T(StringKeys.Dialog.PairAddTitle), 480, height: 640, formPanel);
        var formSurface = (Control)dialog.Content!;

        remoteBrowseButton.Click += (_, _) =>
            ShowRemoteFolderBrowser(dialog, syncPanel, remoteRootPath, formSurface, chosenPath =>
            {
                remoteBox.Text = chosenPath;
            });

        NewSyncPairRequest? result = null;

        addButton.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(remoteBox.Text) && !string.IsNullOrWhiteSpace(localBox.Text))
            {
                var direction = directionBox.SelectedIndex switch
                {
                    1 => SyncDirection.LocalToRemote,
                    2 => SyncDirection.TwoWay,
                    _ => SyncDirection.RemoteToLocal,
                };

                var policy = policyBox.SelectedIndex switch
                {
                    1 => ConflictPolicy.KeepBoth,
                    2 => ConflictPolicy.PreferLocal,
                    3 => ConflictPolicy.PreferRemote,
                    _ => ConflictPolicy.Ask,
                };

                result = new NewSyncPairRequest(remoteBox.Text.Trim(), ResolveLocalPath(), direction, policy, mirrorDeletesCheckBox.IsChecked ?? true);
            }

            dialog.Close();
        };

        cancelButton.Click += (_, _) => dialog.Close();

        await dialog.ShowDialog(owner);
        return result;
    }

    /// <summary>
    /// Lets an existing pair's direction/conflict policy change without recreating it. Remote/local
    /// paths aren't editable here — changing those already has a working path (remove, then add a
    /// new pair) and would need re-validating against every other pair, which this flow never does.
    /// </summary>
    public static async Task<EditSyncPairRequest?> ShowEditAsync(Window owner, SyncPairViewModel pair)
    {
        var directionBox = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[]
            {
                Loc.T(StringKeys.Dialog.PairDirectionDownload),
                Loc.T(StringKeys.Dialog.PairDirectionUpload),
                Loc.T(StringKeys.Dialog.PairDirectionTwoWay),
            },
            SelectedIndex = pair.Direction switch
            {
                SyncDirection.LocalToRemote => 1,
                SyncDirection.TwoWay => 2,
                _ => 0,
            },
        };

        var policyBox = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[]
            {
                Loc.T(StringKeys.Dialog.PairPolicyAsk),
                Loc.T(StringKeys.Dialog.PairPolicyKeepBoth),
                Loc.T(StringKeys.Dialog.PairPolicyPreferLocal),
                Loc.T(StringKeys.Dialog.PairPolicyPreferRemote),
            },
            SelectedIndex = pair.ConflictPolicy switch
            {
                ConflictPolicy.KeepBoth => 1,
                ConflictPolicy.PreferLocal => 2,
                ConflictPolicy.PreferRemote => 3,
                _ => 0,
            },
        };

        var policyLabel = DialogParts.Text(Loc.T(StringKeys.Dialog.PairPolicyLabel), "label");

        var mirrorDeletesCheckBox = new CheckBox { Content = Loc.T(StringKeys.Dialog.PairMirrorDeletes), IsChecked = pair.MirrorDeletes };

        void SyncPolicyVisibility()
        {
            var isTwoWay = directionBox.SelectedIndex == 2;
            policyBox.IsVisible = isTwoWay;
            policyLabel.IsVisible = isTwoWay;
            mirrorDeletesCheckBox.IsVisible = !isTwoWay;
        }

        directionBox.SelectionChanged += (_, _) => SyncPolicyVisibility();
        SyncPolicyVisibility();

        var saveButton = DialogParts.Primary(DialogParts.Button(Loc.T(StringKeys.Common.Save)));
        saveButton.IsDefault = true;
        var cancelButton = DialogParts.Button(Loc.T(StringKeys.Common.Cancel));
        cancelButton.IsCancel = true;

        var dialog = DialogParts.Window(
            Loc.T(StringKeys.Dialog.PairEditTitle),
            440,
            height: 360,
            DialogParts.Docked(
                DialogParts.Stack(
                    12,
                    DialogParts.Text(pair.RemotePath, "title"),
                    DialogParts.Text(pair.LocalPath, "secondary"),
                    DialogParts.Text(Loc.T(StringKeys.Dialog.PairDirectionLabel), "label"),
                    directionBox,
                    policyLabel,
                    policyBox,
                    mirrorDeletesCheckBox),
                new Border(),
                DialogParts.Buttons(cancelButton, saveButton)));

        EditSyncPairRequest? result = null;

        saveButton.Click += (_, _) =>
        {
            var direction = directionBox.SelectedIndex switch
            {
                1 => SyncDirection.LocalToRemote,
                2 => SyncDirection.TwoWay,
                _ => SyncDirection.RemoteToLocal,
            };

            var policy = policyBox.SelectedIndex switch
            {
                1 => ConflictPolicy.KeepBoth,
                2 => ConflictPolicy.PreferLocal,
                3 => ConflictPolicy.PreferRemote,
                _ => ConflictPolicy.Ask,
            };

            result = new EditSyncPairRequest(direction, policy, mirrorDeletesCheckBox.IsChecked ?? true);
            dialog.Close();
        };

        cancelButton.Click += (_, _) => dialog.Close();

        await dialog.ShowDialog(owner);
        return result;
    }

    /// <summary>
    /// Swaps the "Add sync pair" dialog's own content for a click-through folder browser — the
    /// remote-folder picker used to be a second window stacked on top of the add-pair dialog;
    /// this keeps it to one modal with an internal "page". "Back" restores the form instead of
    /// closing the dialog. Only existing folders can be reached this way — there's no
    /// "create folder" affordance here, unlike the local picker which can point at a
    /// not-yet-existing directory.
    /// </summary>
    private static void ShowRemoteFolderBrowser(Window dialog, SyncPanelViewModel syncPanel, string startPath, Control formPanel, Action<string> onSelected)
    {
        var getChildren = syncPanel.GetRemoteFolderChildren;
        if (getChildren is null)
        {
            return;
        }

        var currentPath = startPath;
        var pathHistory = new Stack<string>();

        var pathText = DialogParts.Text(string.Empty, "mono");
        pathText.VerticalAlignment = VerticalAlignment.Center;
        var upButton = new Button { Content = Loc.T(StringKeys.Dialog.RemoteBrowserUp), IsEnabled = false };
        var statusText = DialogParts.Text(string.Empty, "secondary");
        statusText.IsVisible = false;
        var itemsPanel = new StackPanel { Spacing = 2 };
        var selectButton = DialogParts.Primary(DialogParts.Button(Loc.T(StringKeys.Dialog.RemoteBrowserSelect), 200));
        selectButton.IsDefault = true;
        var backButton = DialogParts.Button(Loc.T(StringKeys.Dialog.RemoteBrowserBack), 90);
        backButton.IsCancel = true;

        DockPanel.SetDock(statusText, Dock.Bottom);
        var browsePanel = DialogParts.Surface(DialogParts.Docked(
            DialogParts.Stack(
                10,
                DialogParts.Text(Loc.T(StringKeys.Dialog.RemoteBrowserTitle), "title"),
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children = { upButton, pathText }
                }),
            new DockPanel
            {
                LastChildFill = true,
                Children = { statusText, new ScrollViewer { Content = itemsPanel } },
            },
            DialogParts.Buttons(backButton, selectButton)));

        async Task LoadAsync()
        {
            pathText.Text = currentPath;
            upButton.IsEnabled = pathHistory.Count > 0;
            itemsPanel.Children.Clear();
            statusText.IsVisible = true;
            statusText.Text = Loc.T(StringKeys.Common.Loading);

            try
            {
                var children = await getChildren(currentPath, CancellationToken.None);
                var folders = children
                    .Where(item => item.IsFolder)
                    .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                statusText.IsVisible = folders.Count == 0;
                statusText.Text = Loc.T(StringKeys.Dialog.RemoteBrowserEmpty);

                foreach (var folder in folders)
                {
                    var childPath = folder.Path;
                    var folderButton = DialogParts.FolderRow(Loc.F(StringKeys.Dialog.RemoteBrowserFolder, folder.Name));
                    folderButton.Click += async (_, _) =>
                    {
                        pathHistory.Push(currentPath);
                        currentPath = childPath;
                        await LoadAsync();
                    };
                    itemsPanel.Children.Add(folderButton);
                }
            }
            catch (Exception ex)
            {
                statusText.IsVisible = true;
                statusText.Text = Loc.F(StringKeys.Dialog.RemoteBrowserError, ex.Message);
            }
        }

        upButton.Click += async (_, _) =>
        {
            if (pathHistory.Count == 0)
            {
                return;
            }

            currentPath = pathHistory.Pop();
            await LoadAsync();
        };

        selectButton.Click += (_, _) =>
        {
            onSelected(currentPath);
            dialog.Content = formPanel;
        };
        backButton.Click += (_, _) => dialog.Content = formPanel;

        dialog.Content = browsePanel;
        _ = LoadAsync();
    }
}
