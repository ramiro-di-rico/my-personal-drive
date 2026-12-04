using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using MyPersonalDrive.Services;
using MyPersonalDrive.Services.Localization;

namespace MyPersonalDrive.ViewModels.Shell;

/// <summary>
/// The left sidebar's state (docs/archive/PLAN-UX-ROUND-6.md, C1): which view is active, the locations
/// (every provider plus this computer), the failing-pair and transfer counts, the active
/// location's storage, and the footer toggles. It owns nothing the shell does not already know: it
/// reads <see cref="MainWindowViewModel"/> and forwards to its commands, so every behaviour that
/// has a test today (provider switching above all) keeps going through the same code.
/// </summary>
public sealed class SidebarViewModel : ObservableObject
{
    // The shell properties the sidebar derives something from. Everything else the shell raises
    // (several hundred notifications while browsing) is none of its business.
    private static readonly HashSet<string> RelevantShellProperties =
    [
        nameof(MainWindowViewModel.SelectedProvider),
        nameof(MainWindowViewModel.SelectedProviderIndex),
        nameof(MainWindowViewModel.ActiveProviderDisplayName),
        nameof(MainWindowViewModel.ActiveView),
        nameof(MainWindowViewModel.IsAuthenticated),
        nameof(MainWindowViewModel.IsQuotaUsageKnown),
        nameof(MainWindowViewModel.QuotaDisplay),
        nameof(MainWindowViewModel.QuotaUsedBytes),
        nameof(MainWindowViewModel.IsLocalExplorerPanelVisible),
        nameof(MainWindowViewModel.IsProtonAuthenticated),
        nameof(MainWindowViewModel.IsOneDriveAuthenticated),
        nameof(MainWindowViewModel.IsGoogleDriveAuthenticated),
        nameof(MainWindowViewModel.IsDropboxAuthenticated),
        nameof(MainWindowViewModel.IsNextcloudAuthenticated),
        nameof(MainWindowViewModel.IsS3Authenticated),
    ];

    private readonly MainWindowViewModel _shell;

    // The shell does not expose the account's total, only the label built from it. Passed in as a
    // reader so the bar can be a real fraction without a new public member on the shell.
    private readonly Func<long?> _quotaTotalBytes;

    public SidebarViewModel(MainWindowViewModel shell, Func<long?>? quotaTotalBytes = null)
    {
        _shell = shell;
        _quotaTotalBytes = quotaTotalBytes ?? (() => null);

        ShowSyncCommand = shell.ShowSyncCommand;
        ShowSettingsCommand = shell.ShowSettingsCommand;
        ToggleThemeCommand = shell.ToggleThemeCommand;
        ToggleCompactModeCommand = shell.ToggleCompactModeCommand;
        CreateFolderCommand = shell.CreateFolderCommand;
        CreateTextFileCommand = shell.CreateTextFileCommand;
        UploadCommand = shell.UploadCommand;
        ShowTransfersCommand = new AsyncCommand(ShowTransfersAsync, onError: shell.ReportHandlerFailure);

        RefreshLocations();

        shell.PropertyChanged += OnShellPropertyChanged;
        shell.AvailableProviders.CollectionChanged += OnProvidersChanged;
        shell.SyncPanel.PropertyChanged += OnSyncPanelPropertyChanged;
        shell.TransferQueue.Items.CollectionChanged += OnTransfersChanged;
        shell.LocalExplorer.PropertyChanged += OnLocalExplorerPropertyChanged;
        // The view model outlives the window, so there is nothing to unsubscribe from.
        Localizer.Instance.LanguageChanged += (_, _) => OnLanguageChanged();
    }

    /// <summary>
    /// One row per entry in the shell's <c>AvailableProviders</c>, then "This computer". One stable
    /// collection, updated in place, because a control that loses its items loses keyboard focus.
    /// </summary>
    public ObservableCollection<LocationItemViewModel> Locations { get; } = new();

    /// <summary>
    /// "This computer" was activated and the split is open. Focus is a view concern: the view
    /// that hosts the local pane handles this.
    /// </summary>
    public event EventHandler? FocusLocalPaneRequested;

    public bool IsSyncActive => _shell.ActiveView == MainView.Sync;

