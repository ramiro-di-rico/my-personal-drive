using MyPersonalDrive.Models;
using MyPersonalDrive.ViewModels.Sync;

namespace MyPersonalDrive.ViewModels;

/// <summary>
/// The context-menu callbacks a cloud row needs (docs/archive/INTERFACE_IMPROVEMENT_PLAN.md Task 6),
/// bundled into one object rather than more constructor parameters on
/// <see cref="DriveNodeViewModel"/> — it already takes eight. Every member is optional, the same
/// way the row's existing <c>Action&lt;Exception&gt;? onError</c> is: a row built without this
/// (e.g. an older test) just gets commands that can't execute, not a null-reference crash.
/// </summary>
public sealed class DriveNodeSyncActions
{
    /// <summary>Looks up the configured sync pair (if any) whose remote side is this row's path.</summary>
    public Func<DriveItem, SyncPairViewModel?>? FindSyncPair { get; init; }

    public Func<DriveItem, Task>? SyncSelectedPathAsync { get; init; }

    public Func<DriveItem, Task>? CopyPathAsync { get; init; }

    public Func<DriveItem, Task>? UploadToFolderAsync { get; init; }

    public Func<DriveItem, Task>? DownloadHereAsync { get; init; }

    public Func<DriveItem, Task>? ShowPropertiesAsync { get; init; }

    /// <summary>
    /// Whether the active provider can move a node to another folder without a round trip through
    /// the local disk (<c>ProviderCapabilities.SupportsServerSideMove</c>). A fixed value per row,
    /// same as <see cref="SupportsShareLinks"/>: every row in a pane shares one provider.
    /// </summary>
    public bool SupportsMove { get; init; }

    /// <summary>Moves this row to a folder the user picks — see <c>MainWindowViewModel.MoveItemAsync</c>.</summary>
    public Func<DriveItem, Task>? MoveItemAsync { get; init; }
    /// <summary>Copies this row into a folder on another signed-in drive — see <c>MainWindowViewModel.CopyItemsToDriveAsync</c>. Null when the app has no relay.</summary>
    public Func<DriveItem, Task>? CopyToDriveAsync { get; init; }

    /// <summary>
    /// Whether the active provider can generate a share link at all — Proton's CLI can't
    /// (<c>ProviderCapabilities.SupportsShareLinks</c>). A fixed value per row, not per item: every
    /// row in a pane shares the same provider.
    /// </summary>
    public bool SupportsShareLinks { get; init; }

    public Func<DriveItem, Task>? CreateShareLinkAsync { get; init; }

    /// <summary>
    /// Rebuilds the pane after an action that changes whether a sync-pair badge should show (pause/
    /// resume, creating a pair) — the row itself never re-queries <see cref="FindSyncPair"/> after
    /// construction, so this is how the badge catches up.
    /// </summary>
    public Func<Task>? RefreshPaneAsync { get; init; }
}
