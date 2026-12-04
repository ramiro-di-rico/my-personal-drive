using System.Collections.ObjectModel;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services;
using MyPersonalDrive.Services.Localization;
using MyPersonalDrive.Services.Sync;
using MyPersonalDrive.ViewModels.Sync;

namespace MyPersonalDrive.ViewModels.Local;

/// <summary>
/// The local pane of the dual-pane explorer (docs/archive/INTERFACE_IMPROVEMENT_PLAN.md Task 3) — the
/// filesystem-facing counterpart to the cloud pane already on <c>MainWindowViewModel</c>. Composed
/// into it the same way <c>FolderMetricsViewModel</c>/<c>SyncPanelViewModel</c> already are, rather
/// than folded into the parent VM directly: this is its own state machine (current path, listing,
/// hidden-files preference) with no cloud dependency.
/// </summary>
public sealed class LocalExplorerViewModel : ObservableObject
{
    private readonly LocalFileSystemService _service;
    private readonly AppSettingsService _settings;
    private readonly Action<Exception>? _onError;
    private readonly IPdfMergeService _pdfMerge;
    private string _currentPath;
    private bool _showHiddenFiles;
    private string _freeSpaceText = string.Empty;
    private bool _isLoading;
    private string? _statusMessage;
    private LocalizedText _statusText = LocalizedText.None;
    private string _searchText = string.Empty;
    private bool _hasRenderedListing;
    private string? _selectionAnchorPath;
    private DriveSortKey _sortKey;
    private bool _sortDescending;

    /// <summary>Everything the current folder holds, before filtering — mirrors <c>MainWindowViewModel._loadedItems</c>, and for the same reason: <see cref="Items"/> is a filtered view of this, never the source of truth for what's actually in the folder.</summary>
    private IReadOnlyList<DriveItem> _loadedItems = [];

    public LocalExplorerViewModel(
        LocalFileSystemService service,
        AppSettingsService settings,
        Action<Exception>? onError = null,
        IPdfMergeService? pdfMerge = null)
    {
        _service = service;
        // Optional with a real default, like MainWindowViewModel's preview loaders: tests hand in
        // a fake, the app gets the PdfPig-backed one without a container.
        _pdfMerge = pdfMerge ?? new PdfMergeService();
        _settings = settings;
        _onError = onError;
        HomePath = service.GetHomeDirectory();
        _currentPath = HomePath;
        var loaded = settings.Load();
        _showHiddenFiles = loaded.ShowHiddenLocalFiles;
        _sortKey = loaded.LocalSortKeyOrDefault();
        _sortDescending = loaded.LocalSortDescending;
        Items = new ObservableCollection<LocalNodeViewModel>();
        BreadcrumbItems = new ObservableCollection<BreadcrumbSegmentViewModel>();

        RefreshCommand = new AsyncCommand(() => NavigateAsync(_currentPath), () => !IsLoading, onError);
        GoHomeCommand = new AsyncCommand(() => NavigateAsync(HomePath), () => !IsLoading, onError);
        BackCommand = new AsyncCommand(GoBackAsync, () => !IsLoading && CanGoBack, onError);
        ToggleHiddenFilesCommand = new AsyncCommand(ToggleHiddenFilesAsync, () => !IsLoading, onError);
        SelectAllCommand = new AsyncCommand(SelectAllAsync, () => Items.Count > 0, onError);
        DeleteSelectedCommand = new AsyncCommand(DeleteSelectedAsync, () => SelectedCount > 0, onError);
        MergeSelectedCommand = new AsyncCommand(MergeSelectedAsync, () => SelectedMergeableCount >= 2, onError);
        ClearSearchCommand = new AsyncCommand(ClearSearchAsync, () => HasSearchText, onError);
        SortByNameCommand = new AsyncCommand(() => SortByAsync(DriveSortKey.Name), onError: onError);
        SortBySizeCommand = new AsyncCommand(() => SortByAsync(DriveSortKey.Size), onError: onError);
        SortByModifiedCommand = new AsyncCommand(() => SortByAsync(DriveSortKey.Modified), onError: onError);
        SortByKindCommand = new AsyncCommand(() => SortByAsync(DriveSortKey.Kind), onError: onError);

        // Long-lived, like the window itself, so subscribing without unsubscribing is not a leak.
        // Deliberately not done in ObservableObject: a row view model is recreated on every
        // listing, and the singleton would accumulate a handler per row (docs/archive/PLAN-I18N.md §3).
        Localizer.Instance.LanguageChanged += (_, _) =>
        {
            _statusMessage = _statusText.IsEmpty ? null : _statusText.Render();
            OnAllPropertiesChanged();

            // The rows are their own binding sources; the notification above does not reach them.
            foreach (var row in Items)
            {
                row.RefreshLocalizedText();
            }
        };
    }

