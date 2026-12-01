using Avalonia.Controls;
using Avalonia.Layout;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Localization;

namespace MyPersonalDrive.Views.Dialogs;

/// <summary>
/// A click-through browser over the active provider's folder tree, returning the folder the user
/// chose (or null if they backed out). This is what "Move to..." asks the target for — the move
/// itself never leaves the provider, so the picker only ever needs listings, never a download.
///
/// The same browser exists inside <see cref="SyncPairDialog"/> as an internal page of that dialog;
/// it stays there rather than being unified with this one, because there it has to swap the
/// add-pair form back in on "Back" instead of closing a window. Only existing folders can be
/// reached here — like the sync picker, there is no "create folder" affordance.
/// </summary>
public static class RemoteFolderPickerDialog
{
    private static Localizer Loc => Localizer.Instance;

    private static Control Docked(Control control, Dock dock)
    {
        DockPanel.SetDock(control, dock);
        return control;
    }

    public static async Task<string?> ShowAsync(
        Window owner,
        Func<string, CancellationToken, Task<IReadOnlyList<DriveItem>>> getChildren,
        string prompt,
        string startPath,
        string? title = null)
    {
        var currentPath = startPath;
        var pathHistory = new Stack<string>();

        var pathText = DialogParts.Text(string.Empty, "mono");
        pathText.VerticalAlignment = VerticalAlignment.Center;
        var upButton = new Button { Content = Loc.T(StringKeys.Dialog.RemoteBrowserUp), IsEnabled = false };
        var statusText = DialogParts.Text(string.Empty, "secondary");
        statusText.IsVisible = false;
        var itemsPanel = new StackPanel { Spacing = 2 };
        var selectButton = DialogParts.Primary(DialogParts.Button(Loc.T(StringKeys.Dialog.RemoteBrowserSelect), 160));
        selectButton.IsDefault = true;
        var cancelButton = DialogParts.Button(Loc.T(StringKeys.Common.Cancel), 90);
        cancelButton.IsCancel = true;

        // The list takes whatever height the window has, so the buttons stay on the bottom edge.
        var dialog = DialogParts.Window(
            title ?? Loc.T(StringKeys.Dialog.MoveTargetTitle),
            520,
            height: 520,
            DialogParts.Docked(
                DialogParts.Stack(
                    10,
                    DialogParts.Text(prompt, "title"),
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 8,
                        Children = { upButton, pathText },
                    }),
                new DockPanel
                {
                    LastChildFill = true,
                    Children =
                    {
                        Docked(statusText, Dock.Bottom),
                        new ScrollViewer { Content = itemsPanel },
                    },
                },
                DialogParts.Buttons(cancelButton, selectButton)));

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

        string? result = null;
        selectButton.Click += (_, _) =>
        {
            result = currentPath;
            dialog.Close();
        };
        cancelButton.Click += (_, _) =>
        {
            result = null;
            dialog.Close();
        };

        dialog.Opened += (_, _) => _ = LoadAsync();

        await dialog.ShowDialog(owner);
        return result;
    }
}
