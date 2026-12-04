using System.Collections.ObjectModel;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Sync;

using MyPersonalDrive.Services.Localization;

namespace MyPersonalDrive.ViewModels.Sync;

/// <summary>
/// Backs the Sync window: the list of configured pairs plus "add a pair" flow. See
/// docs/archive/PLAN-LOCAL-SYNC.md §12. All three directions and all four conflict policies are
/// selectable as of F2.
/// </summary>
public sealed class SyncPanelViewModel : ObservableObject
{
    /// <summary>
    /// One active account's sync machinery, grouped for the multi-account merge (P7 Phase A,
    /// docs/PLAN-CLOUD-PROVIDERS.md). The primary slot (index 0, built by the constructor) is what
    /// every existing single-account property/command still reads — <see cref="AddAccount"/> only
    /// ever appends, so nothing about the primary slot's behavior changes for callers that never
    /// call it (every existing test).
    /// </summary>
    private sealed record AccountSlot(string DisplayName, SyncStateStore StateStore, SyncExecutor Executor, SyncCrashRecovery CrashRecovery, SyncScheduler? Scheduler, SyncStatusService StatusService);

    private readonly List<AccountSlot> _slots = new();
    private LocalizedText _status = LocalizedText.None;
    private string _statusMessage;
    private bool _isBusy;
    private bool _hasRecovered;
    private string? _providerFilter;
    private AccountSlot? _activeSlotOverride;

    private AccountSlot Primary => _slots[0];

    /// <summary>
    /// Which account a newly-added pair targets — <see cref="Primary"/> (the account this panel
    /// was constructed with) until <see cref="SetActiveAccount"/> says otherwise. P7 Phase B
    /// (docs/PLAN-CLOUD-PROVIDERS.md) made which account the browser shows switchable at runtime;
    /// before that, "Primary" and "whichever account the user is currently looking at" were always
    /// the same account, so nothing here needed to track it separately. Falls back to
    /// <see cref="Primary"/> if the requested account isn't (or is no longer) registered, rather
    /// than throwing — a stale override must never crash "Add pair".
    /// </summary>
    private AccountSlot ActiveSlot => _activeSlotOverride ?? Primary;

    /// <summary>
    /// Called by <c>MainWindowViewModel.SwitchBrowserAccountAsync</c> whenever the browsed account
    /// changes, so a pair added afterward is created against the account the user is actually
    /// looking at — not always whichever account was "primary" at startup. A no-op for an unknown
    /// label (falls back to <see cref="Primary"/> via <see cref="ActiveSlot"/>).
    /// </summary>
    public void SetActiveAccount(string displayName)
    {
        _activeSlotOverride = _slots.FirstOrDefault(slot => slot.DisplayName == displayName);

        // The empty-state prompt names the account a new pair would target, so it has to follow
        // this (docs/archive/PLAN-UX-ROUND-2.md §13).
        OnPropertyChanged(nameof(EmptyStateMessage));
    }

    /// <param name="providerDisplayName">
    /// Named in a couple of user-facing strings ("Add a folder to start syncing it from…").
    /// Defaults to "Proton Drive" so every existing call site (tests above all) keeps working
    /// unchanged; the composition root passes the active provider's real name
    /// (docs/PLAN-CLOUD-PROVIDERS.md §5 item 3).
    /// </param>
    public SyncPanelViewModel(SyncStateStore stateStore, SyncExecutor executor, SyncCrashRecovery crashRecovery, SyncScheduler? scheduler = null, string providerDisplayName = "Proton Drive")
    {
        _statusMessage = string.Empty;
        Pairs = new ObservableCollection<SyncPairViewModel>();
        Pairs.CollectionChanged += (_, _) =>
        {
            RebuildProviderFilters();
            OnPropertyChanged(nameof(HasNoPairs));
        };
        AccountSyncToggles = new ObservableCollection<AccountSyncToggleViewModel>();
        ProviderFilters = new ObservableCollection<ProviderFilterViewModel>();

        // The sync view had no subscription at all, so every label in it — the pair directions,
        // the status lines, the account toggles, the filter chips — stayed in whichever language
        // the panel was built in until the pairs were reloaded (docs/archive/PLAN-UX-ROUND-3.md X8). Long
        // lived, like the window, so subscribing without unsubscribing is not a leak; the children
        // are told individually for the reason ObservableObject.RefreshLocalizedText explains.
        Localizer.Instance.LanguageChanged += (_, _) =>
        {
            _statusMessage = _status.IsEmpty ? string.Empty : _status.Render();
            OnAllPropertiesChanged();

            foreach (var child in Pairs.Cast<ObservableObject>().Concat(AccountSyncToggles).Concat(ProviderFilters))
            {
                child.RefreshLocalizedText();
            }
        };

        AddPairCommand = new AsyncCommand(() => AddPairAsync(), () => !IsBusy, ReportError);
        RefreshCommand = new AsyncCommand(LoadPairsAsync, () => !IsBusy, ReportError);
        ToggleAutomaticSyncCommand = new AsyncCommand(ToggleAutomaticSyncAsync, () => Primary.Scheduler is not null, ReportError);

        AddSlot(new AccountSlot(providerDisplayName, stateStore, executor, crashRecovery, scheduler, new SyncStatusService(stateStore, providerDisplayName)));
    }