    public bool IsSettingsActive => _shell.ActiveView == MainView.Settings;

    /// <summary>How many sync pairs need attention (decision D19).</summary>
    public int FailingPairCount => _shell.SyncPanel.FailingPairCount;

    public bool HasFailingPairs => _shell.SyncPanel.HasFailingPairs;

    /// <summary>The badge's accessible name and tooltip: "2 sync pairs need attention".</summary>
    public string FailingPairsLabel => Loc.Plural(StringKeys.Shell.SyncFailuresCount, FailingPairCount);

    public int TransferCount => _shell.TransferQueue.Items.Count;

    public bool HasTransfers => TransferCount > 0;

    /// <summary>"New" creates things in the active provider, so it is off while signed out.</summary>
    public bool IsNewEnabled => _shell.IsAuthenticated;

    /// <summary>
    /// The active location's usage, or empty when there is nothing measured to say
    /// (docs/archive/PLAN-UX-ROUND-4.md Y2: never show a figure nobody measured).
    /// </summary>
    public string StorageLabel
    {
        get
        {
            if (!_shell.IsQuotaUsageKnown)
            {
                return string.Empty;
            }

            var name = _shell.ActiveProviderDisplayName;
            return _quotaTotalBytes() is { } total and > 0
                ? Loc.F(StringKeys.Shell.StorageUsedOfTotal, name, ByteSize.Format(_shell.QuotaUsedBytes), ByteSize.Format(total))
                // QuotaDisplay already says "at least" when the figure is a lower bound.
                : $"{name} · {_shell.QuotaDisplay}";
        }
    }

    public string StorageAccessibleName => Loc.F(StringKeys.Shell.StorageA11y, StorageLabel);

    /// <summary>0..1; only meaningful when <see cref="IsStorageMeterVisible"/>.</summary>
    public double StorageFraction
    {
        get
        {
            if (_quotaTotalBytes() is not { } total || total <= 0)
            {
                return 0;
            }

            return Math.Clamp((double)_shell.QuotaUsedBytes / total, 0, 1);
        }
    }

    /// <summary>
    /// The bar needs a usage figure and a total. Without a total the label stands alone: drawing
    /// a bar against a capacity nobody reported would be inventing one (decision D13).
    /// </summary>
    public bool IsStorageMeterVisible => _shell.IsQuotaUsageKnown && _quotaTotalBytes() is > 0;

    public AsyncCommand ShowSyncCommand { get; }

    /// <summary>Opens the bottom drawer so the transfer queue is visible.</summary>
    public AsyncCommand ShowTransfersCommand { get; }

    public AsyncCommand ShowSettingsCommand { get; }

    public AsyncCommand ToggleThemeCommand { get; }

    public AsyncCommand ToggleCompactModeCommand { get; }

    /// <summary>The "New folder" entry of the New flyout.</summary>
    public AsyncCommand CreateFolderCommand { get; }

    /// <summary>The "New text file" entry of the New flyout.</summary>
    public AsyncCommand CreateTextFileCommand { get; }

    /// <summary>The "Upload files…" entry of the New flyout.</summary>
    public AsyncCommand UploadCommand { get; }

    // The transfer queue is the drawer's Transfers tab (decision D14): open the drawer on it, or switch
    // to it when the drawer is already open on the CLI log.
    private Task ShowTransfersAsync() => _shell.Console.ShowTransfersCommand.ExecuteAsync();