    public ObservableCollection<LocalNodeViewModel> Items { get; }

    public ObservableCollection<BreadcrumbSegmentViewModel> BreadcrumbItems { get; }

    public string HomePath { get; }

    public string CurrentPath
    {
        get => _currentPath;
        private set => SetProperty(ref _currentPath, value);
    }

    private bool CanGoBack => !PathsEqual(CurrentPath, System.IO.Path.GetPathRoot(CurrentPath) ?? CurrentPath);

    public bool ShowHiddenFiles
    {
        get => _showHiddenFiles;
        private set => SetProperty(ref _showHiddenFiles, value);
    }

    public string FreeSpaceText
    {
        get => _freeSpaceText;
        private set
        {
            if (SetProperty(ref _freeSpaceText, value))
            {
                OnPropertyChanged(nameof(FreeSpaceLabel));
            }
        }
    }

    /// <summary>
    /// The free-space line as shown. The markup used to wrap <see cref="FreeSpaceText"/> in a
    /// <c>StringFormat</c> of "{0} free" — which had survived the round that made the interface
    /// Spanish (PLAN-UX-ROUND-2 U4) precisely because a format string inside a binding does not
    /// look like a literal.
    /// </summary>
    public string FreeSpaceLabel => Loc.F(StringKeys.Local.FreeSpace, FreeSpaceText);

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value))
            {
                RaiseEmptyStateChanged();
            }
        }
    }

    /// <summary>
    /// The local pane's status line. Same deferred shape as the cloud pane's
    /// (<c>MainWindowViewModel.StatusMessage</c>): the stored form is the key, so the line follows
    /// the language picker instead of being frozen (docs/archive/PLAN-I18N.md §6.3).
    /// </summary>
    public string? StatusMessage
    {
        get => _statusMessage;
        private set
        {
            _statusText = LocalizedText.Verbatim(value);
            SetProperty(ref _statusMessage, value);
        }
    }

    /// <summary>The unrendered form, so tests can assert on a key instead of on prose.</summary>
    internal LocalizedText StatusText => _statusText;

    private void SetStatus(LocalizedText text)
    {
        _statusText = text;
        var rendered = text.IsEmpty ? null : text.Render();
        SetProperty(ref _statusMessage, rendered, nameof(StatusMessage));
    }

    private void SetStatus(string key, params object?[] args) => SetStatus(LocalizedText.Of(key, args));

    private void SetStatusPlural(string keyPrefix, int count, params object?[] args)
        => SetStatus(LocalizedText.Plural(keyPrefix, count, args));

    public AsyncCommand RefreshCommand { get; }

    public AsyncCommand GoHomeCommand { get; }

    public AsyncCommand BackCommand { get; }

    public AsyncCommand ToggleHiddenFilesCommand { get; }

    public AsyncCommand SelectAllCommand { get; }

    public AsyncCommand DeleteSelectedCommand { get; }

    /// <summary>Joins the selected PDFs and images into one PDF in the current folder.</summary>
    public AsyncCommand MergeSelectedCommand { get; }

    /// <summary>Empties this pane's search box (docs/archive/PLAN-UX-ROUND-2.md §9).</summary>
    public AsyncCommand ClearSearchCommand { get; }

    public AsyncCommand SortByNameCommand { get; }

    public AsyncCommand SortBySizeCommand { get; }

    public AsyncCommand SortByModifiedCommand { get; }

    public AsyncCommand SortByKindCommand { get; }

    public DriveSortKey SortKey => _sortKey;

    public bool SortDescending => _sortDescending;

    public bool IsSortedByName => _sortKey == DriveSortKey.Name;

    public bool IsSortedBySize => _sortKey == DriveSortKey.Size;

    public bool IsSortedByModified => _sortKey == DriveSortKey.Modified;

    public bool IsSortedByKind => _sortKey == DriveSortKey.Kind;

    public string SortDirectionGlyph => _sortDescending ? "▼" : "▲";

    /// <summary>
    /// Same rule as the cloud pane's: choosing the active key flips the direction, a new key starts
    /// ascending — except size and date, where the reason to sort is usually the biggest or newest.
    /// Re-sorted from what was loaded, so the search filter keeps its rows.
    /// </summary>
    private Task SortByAsync(DriveSortKey key)
    {
        if (_sortKey == key)
        {
            _sortDescending = !_sortDescending;
        }
        else
        {
            _sortKey = key;
            _sortDescending = key is DriveSortKey.Size or DriveSortKey.Modified;
        }

        _settings.Update(s =>
        {
            s.LocalSortKey = _sortKey.ToString();
            s.LocalSortDescending = _sortDescending;
        });

        _loadedItems = DriveItemSorter.Sort(_loadedItems, _sortKey, _sortDescending);
        OnPropertyChanged(nameof(SortKey));
        OnPropertyChanged(nameof(SortDescending));
        OnPropertyChanged(nameof(IsSortedByName));
        OnPropertyChanged(nameof(IsSortedBySize));
        OnPropertyChanged(nameof(IsSortedByModified));
        OnPropertyChanged(nameof(IsSortedByKind));
        OnPropertyChanged(nameof(SortDirectionGlyph));
        RenderItems();
        return Task.CompletedTask;
    }

    /// <summary>How many rows are currently selected — docs/archive/INTERFACE_IMPROVEMENT_PLAN.md §2.2.</summary>
    public int SelectedCount => Items.Count(i => i.IsSelected);

    /// <summary>How many of the selected rows can go into a merge — PDFs and images alike (<see cref="PdfMergePolicy"/>). What gates <see cref="MergeSelectedCommand"/>. Folders and other kinds in the selection are simply not counted, the way the batch download already skips folders rather than refusing the whole action.</summary>
    public int SelectedMergeableCount => SelectedMergeables.Count;

    /// <summary>Whether the merge action is worth offering at all.</summary>
    public bool CanMergeSelected => SelectedMergeableCount >= 2;

    /// <summary>The selected mergeable files in listing order — the order the merge dialog opens with.</summary>
    private IReadOnlyList<LocalNodeViewModel> SelectedMergeables =>
        [.. Items.Where(i => i.IsSelected && !i.Item.IsFolder && PdfMergePolicy.CanMerge(i.Item.Name))];

    public bool HasMultipleSelected => SelectedCount > 1;

    public string SelectionSummaryText => SelectedCount switch
    {
        0 => string.Empty,
        1 => "1 elemento seleccionado",
        _ => $"{SelectedCount} elementos seleccionados",
    };

    /// <summary>A yes/no confirmation, used before permanently deleting a local item.</summary>
    public Func<string, Task<bool>>? RequestConfirmationAsync { get; set; }

    /// <summary>Set by the code-behind to <c>Views.Dialogs.PdfMergeDialog</c>; takes the selected file names in listing order and returns the page order and output name, or null if cancelled.</summary>
    public Func<IReadOnlyList<string>, string, Task<PdfMergeRequest?>>? RequestPdfMergeAsync { get; set; }

    /// <summary>Prompts for a new name given the current one; null/unchanged means cancelled.</summary>
    public Func<string, Task<string?>>? RequestRenameAsync { get; set; }

    public Func<string, Task>? RequestCopyToClipboardAsync { get; set; }

    /// <summary>
    /// Shows the Properties dialog — see <c>MainWindowViewModel.RequestShowPropertiesAsync</c>.
    /// The third argument is the per-provider sync section (docs/archive/PLAN-SYNC-VISIBILITY.md S5), which
    /// matters most here: a local folder can be mapped by several providers at once, and this is
    /// the only place that says which.
    /// </summary>
    public Func<string, IReadOnlyList<PropertyField>, IReadOnlyList<SyncStatusRow>, Task>? RequestShowPropertiesAsync { get; set; }

    /// <summary>Opens the "Add sync pair" wizard pre-filled with this row's local path.</summary>
    public Func<string, Task>? RequestSyncSelectedPathAsync { get; set; }

    /// <summary>Looks up the configured sync pair (if any) whose local side is a given path.</summary>
    public Func<string, SyncPairViewModel?>? FindSyncPairByPath { get; set; }

    /// <summary>
    /// What every provider has to say about one item, for the Properties dialog
    /// (docs/archive/PLAN-SYNC-VISIBILITY.md S5). Supplied by <c>MainWindowViewModel</c> for the same
    /// reason the lookup below is.
    /// </summary>
    public Func<string, bool, Task<IReadOnlyList<SyncStatusRow>>>? DescribeSyncStatusAsync { get; set; }

    /// <summary>
    /// Every pair, on every account, covering a local path — the badges' source
    /// (docs/archive/PLAN-SYNC-VISIBILITY.md S4). Supplied by <c>MainWindowViewModel</c> for the same
    /// reason <see cref="FindSyncPairByPath"/> is: this pane holds no reference to the sync panel,
    /// and the cross-account merge only exists there.
    /// </summary>
    public Func<string, Task<IReadOnlyList<SyncStatusLookup>>>? LookupSyncStatusesAsync { get; set; }

    /// <summary>
    /// The remote path a local path maps to, or null when it is outside every sync pair. Supplied
    /// by <c>MainWindowViewModel</c> so this pane needs no reference to the sync panel or to
    /// <c>PathMapper</c> (docs/archive/PLAN-UX-ROUND-2.md §12).
    /// </summary>
    public Func<string, string?>? FindRemotePathFor { get; set; }

    /// <summary>
    /// A quick filter over the current folder's file/folder names (case-insensitive substring,
    /// same rule as the cloud pane's own search — docs/archive/INTERFACE_IMPROVEMENT_PLAN.md §2.1's "Global
    /// Quick Search"). Reset on navigation: a search term belongs to the folder it was typed in, the
    /// same reasoning <c>MainWindowViewModel</c>'s kind filter already follows.
    /// </summary>
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                RenderItems();
                OnPropertyChanged(nameof(HasSearchText));
                OnPropertyChanged(nameof(SearchResultText));
                ClearSearchCommand.RaiseCanExecuteChanged();
            }
        }
    }

    private async Task ClearSearchAsync()
    {
        SearchText = string.Empty;
        await Task.CompletedTask;
    }

    /// <summary>
    /// Whether a search term is narrowing the list, for the clear button. A filter that hides rows
    /// without saying so — and with no way back but selecting the text and deleting it — was the
    /// specific complaint (docs/archive/PLAN-UX-ROUND-2.md §9).
    /// </summary>
    public bool HasSearchText => !string.IsNullOrWhiteSpace(_searchText);

    /// <summary>
    /// How many rows survived the search, phrased the way the kind chips already phrase their own
    /// counts. Empty when nothing is being searched, so the label costs no space in the common case.
    /// </summary>
    public string SearchResultText
    {
        get
        {
            if (!HasSearchText)
            {
                return string.Empty;
            }

            // Same plural key the cloud pane uses: this counter was two Spanish literals built by
            // hand, in an interface that ships English by default (docs/archive/PLAN-UX-ROUND-3.md X8).
            return Loc.Plural(StringKeys.Explorer.SearchResults, Items.Count);
        }
    }

    /// <summary>Best-effort: a home directory that can't be listed shows a status message, not a crash at startup.</summary>
    public async Task InitializeAsync()
    {
        try
        {
            await NavigateAsync(HomePath);
        }
        catch (Exception ex)
        {
            _onError?.Invoke(ex);
        }
    }

    public async Task NavigateAsync(string path)
    {
        IsLoading = true;
        StatusMessage = null;

        try
        {
            var items = await Task.Run(() => _service.ListDirectory(path, ShowHiddenFiles));
            _loadedItems = DriveItemSorter.Sort(items, _sortKey, _sortDescending);

            CurrentPath = path;
            // A search term belongs to the folder it was typed in — carrying it into the next one
            // would hide files the user never filtered, or make an unrelated folder look empty.
            // Set through the field, not the property: the property re-renders on its own, which
            // here would just repeat the render RenderItems() below already does.
            _searchText = string.Empty;
            OnPropertyChanged(nameof(SearchText));
            RenderItems();

            RebuildBreadcrumbs();
            FreeSpaceText = _service.AvailableFreeBytes(path) is { } bytes ? ByteSize.Format(bytes) : "—";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            SetStatus(StringKeys.Local.StatusOpenFailed, path, ex.Message);
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>
    /// The local pane's half of docs/archive/PLAN-UX-ROUND-3.md X3 — the same three situations as the cloud
    /// pane, minus the kind chips this pane does not have.
    /// </summary>
    public bool IsListingEmpty => _hasRenderedListing && !IsLoading && Items.Count == 0;

    /// <summary>The folder does have contents; the search box is hiding all of them.</summary>
    public bool IsListingFilteredToNothing => IsListingEmpty && _loadedItems.Count > 0;

    public string ListingEmptyTitle => Loc.T(IsListingFilteredToNothing
        ? StringKeys.Explorer.EmptyFilteredTitle
        : StringKeys.Explorer.EmptyFolderTitle);

    public string ListingEmptyDetail => IsListingFilteredToNothing
        ? Loc.F(StringKeys.Local.EmptyFilteredDetail, _loadedItems.Count.ToString("n0", Loc.Culture))
        : Loc.T(StringKeys.Local.EmptyFolderDetail);

    private void RaiseEmptyStateChanged()
    {
        OnPropertyChanged(nameof(IsListingEmpty));
        OnPropertyChanged(nameof(IsListingFilteredToNothing));
        OnPropertyChanged(nameof(ListingEmptyTitle));
        OnPropertyChanged(nameof(ListingEmptyDetail));
    }

    private void RenderItems()
    {
        var visible = string.IsNullOrWhiteSpace(_searchText)
            ? _loadedItems
            : _loadedItems.Where(item => item.Name.Contains(_searchText, StringComparison.OrdinalIgnoreCase)).ToList();

        _selectionAnchorPath = null;
        Items.Clear();
        foreach (var item in visible)
        {
            Items.Add(new LocalNodeViewModel(item, HandleRowClickAsync, SelectRowAsync, _onError, new LocalNodeSyncActions
            {
                FindSyncPair = i => FindSyncPairByPath?.Invoke(i.Path),
                SyncSelectedPathAsync = SyncSelectedPathAsync,
                CopyPathAsync = CopyPathAsync,
                RenameAsync = RenameItemAsync,
                DeleteAsync = DeleteItemAsync,
                ShowPropertiesAsync = ShowPropertiesAsync,
                RefreshPaneAsync = () => NavigateAsync(CurrentPath),
            }));
        }

        RaiseSelectionChanged();
        OnPropertyChanged(nameof(SearchResultText));

        // Fire and forget, like the cloud pane's badges: two database reads per covering pair, and
        // a row must paint without waiting on them.
        _ = AnnotateSyncStatusesAsync(Items.ToList());

        // See MainWindowViewModel.RenderItems: not before the first paint.
        _hasRenderedListing = true;
        RaiseEmptyStateChanged();
    }

    /// <summary>
    /// Re-asks for the badges of the rows already on screen, without re-listing the folder — what a
    /// sync cycle's completion triggers (docs/archive/PLAN-SYNC-VISIBILITY.md S6).
    /// </summary>
    public Task RefreshSyncStatusesAsync() => AnnotateSyncStatusesAsync(Items.ToList());

    /// <summary>
    /// Fills in each row's <see cref="LocalNodeViewModel.SyncStatus"/>
    /// (docs/archive/PLAN-SYNC-VISIBILITY.md S4). One lookup per row rather than one per pane, because a
    /// local folder's children can each sit under a different set of pairs — the lookup itself is
    /// a cached in-memory match, so the cost is the two reads per pair, once.
    /// </summary>
    private async Task AnnotateSyncStatusesAsync(IReadOnlyList<LocalNodeViewModel> rows)
    {
        var lookupAsync = LookupSyncStatusesAsync;
        if (lookupAsync is null || rows.Count == 0)
        {
            return;
        }

        foreach (var row in rows)
        {
            IReadOnlyList<SyncStatusLookup> lookups;
            try
            {
                lookups = await lookupAsync(row.Item.Path);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Contention over cache.db, or a pane that went away mid-flight. A badge is never
                // worth surfacing an error for.
                return;
            }

            var statuses = lookups
                .Select(lookup => (lookup.AccountLabel, Status: row.IsFolder
                    ? lookup.Index.StatusForFolder(lookup.RelativePath, [], SyncSide.Local)
                    : lookup.Index.StatusForFile(lookup.RelativePath, LocalFingerprintOf(row.Item, lookup.RelativePath), SyncSide.Local)))
                .ToList();

            var (status, context) = Aggregate(statuses);
            row.SyncStatusContext = context;
            row.SyncStatus = status;
        }
    }

    /// <summary>
    /// One badge for N providers (docs/archive/PLAN-SYNC-VISIBILITY.md §4): all settled is settled, any
    /// state demanding attention wins by <see cref="SyncStatusPrecedence"/>, and a mix of settled
    /// and merely-unsynced reads as partially synced — with the counts in the tooltip, because
    /// "partially" without "2 of 3" leaves the user to go looking.
    /// </summary>
    internal static (SyncNodeStatus Status, string? Context) Aggregate(IReadOnlyList<(string Account, SyncNodeStatus Status)> statuses)
    {
        if (statuses.Count == 0)
        {
            return (SyncNodeStatus.NotInPair, null);
        }

        if (statuses.Count == 1)
        {
            return (statuses[0].Status, statuses[0].Account);
        }

        var settled = statuses.Count(entry => SyncStatusPrecedence.IsSettled(entry.Status));
        var localizer = Localizer.Instance;
        var counts = localizer.F(StringKeys.SyncStatus.ProviderCounts, settled.ToString(localizer.Culture), statuses.Count.ToString(localizer.Culture));
        if (settled == statuses.Count)
        {
            return (SyncNodeStatus.Synced, string.Join(", ", statuses.Select(entry => entry.Account)));
        }

        var worst = SyncStatusPrecedence.Max(statuses.Select(entry => entry.Status), SyncNodeStatus.Unknown);
        if (settled > 0 && SyncStatusPrecedence.RankOf(worst) >= SyncStatusPrecedence.RankOf(SyncNodeStatus.PartiallySynced))
        {
            return (SyncNodeStatus.PartiallySynced, counts);
        }

        return (worst, counts);
    }

    /// <summary>
    /// The local row as the engine sees it. No content hash: hashing a file to draw a badge is
    /// exactly the kind of work docs/archive/PLAN-SYNC-VISIBILITY.md §8 rules out, so the comparison falls
    /// back to size and mtime — the same fallback the reconciler uses when a hash is missing.
    /// </summary>
    private static NodeFingerprint LocalFingerprintOf(DriveItem item, string relativePath)
        => new(relativePath, item.IsFolder, item.Size, item.ModifiedAt, null, null);

    /// <summary>
    /// A plain click (no modifier): activates like before Task 2.2 existed — selects just this row,
    /// then opens it if it's a folder — but now also clears any multi-selection, the same way a
    /// plain click always resets a file manager's selection to "just this one."
    /// </summary>
    private async Task HandleRowClickAsync(DriveItem item)
    {
        SelectSingle(item.Path);

        if (item.IsFolder)
        {
            await NavigateAsync(item.Path);
        }
    }

    /// <summary>
    /// A plain click: selection only, matching the cloud pane (docs/archive/PLAN-UX-ROUND-3.md X2).
    /// Opening a folder is the double click.
    /// </summary>
    private async Task SelectRowAsync(DriveItem item)
    {
        SelectSingle(item.Path);
        await Task.CompletedTask;
    }

    private void SelectSingle(string path)
    {
        foreach (var node in Items)
        {
            node.IsSelected = node.Item.Path == path;
        }

        _selectionAnchorPath = path;
        RaiseSelectionChanged();
    }

    /// <summary>Ctrl/Cmd+Click: adds or removes just this row, leaving every other row's selection untouched.</summary>
    public void ToggleSelection(LocalNodeViewModel node)
    {
        node.IsSelected = !node.IsSelected;
        _selectionAnchorPath = node.Item.Path;
        RaiseSelectionChanged();
    }

    /// <summary>Shift+Click: selects the contiguous run between the last-touched row (the anchor) and this one, replacing whatever was selected before — standard file-manager range-select.</summary>
    public void SelectRange(LocalNodeViewModel target)
    {
        var items = Items;
        var anchorIndex = _selectionAnchorPath is null ? -1 : IndexOfPath(items, _selectionAnchorPath);
        var targetIndex = items.IndexOf(target);
        if (anchorIndex < 0 || targetIndex < 0)
        {
            SelectSingle(target.Item.Path);
            return;
        }

        var (lo, hi) = anchorIndex <= targetIndex ? (anchorIndex, targetIndex) : (targetIndex, anchorIndex);
        for (var i = 0; i < items.Count; i++)
        {
            items[i].IsSelected = i >= lo && i <= hi;
        }

        RaiseSelectionChanged();
    }

    private static int IndexOfPath(ObservableCollection<LocalNodeViewModel> items, string path)
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].Item.Path == path)
            {
                return i;
            }
        }

        return -1;
    }

    private Task SelectAllAsync()
    {
        foreach (var node in Items)
        {
            node.IsSelected = true;
        }

        _selectionAnchorPath = Items.Count > 0 ? Items[0].Item.Path : null;
        RaiseSelectionChanged();
        return Task.CompletedTask;
    }

    private void RaiseSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(HasMultipleSelected));
        OnPropertyChanged(nameof(SelectionSummaryText));
        OnPropertyChanged(nameof(SelectedMergeableCount));
        OnPropertyChanged(nameof(CanMergeSelected));
        SelectAllCommand.RaiseCanExecuteChanged();
        DeleteSelectedCommand.RaiseCanExecuteChanged();
        MergeSelectedCommand.RaiseCanExecuteChanged();
    }

    /// <summary>
    /// Joins the selected PDFs and images into one new PDF in the current folder. Locally there is
    /// nothing to download: the files are already on disk, so this is the dialog, the merge, and a
    /// refresh.
    /// </summary>
    private async Task MergeSelectedAsync()
    {
        var selected = SelectedMergeables;
        if (selected.Count < 2)
        {
            SetStatus(StringKeys.PdfMerge.StatusSelectTwoFiles);
            return;
        }

        var prompt = RequestPdfMergeAsync;
        if (prompt is null)
        {
            return;
        }

        var request = await prompt([.. selected.Select(s => s.Item.Name)], DefaultMergeName(selected[0].Item.Name));
        if (request is null)
        {
            SetStatus(StringKeys.PdfMerge.StatusCancelled);
            return;
        }

        var sources = request.SourceOrder.Select(i => selected[i].Item.Path).ToList();
        var outputPath = Path.Combine(CurrentPath, request.OutputName);

        try
        {
            IsLoading = true;
            SetStatus(StringKeys.PdfMerge.StatusMerging, sources.Count);
            var pages = await _pdfMerge.MergeAsync(sources, outputPath);

            // Refresh first, then report: NavigateAsync clears StatusMessage on entry, so setting
            // the status before the refresh would show the merged file and no word about it.
            await NavigateAsync(CurrentPath);
            SetStatusPlural(StringKeys.PdfMerge.StatusDone, pages, request.OutputName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Same catch set as DeleteSelectedAsync, plus InvalidOperationException for the
            // "not a readable PDF" case PdfMergeService reports. Anything else is a bug and
            // belongs on the AsyncCommand's onError, not swallowed here.
            // Not followed by a refresh: PdfMergeService writes the output in one go, so a failed
            // merge left the folder exactly as the listing already shows it — and refreshing here
            // would clear this very message.
            SetStatus(StringKeys.PdfMerge.StatusFailed, ex.DescribeForUser().Render());
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>Pre-fills the dialog with a name derived from the first source, so the box is never empty and never proposes overwriting a source outright.</summary>
    private static string DefaultMergeName(string firstSourceName) =>
        $"{Path.GetFileNameWithoutExtension(firstSourceName)}-merged.pdf";

    /// <summary>The batch counterpart to <see cref="DeleteItemAsync"/> — one confirmation for the whole selection, then each item deleted independently so one failure doesn't abandon the rest.</summary>
    private async Task DeleteSelectedAsync()
    {
        var selected = Items.Where(i => i.IsSelected).ToList();
        if (selected.Count == 0)
        {
            return;
        }

        var confirm = RequestConfirmationAsync;
        var question = selected.Count == 1
            ? Loc.F(StringKeys.Local.ConfirmDeleteOne, selected[0].DisplayName)
            : Loc.Plural(StringKeys.Local.ConfirmDeleteMany, selected.Count);

        if (confirm is not null && !await confirm(question))
        {
            SetStatus(StringKeys.Local.StatusDeleteCancelled);
            return;
        }

        var failures = new List<string>();
        foreach (var node in selected)
        {
            try
            {
                _service.Delete(node.Item.Path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failures.Add($"{node.DisplayName}: {ex.Message}");
            }
        }

        SetStatus(failures.Count == 0
            ? LocalizedText.Plural(StringKeys.Local.StatusDeletedMany, selected.Count)
            : LocalizedText.Of(StringKeys.Local.StatusDeletedPartial, selected.Count - failures.Count, selected.Count, string.Join("; ", failures)));

        await NavigateAsync(CurrentPath);
    }

    private Task GoBackAsync()
    {
        var parent = System.IO.Path.GetDirectoryName(CurrentPath.TrimEnd(System.IO.Path.DirectorySeparatorChar));
        return string.IsNullOrEmpty(parent) ? Task.CompletedTask : NavigateAsync(parent);
    }

    private Task ToggleHiddenFilesAsync()
    {
        ShowHiddenFiles = !ShowHiddenFiles;
        _settings.Update(s => s.ShowHiddenLocalFiles = ShowHiddenFiles);
        return NavigateAsync(CurrentPath);
    }

    private void RebuildBreadcrumbs()
    {
        BreadcrumbItems.Clear();

        var root = System.IO.Path.GetPathRoot(CurrentPath) ?? CurrentPath;
        var segments = new List<(string Label, string Path)> { (root, root) };

        var relative = CurrentPath[root.Length..].Trim(System.IO.Path.DirectorySeparatorChar);
        if (!string.IsNullOrEmpty(relative))
        {
            // Combine from the untouched root, not a trimmed copy: trimming "/" itself down to ""
            // would turn every combine below into a relative path ("tmp" instead of "/tmp").
            var accumulated = root;
            foreach (var part in relative.Split(System.IO.Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                accumulated = System.IO.Path.Combine(accumulated, part);
                segments.Add((part, accumulated));
            }
        }

        foreach (var (label, path) in segments)
        {
            var isCurrent = PathsEqual(path, CurrentPath);
            BreadcrumbItems.Add(new BreadcrumbSegmentViewModel(label, path, isCurrent, NavigateAsync, _onError));
        }
    }

    private static bool PathsEqual(string a, string b)
        => string.Equals(a.TrimEnd(System.IO.Path.DirectorySeparatorChar), b.TrimEnd(System.IO.Path.DirectorySeparatorChar), StringComparison.Ordinal);

    /// <summary>Permanently deletes a local file/folder — there is no local trash to fall back into, so this always confirms first.</summary>
    public async Task DeleteItemAsync(DriveItem item)
    {
        var confirm = RequestConfirmationAsync;
        var question = Loc.F(
            item.IsFolder ? StringKeys.Local.ConfirmDeleteFolder : StringKeys.Local.ConfirmDeleteOne,
            item.Name);

        if (confirm is not null && !await confirm(question))
        {
            SetStatus(StringKeys.Local.StatusDeleteCancelledOne, item.Name);
            return;
        }

        try
        {
            _service.Delete(item.Path);
            SetStatus(StringKeys.Local.StatusDeletedOne, item.Name);
            await NavigateAsync(CurrentPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus(StringKeys.Local.StatusDeleteFailed, item.Name, ex.Message);
        }
    }

    public async Task RenameItemAsync(DriveItem item)
    {
        var requester = RequestRenameAsync;
        if (requester is null)
        {
            SetStatus(StringKeys.Status.RenameUnavailable);
            return;
        }

        var newName = await requester(item.Name);
        if (string.IsNullOrWhiteSpace(newName) || newName == item.Name)
        {
            return;
        }

        try
        {
            _service.Rename(item.Path, newName);
            SetStatus(StringKeys.Status.RenameDone, item.Name, newName);
            await NavigateAsync(CurrentPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus(StringKeys.Local.StatusRenameFailed, item.Name, ex.Message);
        }
    }

    public async Task CopyPathAsync(DriveItem item)
    {
        var copy = RequestCopyToClipboardAsync;
        if (copy is null)
        {
            SetStatus(StringKeys.Status.CopyUnavailable);
            return;
        }

        await copy(item.Path);
        StatusMessage = $"Ruta copiada: {item.Path}";
    }

    public async Task SyncSelectedPathAsync(DriveItem item)
    {
        if (!item.IsFolder)
        {
            return;
        }

        var handler = RequestSyncSelectedPathAsync;
        if (handler is null)
        {
            SetStatus(StringKeys.Local.StatusSyncUnavailable);
            return;
        }

        await handler(item.Path);
    }

    public async Task ShowPropertiesAsync(DriveItem item)
    {
        var show = RequestShowPropertiesAsync;
        if (show is null)
        {
            return;
        }

        var fields = new List<PropertyField>
        {
            new(Loc.T(StringKeys.Common.Name), item.Name),
            new(Loc.T(StringKeys.Common.Path), item.Path, IsCopyable: true),
            new(Loc.T(StringKeys.Common.Type), Loc.T(item.IsFolder ? StringKeys.Common.Folder : StringKeys.Common.File)),
        };

        // The mirror of the remote pane's "Ruta local" (docs/archive/PLAN-UX-ROUND-2.md §12). These two
        // panes were made consistent by construction in §10; shipping half of this feature would
        // put the asymmetry straight back.
        if (FindRemotePathFor?.Invoke(item.Path) is { } remotePath)
        {
            fields.Add(new PropertyField(Loc.T(StringKeys.Explorer.RemotePath), remotePath, IsCopyable: true));
        }

        if (item.Size is not null)
        {
            fields.Add(new PropertyField(Loc.T(StringKeys.Common.Size), ByteSize.Format(item.Size.Value)));
        }

        if (item.ModifiedAt is not null)
        {
            fields.Add(new PropertyField(Loc.T(StringKeys.Common.Modified), item.ModifiedAt.Value.ToLocalTime().ToString("g", Loc.Culture)));
        }

        var statuses = DescribeSyncStatusAsync is null
            ? []
            : await DescribeSyncStatusAsync(item.Path, item.IsFolder);

        await show(item.Name, fields, statuses);
    }
}