    /// <summary>
    /// Registers a second (or later) active account's sync machinery alongside the primary one —
    /// P7 Phase A: Proton and OneDrive can both be configured and syncing at once. Its pairs merge
    /// into the same <see cref="Pairs"/> list (each row already knows which account it belongs to
    /// via <see cref="SyncPairViewModel"/>'s account label), and it gets its own independent
    /// <see cref="AccountSyncToggleViewModel"/> — pausing one account's automatic sync must not
    /// touch another's.
    /// </summary>
    /// <summary>
    /// Registers the slot only — it does <b>not</b> trigger a reload itself. <see cref="LoadPairsAsync"/>
    /// isn't safe to run concurrently with itself (it clears <see cref="Pairs"/> before rebuilding
    /// it), and every real caller adds every account before the first
    /// <see cref="InitializeAsync"/>/<see cref="RecoverFromPreviousRunAsync"/> call anyway (the
    /// composition root calls this synchronously for each account, then
    /// <c>MainWindowViewModel.InitializeAsync</c> loads the panel once, afterward). A caller that
    /// adds an account to an already-initialized panel should follow up with
    /// <see cref="RefreshCommand"/> itself.
    /// </summary>
    public void AddAccount(SyncStateStore stateStore, SyncExecutor executor, SyncCrashRecovery crashRecovery, SyncScheduler? scheduler, string providerDisplayName)
        => AddSlot(new AccountSlot(providerDisplayName, stateStore, executor, crashRecovery, scheduler, new SyncStatusService(stateStore, providerDisplayName)));