    // Same path the header ComboBox takes: leave Sync or Settings for the Explorer, then write the
    // index. SelectedProviderIndex ignores a write that arrives mid-switch, and re-reads the live
    // list, so a descriptor recomputation between click and switch cannot send us to the wrong
    // provider (docs/PLAN-CLOUD-PROVIDERS.md P10 Appendix A2, decision D9).
    private async Task ActivateAsync(LocationItemViewModel location)
    {
        // A location clicked means "show me that", and an open file viewer would cover it, even when
        // it is the provider already on screen or the local pane. Kept unsaved edits stop here.
        if (!await _shell.Preview.CloseAsync())
        {
            return;
        }

        if (_shell.ActiveView != MainView.Explorer)
        {
            await _shell.ShowExplorerCommand.ExecuteAsync();
        }

        if (location.Provider is null)
        {
            if (!_shell.IsLocalExplorerPanelVisible)
            {
                await _shell.ToggleLocalExplorerPanelCommand.ExecuteAsync();
            }

            FocusLocalPaneRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        _shell.SelectedProviderIndex = location.ProviderIndex;
    }

    private LocationItemViewModel NewLocation(Services.Providers.ProviderId? provider)
        => new(provider, ActivateAsync, _shell.ReportHandlerFailure);

    /// <summary>
    /// Brings <see cref="Locations"/> in line with the shell: providers first, in catalog order,
    /// then this computer. Items are updated, added or removed, never rebuilt.
    /// </summary>
    private void RefreshLocations()
    {
        var providers = _shell.AvailableProviders;
        var inExplorer = _shell.ActiveView == MainView.Explorer;
        var activeIndex = _shell.SelectedProviderIndex;

        for (var i = 0; i < providers.Count; i++)
        {
            var descriptor = providers[i];
            if (i >= Locations.Count || Locations[i].IsLocal)
            {
                Locations.Insert(i, NewLocation(descriptor.Id));
            }
            else if (Locations[i].Provider != descriptor.Id)
            {
                Locations[i] = NewLocation(descriptor.Id);
            }

            var item = Locations[i];
            item.ProviderIndex = i;
            var name = descriptor.DisplayName;
            item.Update(
                name,
                descriptor.IsAuthenticated ? descriptor.AccountSummary : Loc.T(StringKeys.Shell.LocationSignIn),
                descriptor.IsAuthenticated
                    ? Loc.F(StringKeys.Shell.LocationSignedInA11y, name, descriptor.AccountSummary)
                    : Loc.F(StringKeys.Shell.LocationSignedOutA11y, name),
                descriptor.IsAuthenticated,
                isActive: inExplorer && i == activeIndex,
                isSecondaryActive: false);
        }

        // A provider that left the catalog.
        while (Locations.Count > providers.Count + 1)
        {
            Locations.RemoveAt(providers.Count);
        }

        if (Locations.Count == providers.Count)
        {
            Locations.Add(NewLocation(null));
        }

        var title = Loc.T(StringKeys.Shell.LocationThisComputer);
        var free = _shell.LocalExplorer.FreeSpaceLabel;
        Locations[^1].Update(
            title,
            free,
            $"{title}, {free}",
            isSignedIn: true,
            isActive: false,
            isSecondaryActive: inExplorer && _shell.IsLocalExplorerPanelVisible);
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // An empty name means "everything changed" (the interface language).
        if (!string.IsNullOrEmpty(e.PropertyName) && !RelevantShellProperties.Contains(e.PropertyName))
        {
            return;
        }

        RefreshLocations();
        OnPropertyChanged(nameof(IsSyncActive));
        OnPropertyChanged(nameof(IsSettingsActive));
        OnPropertyChanged(nameof(IsNewEnabled));
        RaiseStorageChanged();
    }

    private void OnProvidersChanged(object? sender, NotifyCollectionChangedEventArgs e) => RefreshLocations();

    private void OnSyncPanelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Sync.SyncPanelViewModel.FailingPairCount) or nameof(Sync.SyncPanelViewModel.HasFailingPairs))
        {
            OnPropertyChanged(nameof(FailingPairCount));
            OnPropertyChanged(nameof(HasFailingPairs));
            OnPropertyChanged(nameof(FailingPairsLabel));
        }
    }

    private void OnTransfersChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(TransferCount));
        OnPropertyChanged(nameof(HasTransfers));
    }

    private void OnLocalExplorerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Local.LocalExplorerViewModel.FreeSpaceLabel))
        {
            RefreshLocations();
        }
    }

    private void RaiseStorageChanged()
    {
        OnPropertyChanged(nameof(StorageLabel));
        OnPropertyChanged(nameof(StorageAccessibleName));
        OnPropertyChanged(nameof(StorageFraction));
        OnPropertyChanged(nameof(IsStorageMeterVisible));
    }

    private void OnLanguageChanged()
    {
        RefreshLocations();
        OnAllPropertiesChanged();
    }
}
