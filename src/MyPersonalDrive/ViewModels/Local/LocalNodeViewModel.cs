using MyPersonalDrive.Models;
using MyPersonalDrive.Services;
using MyPersonalDrive.ViewModels.Sync;

using MyPersonalDrive.Services.Localization;

namespace MyPersonalDrive.ViewModels.Local;

/// <summary>
/// One row in the local pane. Navigation-only until docs/archive/INTERFACE_IMPROVEMENT_PLAN.md Task 6 gave
/// it a context menu (<see cref="LocalNodeSyncActions"/>) — download/upload still don't belong
/// here (drag-and-drop already covers file transfer for this pane), but copy-path, rename, delete,
/// and sync-pair management do.
/// </summary>
public sealed class LocalNodeViewModel : ObservableObject
{
    private readonly LocalNodeSyncActions? _syncActions;
    private bool _isSelected;

    public LocalNodeViewModel(DriveItem item, Func<DriveItem, Task> handleRowClickAsync, Func<DriveItem, Task> selectRowAsync, Action<Exception>? onError = null, LocalNodeSyncActions? syncActions = null)
    {
        Item = item;
        FileKind = FileKindClassifier.Classify(item.Name, item.IsFolder);
        _syncActions = syncActions;
        SyncPair = syncActions?.FindSyncPair?.Invoke(item);
        ActivateCommand = new AsyncCommand(() => handleRowClickAsync(Item), onError: onError);
        SelectCommand = new AsyncCommand(() => selectRowAsync(Item), onError: onError);
        CopyPathCommand = new AsyncCommand(CopyPathAsync, () => _syncActions?.CopyPathAsync is not null, onError);
        RenameCommand = new AsyncCommand(RenameAsync, () => _syncActions?.RenameAsync is not null, onError);
        DeleteCommand = new AsyncCommand(DeleteAsync, () => _syncActions?.DeleteAsync is not null, onError);
        SyncSelectedPathCommand = new AsyncCommand(SyncSelectedPathAsync, () => CanCreateSyncPair && _syncActions?.SyncSelectedPathAsync is not null, onError);
        TogglePauseSyncCommand = new AsyncCommand(TogglePauseSyncAsync, () => SyncPair is not null, onError);
        PropertiesCommand = new AsyncCommand(ShowPropertiesAsync, () => _syncActions?.ShowPropertiesAsync is not null, onError);
    }

    public DriveItem Item { get; }

    /// <summary>Driven by <c>LocalExplorerViewModel</c>'s multi-select (docs/archive/INTERFACE_IMPROVEMENT_PLAN.md §2.2), mirrors <c>DriveNodeViewModel.IsSelected</c>.</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public bool IsFolder => Item.IsFolder;

    public string DisplayName => string.IsNullOrWhiteSpace(Item.Name) ? Item.Path : Item.Name;

    public FileKind FileKind { get; }

    public string? SizeText => Item.Size is null ? null : ByteSize.Format(Item.Size.Value);

    public string? ModifiedText => Item.ModifiedAt?.ToLocalTime().ToString("g", Loc.Culture);

    /// <summary>The configured sync pair whose local side is this row, or null if none exists.</summary>
    public SyncPairViewModel? SyncPair { get; }

    public bool HasSyncPair => SyncPair is not null;

    public bool IsSyncPairPaused => SyncPair?.IsPaused ?? false;

    public bool IsSyncPairActive => HasSyncPair && !IsSyncPairPaused;

    private SyncNodeStatus _syncStatus = SyncNodeStatus.NotInPair;

    /// <summary>
    /// This row's own sync state (docs/archive/PLAN-SYNC-VISIBILITY.md S4). Unlike the cloud pane's, it is
    /// an aggregate: several pairs — possibly on different providers — can be configured against
    /// one local folder, and the row has to answer for all of them at once.
    /// </summary>
    public SyncNodeStatus SyncStatus
    {
        get => _syncStatus;
        set
        {
            if (SetProperty(ref _syncStatus, value))
            {
                OnPropertyChanged(nameof(HasSyncStatus));
                OnPropertyChanged(nameof(SyncStatusText));
                OnPropertyChanged(nameof(SyncStatusTooltip));
            }
        }
    }

    /// <summary>Whether to draw a badge — a row under no pair at all gets none.</summary>
    public bool HasSyncStatus => SyncStatusPresenter.IsVisible(SyncStatus);

    /// <summary>The badge's accessible name: for a screen reader, the only carrier of what it says.</summary>
    public string SyncStatusText => SyncStatusPresenter.Describe(SyncStatus);

    /// <summary>The badge's tooltip — the status, then which providers it is about.</summary>
    public string SyncStatusTooltip => SyncStatusPresenter.Describe(SyncStatus, SyncStatusContext);

    /// <summary>The second half of the tooltip; null leaves the bare status label.</summary>
    public string? SyncStatusContext { get; set; }

    public bool CanCreateSyncPair => IsFolder && !HasSyncPair;

    /// <summary>Opens: into the folder, or nothing for a file. Double click or Enter (docs/archive/PLAN-UX-ROUND-3.md X2).</summary>
    public AsyncCommand ActivateCommand { get; }

    /// <summary>A plain click. Marks this row and clears the rest; opens nothing.</summary>
    public AsyncCommand SelectCommand { get; }

    public AsyncCommand CopyPathCommand { get; }

    public AsyncCommand RenameCommand { get; }

    public AsyncCommand DeleteCommand { get; }

    public AsyncCommand SyncSelectedPathCommand { get; }

    public AsyncCommand TogglePauseSyncCommand { get; }

    public AsyncCommand PropertiesCommand { get; }

    private async Task CopyPathAsync()
    {
        if (_syncActions?.CopyPathAsync is { } copyPathAsync)
        {
            await copyPathAsync(Item);
        }
    }

    private async Task RenameAsync()
    {
        if (_syncActions?.RenameAsync is { } renameAsync)
        {
            await renameAsync(Item);
        }
    }

    private async Task DeleteAsync()
    {
        if (_syncActions?.DeleteAsync is { } deleteAsync)
        {
            await deleteAsync(Item);
        }
    }

    private async Task SyncSelectedPathAsync()
    {
        if (_syncActions?.SyncSelectedPathAsync is { } syncSelectedPathAsync)
        {
            await syncSelectedPathAsync(Item);
        }
    }

    private async Task TogglePauseSyncAsync()
    {
        if (SyncPair is null)
        {
            return;
        }

        await SyncPair.TogglePauseCommand.ExecuteAsync();

        if (_syncActions?.RefreshPaneAsync is { } refreshPaneAsync)
        {
            await refreshPaneAsync();
        }
    }

    private async Task ShowPropertiesAsync()
    {
        if (_syncActions?.ShowPropertiesAsync is { } showPropertiesAsync)
        {
            await showPropertiesAsync(Item);
        }
    }
}