    private void AddSlot(AccountSlot slot)
    {
        _slots.Add(slot);
        AccountSyncToggles.Add(new AccountSyncToggleViewModel(slot.DisplayName, slot.Scheduler, slot.StateStore));

        if (slot.Scheduler is not null)
        {
            // A cycle the scheduler ran on its own still has to be reflected in the row the user
            // is looking at, or the panel would show stale "Up to date" times.
            slot.Scheduler.PairSynced += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                // The badges (docs/archive/PLAN-SYNC-VISIBILITY.md S6) are derived from rows this cycle
                // just rewrote, so the cached index has to go before anything re-reads it.
                slot.StatusService.Invalidate();
                _ = LoadPairsAsync();
            });
            slot.Scheduler.WatcherDegraded += (_, reason) => Dispatcher.UIThread.Post(() => SetStatus(LocalizedText.Verbatim($"{slot.DisplayName}: {reason}")));
        }
    }

    public ObservableCollection<SyncPairViewModel> Pairs { get; }

    /// <summary>One entry per active account (including the primary), for the per-account automatic-sync toggles — see <see cref="AccountSyncToggleViewModel"/>.</summary>
    public ObservableCollection<AccountSyncToggleViewModel> AccountSyncToggles { get; }

    /// <summary>
    /// The toggles actually worth showing: every provider gets a scheduler at startup whether or
    /// not it is configured, so the unfiltered collection reported five accounts as "activada"
    /// when only one was signed in (docs/archive/PLAN-UX-ROUND-2.md §11). <see cref="AccountSyncToggles"/>
    /// stays the unfiltered source of truth every existing caller reads, the same relationship
    /// <see cref="VisiblePairs"/> has to <see cref="Pairs"/>.
    /// </summary>
    public IEnumerable<AccountSyncToggleViewModel> VisibleAccountSyncToggles
        => AccountSyncToggles.Where(toggle => toggle.IsRelevant);

    /// <summary>Whether any account is signed in — hides the whole toggle row when none is.</summary>
    public bool HasVisibleAccountSyncToggles => AccountSyncToggles.Any(toggle => toggle.IsRelevant);

    /// <summary>
    /// The Sync window's "filter by account" chips (docs/PLAN-CLOUD-PROVIDERS.md P9) — empty (and
    /// hidden by the view) with a single account, where every pair obviously belongs to it already,
    /// same rule <see cref="SyncPairViewModel.AccountLabel"/> itself already follows.
    /// </summary>
    public ObservableCollection<ProviderFilterViewModel> ProviderFilters { get; }

    /// <summary>Whether the filter row has anything worth showing — false with a single account.</summary>
    public bool HasProviderFilters => ProviderFilters.Count > 0;

    /// <summary>
    /// <see cref="Pairs"/> narrowed to the active <see cref="ProviderFilters"/> chip, or every pair
    /// when none is active. <see cref="Pairs"/> itself stays the unfiltered source of truth every
    /// existing caller (including every test) already reads — this is purely a view of it, the same
    /// relationship <c>MainWindowViewModel.RootItems</c> has to its own unfiltered <c>_loadedItems</c>.
    /// </summary>
    public IEnumerable<SyncPairViewModel> VisiblePairs
        => _providerFilter is null ? Pairs : Pairs.Where(pair => pair.AccountLabel == _providerFilter);

    /// <summary>
    /// Whether any pair needs attention, for the badge on the sync tab. Reads <see cref="Pairs"/>
    /// and not <see cref="VisiblePairs"/> on purpose: a failure hidden by the active filter chip is
    /// still a failure, and the whole point of the badge is to be visible from the other views
    /// (docs/archive/PLAN-UX-ROUND-2.md §5).
    /// </summary>
    public bool HasFailingPairs => Pairs.Any(pair => pair.HasFailures);

    /// <summary>How many pairs need attention, for the count on the sidebar's Sync item. Counts every pair, like <see cref="HasFailingPairs"/>.</summary>
    public int FailingPairCount => Pairs.Count(pair => pair.HasFailures);

    public AsyncCommand AddPairCommand { get; }

    public AsyncCommand RefreshCommand { get; }

    public AsyncCommand ToggleAutomaticSyncCommand { get; }

    public bool IsAutomaticSyncRunning => Primary.Scheduler?.IsRunning ?? false;

    /// <summary>
    /// Whether a pair is mid-scan or mid-transfer right now. Distinct from
    /// <see cref="IsAutomaticSyncRunning"/>, which only says the scheduler loop is enabled —
    /// consulted before replacing the `proton-drive` binary, where "a transfer is in flight" and
    /// "automatic sync is switched on" are very different risks.
    /// </summary>
    public bool IsSyncInProgress => IsBusy || Pairs.Any(pair => pair.IsBusy);

    public string AutomaticSyncLabel => Loc.T(IsAutomaticSyncRunning ? StringKeys.Sync.AutoSyncOn : StringKeys.Sync.AutoSyncOff);

    /// <summary>The panel's status line — deferred, like every other one (docs/archive/PLAN-I18N.md §6.3).</summary>
    public string StatusMessage => _statusMessage;

    /// <summary>The unrendered form, so tests can assert on a key instead of on prose.</summary>
    internal LocalizedText StatusText => _status;

    private void SetStatus(LocalizedText text)
    {
        _status = text;
        SetProperty(ref _statusMessage, text.Render(), nameof(StatusMessage));
    }

    private void SetStatus(string key, params object?[] args) => SetStatus(LocalizedText.Of(key, args));

    /// <summary>
    /// Shown only while there are no pairs at all. It used to be the panel's initial
    /// <see cref="StatusMessage"/>, which meant it was still on screen underneath three configured
    /// pairs, and still named whichever account happened to be primary at startup even after the
    /// header switched to another one — while "Agregar par" really would have created a pair on
    /// that other account (docs/archive/PLAN-UX-ROUND-2.md §13).
    /// </summary>
    public string EmptyStateMessage
        => Loc.F(StringKeys.Sync.EmptyState, ActiveSlot.DisplayName);

    /// <summary>Whether <see cref="EmptyStateMessage"/> is worth showing.</summary>
    public bool HasNoPairs => Pairs.Count == 0;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                AddPairCommand.RaiseCanExecuteChanged();
                RefreshCommand.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>
    /// Prompts for a new pair's settings; null means the user canceled. Takes an optional prefill —
    /// the "Sync Selected Path..." context-menu action (docs/archive/INTERFACE_IMPROVEMENT_PLAN.md Task 6)
    /// already knows one side of the pair, the toolbar's plain "Add pair" button passes null.
    /// </summary>
    public Func<SyncPairPrefill?, Task<NewSyncPairRequest?>>? RequestNewPairAsync { get; set; }

    /// <summary>
    /// Lists a remote folder's children, for the "Add pair" dialog's remote folder picker.
    /// Wired to <see cref="Services.Providers.IDriveOperations.ListFolderAsync"/>; left null disables
    /// the picker button (the dialog falls back to typing the path by hand).
    /// </summary>
    public Func<string, CancellationToken, Task<IReadOnlyList<DriveItem>>>? GetRemoteFolderChildren { get; set; }

    /// <summary>Shown a dry-run plan; returns true if the user chose to run it immediately. Forwarded to every row.</summary>
    public Func<SyncPlan, IReadOnlyList<string>, Task<bool>>? RequestPreviewConfirmationAsync { get; set; }

    /// <summary>Shown the parked conflicts; returns a decision per queue row. Forwarded to every row.</summary>
    public Func<IReadOnlyList<QueuedSyncAction>, Task<IReadOnlyDictionary<long, ConflictResolution>>>? RequestConflictResolutionsAsync { get; set; }

    /// <summary>Shown a pair's failed queue rows; returns a decision per row. Forwarded to every row (docs/archive/PLAN-UX-ROUND-2.md §6).</summary>
    public Func<IReadOnlyList<SyncFailureViewModel>, Task<IReadOnlyDictionary<long, SyncFailureDecision>>>? RequestFailureReviewAsync { get; set; }

    /// <summary>Shown a pair's current direction/conflict policy; returns the new values, or null if canceled. Forwarded to every row.</summary>
    public Func<SyncPairViewModel, Task<EditSyncPairRequest?>>? RequestEditPairAsync { get; set; }

    /// <summary>
    /// A yes/no question. Returns false if no handler is attached — an unanswerable question must
    /// not be treated as consent.
    /// </summary>
    public Func<string, Task<bool>>? RequestConfirmationAsync { get; set; }

    private RelayPairsViewModel? _relayPairs;

    /// <summary>
    /// The "Drive to drive" section (docs/archive/PLAN-CLOUD-TRANSFER.md T3c). Set by the composition root;
    /// null leaves the section out, as in tests that don't build a relay.
    /// </summary>
    public RelayPairsViewModel? RelayPairs
    {
        get => _relayPairs;
        set => SetProperty(ref _relayPairs, value);
    }

    /// <summary>
    /// A blocking, must-be-dismissed notice — for a rejection the user needs to actually notice,
    /// not just <see cref="StatusMessage"/> quietly changing underneath a dialog that already
    /// closed. <see cref="SyncPairValidator"/>'s rejections (a direction change that would let a
    /// pair start overwriting a folder another pair uploads into, an overlapping new pair) are
    /// real, correct refusals — the gap this closes is that they were easy to miss, not that they
    /// were wrong (found live testing Google Drive's P10 phase: a rejected edit looked
    /// indistinguishable from a silently-failed save). Left null falls back to
    /// <see cref="StatusMessage"/> alone, same graceful-degradation shape as every other optional
    /// delegate here.
    /// </summary>
    public Func<string, Task>? RequestAlertAsync { get; set; }

    private async Task AlertAsync(string message) => await AlertAsync(LocalizedText.Verbatim(message));

    private async Task AlertAsync(LocalizedText message)
    {
        SetStatus(message);
        if (RequestAlertAsync is { } alert)
        {
            await alert(message.Render());
        }
    }

    public async Task InitializeAsync() => await LoadPairsAsync();

    /// <summary>
    /// docs/archive/PLAN-LOCAL-SYNC.md §7's startup step: requeue work a previous run died holding, and
    /// clear its half-downloaded temp files. Called once from the app's startup path (not from
    /// <see cref="InitializeAsync"/>, which runs every time the Sync window opens — re-running
    /// this while a sync is in flight would requeue rows that genuinely *are* running).
    /// </summary>
    public async Task RecoverFromPreviousRunAsync()
    {
        if (_hasRecovered)
        {
            return;
        }

        _hasRecovered = true;

        // Every active account's own leftovers, not just the primary's — a crash affects whichever
        // account was mid-transfer, which might not be the one currently on screen.
        var clearedMessages = new List<string>();
        foreach (var slot in _slots)
        {
            var cleared = await slot.CrashRecovery.RecoverAsync();
            if (cleared > 0)
            {
                clearedMessages.Add(Loc.Plural(StringKeys.Sync.RecoveryCleared, cleared, slot.DisplayName));
            }

            // Only after recovery: starting the loop first could hand a cycle a queue whose
            // 'Running' rows haven't been requeued yet. And only if the user hadn't switched
            // automatic sync off in a previous run — that choice is meant to outlive the process.
            if (slot.Scheduler is not null && await slot.StateStore.GetAutomaticSyncEnabledAsync())
            {
                slot.Scheduler.Start();
            }
        }

        if (clearedMessages.Count > 0)
        {
            SetStatus(StringKeys.Sync.RecoveryPrefix, string.Join(" ", clearedMessages));
        }

        RaiseAutomaticSyncState();
        foreach (var toggle in AccountSyncToggles)
        {
            toggle.RaiseState();
        }

        // Signing in or out changes which toggles are worth showing at all, not just their state.
        OnPropertyChanged(nameof(VisibleAccountSyncToggles));
        OnPropertyChanged(nameof(HasVisibleAccountSyncToggles));
    }

    private async Task ToggleAutomaticSyncAsync()
    {
        var scheduler = Primary.Scheduler;
        if (scheduler is null)
        {
            return;
        }

        if (scheduler.IsRunning)
        {
            await scheduler.StopAsync();
            await Primary.StateStore.SetAutomaticSyncEnabledAsync(false);
            SetStatus(StringKeys.Sync.AutoSyncPaused);
        }
        else
        {
            scheduler.Start();
            await Primary.StateStore.SetAutomaticSyncEnabledAsync(true);
            SetStatus(StringKeys.Sync.AutoSyncResumed);
        }

        RaiseAutomaticSyncState();
        // The primary slot's own AccountSyncToggleViewModel (AccountSyncToggles[0]) points at the
        // same scheduler/store this just changed — keep its displayed state in sync too, since a
        // caller might be bound to either surface.
        AccountSyncToggles[0].RaiseState();
    }

    private void RaiseAutomaticSyncState()
    {
        OnPropertyChanged(nameof(IsAutomaticSyncRunning));
        OnPropertyChanged(nameof(AutomaticSyncLabel));
    }

    private async Task LoadPairsAsync()
    {
        // Every path that changes a pair — adding, editing, pausing, removing, resolving a
        // conflict, retrying a failure — reloads through here, so this is the one place the
        // badges' cached indexes have to be dropped (docs/archive/PLAN-SYNC-VISIBILITY.md S6). Doing it
        // per call site would mean finding all of them, and the next one would be forgotten.
        InvalidateStatuses();

        IsBusy = true;
        try
        {
            Pairs.Clear();
            foreach (var slot in _slots)
            {
                var pairs = await slot.StateStore.GetPairsAsync();
                foreach (var pair in pairs)
                {
                    var row = AddPairViewModel(pair, slot);
                    await row.RefreshOutstandingAsync();
                }
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private SyncPairViewModel AddPairViewModel(SyncPair pair, AccountSlot slot)
    {
        // Only labeled once there's more than one active account — with a single account, every
        // row obviously belongs to it, and the label would be pure noise.
        var accountLabel = _slots.Count > 1 ? slot.DisplayName : "";
        var viewModel = new SyncPairViewModel(pair, slot.Executor, slot.StateStore, RemovePairViewModel, accountLabel)
        {
            RequestPreviewConfirmationAsync = RequestPreviewConfirmationAsync,
            RequestConflictResolutionsAsync = RequestConflictResolutionsAsync,
            RequestFailureReviewAsync = RequestFailureReviewAsync,
            RequestEditAsync = RequestEditPairAsync,
            ValidateEditAsync = async request
                => SyncPairValidator.ValidateEdit(pair, request.Direction, request.MirrorDeletes, await GetAllPairsAcrossAccountsAsync()),
            // A rejected edit (SyncPairValidator.ValidateEdit) routes through here —
            // fire-and-forget is fine, OnError itself is a synchronous Action<string>.
            OnError = message => _ = AlertAsync(message),
        };
        // The tab badge is a function of every pair's failure state, so it has to follow each
        // row's own notifications, not just the collection's.
        viewModel.PropertyChanged += OnPairPropertyChanged;
        Pairs.Add(viewModel);
        return viewModel;
    }

    private void RemovePairViewModel(SyncPairViewModel viewModel)
    {
        viewModel.PropertyChanged -= OnPairPropertyChanged;
        Pairs.Remove(viewModel);

        // Deleting one of two pairs that shared a folder leaves the survivor owning it alone, and
        // it should go back to plain one-way behavior rather than keeping a baseline and flagging
        // conflicts forever. Fire-and-forget with its own error routing: the removal itself already
        // succeeded, and a failure to clear a now-stale flag is not worth undoing it over — the next
        // add or remove recomputes from scratch anyway.
        _sharedFolderFlagRefresh = RefreshSharedLocalFolderFlagsSafelyAsync();
    }

    private Task _sharedFolderFlagRefresh = Task.CompletedTask;

    /// <summary>
    /// The fire-and-forget recompute started by the last pair removal, so a test can join it
    /// instead of racing it (docs/PLAN-TECH-DEBT.md B3.2). Internal and read-only: production code
    /// must keep not waiting on it — the comment above says why the removal is not held up by the
    /// flag recompute — and this only makes the work observable, it does not change when it runs.
    /// </summary>
    internal Task PendingSharedFolderFlagRefresh => _sharedFolderFlagRefresh;

    private async Task RefreshSharedLocalFolderFlagsSafelyAsync()
    {
        try
        {
            await RefreshSharedLocalFolderFlagsAsync();
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            SetStatus(StringKeys.Sync.SharedFolderFlagRefreshFailed, ex.Message);
        }
    }

    /// <summary>
    /// Recomputes <see cref="SyncPair.SharesLocalFolder"/> for every pair of every account, and
    /// writes back only the ones whose value actually changed.
    ///
    /// Derived from the full set rather than adjusted incrementally, and deliberately idempotent:
    /// it is the flag's single definition, so running it after any change — and it is run after
    /// every add and every remove — also repairs a value left stale by an interrupted earlier run.
    /// Two pairs sharing a folder is decided by <see cref="SyncPairValidator.NormalizeLocal"/>, the
    /// same comparison the validator refuses unsafe combinations with; a second, looser or stricter
    /// notion of "same folder" here would mark the wrong pairs.
    /// </summary>
    private async Task RefreshSharedLocalFolderFlagsAsync()
    {
        var byLocalPath = new Dictionary<string, int>(StringComparer.Ordinal);
        var loaded = new List<(SyncStateStore Store, SyncPair Pair, string LocalPath)>();

        foreach (var slot in _slots)
        {
            foreach (var pair in await slot.StateStore.GetPairsAsync())
            {
                var normalized = SyncPairValidator.NormalizeLocal(pair.LocalPath);
                byLocalPath[normalized] = byLocalPath.GetValueOrDefault(normalized) + 1;
                loaded.Add((slot.StateStore, pair, normalized));
            }
        }

        var changed = new List<int>();
        foreach (var (store, pair, normalized) in loaded)
        {
            var shares = byLocalPath[normalized] > 1;
            if (shares != pair.SharesLocalFolder)
            {
                await store.SetPairSharesLocalFolderAsync(pair.Id, shares);
                changed.Add(pair.Id);
            }
        }

        // The rows hand their SyncPair to the executor by value, so a row already on screen would
        // otherwise keep syncing with the old flag until the app restarted — unprotected, in the
        // case that matters. Only the ones that actually changed are re-read.
        foreach (var row in Pairs.Where(row => changed.Contains(row.Id)).ToList())
        {
            await row.ReloadAsync();
        }
    }

    private void OnPairPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SyncPairViewModel.HasFailures) or nameof(SyncPairViewModel.StatusText))
        {
            OnPropertyChanged(nameof(HasFailingPairs));
            OnPropertyChanged(nameof(FailingPairCount));
        }
    }

    /// <summary>
    /// Rebuilds the chip row from whatever is currently in <see cref="Pairs"/> — called whenever
    /// that collection changes (a load, an add, a remove), so the counts and the set of accounts
    /// offered never drift from what's actually shown.
    /// </summary>
    private void RebuildProviderFilters()
    {
        ProviderFilters.Clear();

        // Single-account labels are blank (SyncPairViewModel.AccountLabel's own rule) — grouping by
        // that would produce one useless "" chip. _slots.Count > 1 is the same "more than one
        // account" gate AccountLabel itself uses, so this stays consistent with what the rows
        // already display.
        if (_slots.Count <= 1)
        {
            _providerFilter = null;
            OnPropertyChanged(nameof(VisiblePairs));
            OnPropertyChanged(nameof(HasProviderFilters));
            return;
        }

        if (_providerFilter is not null && Pairs.All(pair => pair.AccountLabel != _providerFilter))
        {
            // The account this filter pointed at no longer has any pairs loaded (e.g. its last pair
            // was removed) — falling back to "Todos" keeps the list from silently going empty.
            _providerFilter = null;
        }

        ProviderFilters.Add(new ProviderFilterViewModel(null, Pairs.Count, ApplyProviderFilterAsync, ReportError)
        {
            IsActive = _providerFilter is null,
        });

        foreach (var slot in _slots)
        {
            var count = Pairs.Count(pair => pair.AccountLabel == slot.DisplayName);

            // A chip for an account with no pairs is a filter whose only outcome is an empty list.
            // Every provider in the catalog gets a slot whether or not it is configured, so before
            // this the row offered "OneDrive (0)" and "Google Drive (0)" next to the one account
            // that actually had pairs (docs/archive/PLAN-UX-ROUND-2.md §11.4).
            if (count == 0)
            {
                continue;
            }

            ProviderFilters.Add(new ProviderFilterViewModel(slot.DisplayName, count, ApplyProviderFilterAsync, ReportError)
            {
                IsActive = _providerFilter == slot.DisplayName,
            });
        }

        // With only one account actually holding pairs, "Todos (3) | Proton Drive (3)" offers a
        // choice between two identical lists. Same reasoning as the single-account gate above,
        // just applied to accounts that *have* pairs rather than accounts that exist.
        if (ProviderFilters.Count <= 2)
        {
            ProviderFilters.Clear();
            _providerFilter = null;
        }

        OnPropertyChanged(nameof(VisiblePairs));
        OnPropertyChanged(nameof(HasProviderFilters));
        OnPropertyChanged(nameof(HasFailingPairs));
        OnPropertyChanged(nameof(FailingPairCount));
    }

    private Task ApplyProviderFilterAsync(string? accountLabel)
    {
        // Clicking the active chip clears it, so the filter can always be undone from where it was
        // applied, not only from "Todos" — same behavior MainWindowViewModel's own kind filter has.
        _providerFilter = _providerFilter == accountLabel ? null : accountLabel;
        foreach (var chip in ProviderFilters)
        {
            chip.IsActive = chip.AccountLabel == _providerFilter;
        }

        OnPropertyChanged(nameof(VisiblePairs));
        return Task.CompletedTask;
    }

    /// <summary>
    /// Public (not just <see cref="AddPairCommand"/>) so the explorer's "Sync Selected Path..."
    /// context-menu action (docs/archive/INTERFACE_IMPROVEMENT_PLAN.md Task 6) can drive the exact same
    /// validated create flow with a prefill, rather than duplicating it.
    /// </summary>
    public async Task AddPairAsync(SyncPairPrefill? prefill = null)
    {
        var requester = RequestNewPairAsync;
        if (requester is null)
        {
            SetStatus(StringKeys.Sync.AddPairUnavailable);
            return;
        }

        var request = await requester(prefill);
        if (request is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            // Targets ActiveSlot — the account the user was actually browsing when they opened
            // this dialog (MainWindowViewModel.SwitchBrowserAccountAsync keeps it in sync via
            // SetActiveAccount), not always whichever account was "primary" at startup. Validated
            // against what's actually in the database, not the rows currently loaded in the panel
            // — the scheduler and other windows can have added pairs since.
            var targetSlot = ActiveSlot;
            var sameAccountPairs = await targetSlot.StateStore.GetPairsAsync();
            var allAccountPairs = await GetAllPairsAcrossAccountsAsync();
            var issue = SyncPairValidator.Validate(request.RemotePath, request.LocalPath, request.Direction, sameAccountPairs, allAccountPairs, request.MirrorDeletes)
                        ?? LocalFolderInspector.CheckWritable(request.LocalPath);
            if (issue is not null)
            {
                await AlertAsync(SyncIssuePresenter.Describe(issue));
                return;
            }

            if (!await ConfirmBusyFolderAsync(request, targetSlot))
            {
                SetStatus(StringKeys.Sync.AddPairCancelled);
                return;
            }

            var pair = await targetSlot.StateStore.CreatePairAsync(request.RemotePath, request.LocalPath, request.Direction, request.ConflictPolicy, mirrorDeletes: request.MirrorDeletes);

            // Marks both this pair and the one it now shares a folder with. Done after the insert
            // rather than passed into it so there is one implementation of the rule instead of two,
            // and the pair is re-read because the flag decides how the engine treats it from its
            // very first run (SyncPair.SharesLocalFolder).
            await RefreshSharedLocalFolderFlagsAsync();
            pair = await targetSlot.StateStore.GetPairAsync(pair.Id) ?? pair;
            AddPairViewModel(pair, targetSlot);
            SetStatus(StringKeys.Sync.AddPairAdded, pair.RemotePath, DirectionArrow(pair.Direction), pair.LocalPath);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19) // SQLITE_CONSTRAINT (the pair's UNIQUE(RemotePath, LocalPath))
        {
            SetStatus(StringKeys.Sync.AddPairDuplicate);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// §12's "warn if it already contains many files". Only asked for directions that would *send*
    /// those files: a `RemoteToLocal` pair never uploads, so the existing contents are only at risk
    /// of being moved to the local trash — which the mandatory preview shows before anything happens.
    /// For the other two directions "Run now" can be pressed without ever opening the preview, so
    /// this is the only place the user would find out.
    /// </summary>
    private async Task<bool> ConfirmBusyFolderAsync(NewSyncPairRequest request, AccountSlot targetSlot)
    {
        if (request.Direction == SyncDirection.RemoteToLocal)
        {
            return true;
        }

        var count = LocalFolderInspector.CountEntriesUpTo(request.LocalPath, LocalFolderInspector.BusyFolderThreshold + 1);
        if (count is null or <= LocalFolderInspector.BusyFolderThreshold)
        {
            return true;
        }

        var confirm = RequestConfirmationAsync;
        if (confirm is null)
        {
            return true; // no way to ask; creating the pair is still gated by the preview
        }

        return await confirm(Loc.F(
            StringKeys.Sync.BusyFolderConfirm,
            request.LocalPath,
            LocalFolderInspector.BusyFolderThreshold,
            targetSlot.DisplayName));
    }

    /// <summary>
    /// Every account's pairs, pooled — for <see cref="SyncPairValidator"/>'s local-overlap check,
    /// which has to see the whole picture: the local folder a pair points at is the same physical
    /// path no matter which account's row describes it.
    /// </summary>
    private async Task<IReadOnlyList<SyncPair>> GetAllPairsAcrossAccountsAsync()
    {
        var all = new List<SyncPair>();
        foreach (var slot in _slots)
        {
            all.AddRange(await slot.StateStore.GetPairsAsync());
        }

        return all;
    }

    /// <summary>Looks up the configured pair (if any) whose remote side is <paramref name="remotePath"/> — for the cloud pane's sync badges (docs/archive/INTERFACE_IMPROVEMENT_PLAN.md Task 6).</summary>
    /// <summary>
    /// Every account's status service, in registration order — the cross-account view the
    /// Properties dialog needs (docs/archive/PLAN-SYNC-VISIBILITY.md S5). This panel is the only object
    /// that holds every account's <see cref="SyncStateStore"/>, which is why the merge lives here
    /// and not inside a service that only ever sees one account.
    /// </summary>
    public IReadOnlyList<SyncStatusService> StatusServices => _slots.Select(slot => slot.StatusService).ToList();

    /// <summary>
    /// What every signed-in provider has to say about one item, for the Properties dialog
    /// (docs/archive/PLAN-SYNC-VISIBILITY.md S5). Either path may be null — a cloud row knows its remote
    /// path and a local row its local one — and a provider with no pair covering the item still
    /// gets a row, because "not synced with this one" is the answer the dialog is opened for.
    ///
    /// Reports the local side per pair rather than per account: one account can have several pairs
    /// pointing at the same folder, and rolling them into one line would hide which pair the status
    /// actually came from.
    /// </summary>
    public async Task<IReadOnlyList<SyncStatusRow>> DescribeSyncStatusAsync(string? remotePath, string? localPath, bool isFolder = true)
    {
        var rows = new List<SyncStatusRow>();
        foreach (var slot in _slots)
        {
            var lookups = new List<SyncStatusLookup>();
            if (remotePath is not null && await slot.StatusService.LookupRemoteAsync(remotePath) is { } remote)
            {
                lookups.Add(remote);
            }

            if (localPath is not null)
            {
                // A local path can match several of this account's pairs; a remote one cannot match
                // more than the single pair already added above (pairs never nest).
                lookups.AddRange((await slot.StatusService.LookupLocalAsync(localPath))
                    .Where(local => !lookups.Any(existing => existing.Index.Pair.Id == local.Index.Pair.Id)));
            }

            if (lookups.Count == 0)
            {
                rows.Add(new SyncStatusRow(
                    slot.DisplayName,
                    SyncNodeStatus.NotInPair,
                    Loc.T(StringKeys.SyncStatus.SectionNoPair),
                    null,
                    null));
                continue;
            }

            foreach (var lookup in lookups)
            {
                var pair = lookup.Index.Pair;

                // No fingerprint is passed: the dialog is asking each provider about an item whose
                // other side it has not listed, so the honest answer is what the last cycle left —
                // and the wording says exactly that.
                var status = lookup.Index.StatusAsOfLastCycle(lookup.RelativePath, isFolder);

                rows.Add(new SyncStatusRow(
                    slot.DisplayName,
                    status,
                    SyncStatusPresenter.Describe(status),
                    $"{pair.RemotePath} ↔ {pair.LocalPath}",
                    pair.LastSyncAt is { } at
                        ? Loc.F(StringKeys.SyncStatus.SectionLastSync, at.ToLocalTime().ToString("g", Loc.Culture))
                        : Loc.T(StringKeys.SyncStatus.AsOfLastSync)));
            }
        }

        return rows;
    }

    /// <summary>The status service of the account the browser is currently showing.</summary>    /// <summary>The status service of the account the browser is currently showing.</summary>
    public SyncStatusService ActiveStatusService => ActiveSlot.StatusService;

    /// <summary>
    /// Drops every cached index. Called after anything that changes what a badge should say but
    /// does not come from a scheduler cycle — adding, editing, pausing or removing a pair, and
    /// resolving a conflict or retrying a failure from the sync panel.
    /// </summary>
    public void InvalidateStatuses()
    {
        foreach (var slot in _slots)
        {
            slot.StatusService.Invalidate();
        }
    }

    public SyncPairViewModel? FindPairByRemotePath(string remotePath)
        => Pairs.FirstOrDefault(pair => PathsEqual(pair.RemotePath, remotePath));

    /// <summary>Looks up the configured pair (if any) whose local side is <paramref name="localPath"/> — for the local pane's sync badges.</summary>
    public SyncPairViewModel? FindPairByLocalPath(string localPath)
        => Pairs.FirstOrDefault(pair => PathsEqual(pair.LocalPath, localPath));

    /// <summary>
    /// The pair that <paramref name="remotePath"/> lives inside — the pair root itself, or any
    /// descendant of it. <see cref="FindPairByRemotePath"/> only matches the root exactly, which is
    /// all the row badges need; the properties dialog needs to answer "is this file synced, and to
    /// where" for a file several folders deep (docs/archive/PLAN-UX-ROUND-2.md §12).
    ///
    /// The longest matching root wins, so a nested pair beats the outer one it sits inside.
    /// </summary>
    public SyncPairViewModel? FindPairContainingRemotePath(string remotePath)
        => Pairs
            .Where(pair => IsAtOrUnder(remotePath, pair.RemotePath))
            .OrderByDescending(pair => pair.RemotePath.Length)
            .FirstOrDefault();

    /// <summary>The local-side counterpart of <see cref="FindPairContainingRemotePath"/>.</summary>
    public SyncPairViewModel? FindPairContainingLocalPath(string localPath)
        => Pairs
            .Where(pair => IsAtOrUnder(localPath, pair.LocalPath))
            .OrderByDescending(pair => pair.LocalPath.Length)
            .FirstOrDefault();

    // Segment-wise, not a bare StartsWith: "/my-files/Libros2" must not count as living inside
    // "/my-files/Libros".
    private static bool IsAtOrUnder(string path, string root)
    {
        var trimmedPath = path.TrimEnd('/', '\\');
        var trimmedRoot = root.TrimEnd('/', '\\');

        if (string.Equals(trimmedPath, trimmedRoot, StringComparison.Ordinal))
        {
            return true;
        }

        // Accept either separator so the same check serves the remote (always '/') and local
        // (OS-native) sides without either caller having to normalise first.
        return trimmedPath.StartsWith(trimmedRoot + "/", StringComparison.Ordinal)
            || trimmedPath.StartsWith(trimmedRoot + "\\", StringComparison.Ordinal);
    }

    private static bool PathsEqual(string a, string b)
        => string.Equals(a.TrimEnd('/', '\\'), b.TrimEnd('/', '\\'), StringComparison.Ordinal);

    private static string DirectionArrow(SyncDirection direction) => direction switch
    {
        SyncDirection.RemoteToLocal => "→",
        SyncDirection.LocalToRemote => "←",
        _ => "↔",
    };

    private void ReportError(Exception ex) => SetStatus(StringKeys.Status.UnexpectedError, ex.DescribeForUser().Render());
}
