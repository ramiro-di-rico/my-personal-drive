using System.Collections.ObjectModel;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Localization;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Transfer;

namespace MyPersonalDrive.ViewModels.Sync;

/// <summary>
/// The Sync page's "Drive to drive" section (docs/archive/PLAN-CLOUD-TRANSFER.md T3c): every drive-to-drive
/// pair with its status, and run now / pause / remove. Refreshes itself after each run the
/// scheduler finishes, and writes what a run left behind (not copied, left alone, failed) to the CLI
/// log, one line per item, since a status line can only summarize.
/// </summary>
public sealed class RelayPairsViewModel : ObservableObject
{
    private readonly RelayStateStore _store;
    private readonly RelayPairScheduler _scheduler;
    private readonly Func<ProviderId, string> _displayName;
    private readonly Action<string>? _log;
    private readonly HashSet<int> _running = [];

    /// <param name="displayName">The account's name as the rest of the UI shows it.</param>
    /// <param name="log">Where per-item lines go after a run (the activity console).</param>
    public RelayPairsViewModel(RelayStateStore store, RelayPairScheduler scheduler, Func<ProviderId, string> displayName, Action<string>? log = null)
    {
        _store = store;
        _scheduler = scheduler;
        _displayName = displayName;
        _log = log;
        _scheduler.RunCompleted += (_, run) => Dispatcher.UIThread.Post(() => _ = OnRunCompletedAsync(run));
    }

    public ObservableCollection<RelayPairViewModel> Pairs { get; } = [];

    public bool HasPairs => Pairs.Count > 0;

    /// <summary>Asks before removing a pair; null removes without asking (tests).</summary>
    public Func<string, Task<bool>>? RequestConfirmationAsync { get; set; }

    public async Task RefreshAsync()
    {
        var pairs = await _store.GetPairsAsync();
        Pairs.Clear();
        foreach (var pair in pairs)
        {
            Pairs.Add(new RelayPairViewModel(pair, this));
        }

        OnPropertyChanged(nameof(HasPairs));
    }

    /// <summary>Adds a pair; false when that exact pair already exists.</summary>
    public async Task<bool> AddAsync(RelayPair pair)
    {
        try
        {
            await _store.AddPairAsync(pair);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19) // SQLITE_CONSTRAINT: the UNIQUE pair
        {
            return false;
        }

        await RefreshAsync();
        return true;
    }

    internal string Describe(ProviderId provider, string path) => $"{_displayName(provider)}: {path}";

    internal bool IsRunning(int pairId) => _running.Contains(pairId);

    internal bool CanReach(RelayPair pair) => _scheduler.CanReach(pair);

    /// <summary>The first of the pair's accounts that isn't signed in, for the "waiting for" status.</summary>
    internal string? MissingAccount(RelayPair pair)
        => !_scheduler.CanReach(pair.Source) ? _displayName(pair.Source)
            : !_scheduler.CanReach(pair.Destination) ? _displayName(pair.Destination)
            : null;

    /// <summary>A command that failed (the database unreachable, say) is told in the CLI log rather than lost.</summary>
    internal void ReportError(Exception ex) => _log?.Invoke(ex.DescribeForUser().Render());

    internal async Task RunNowAsync(RelayPairViewModel row)
    {
        _running.Add(row.Pair.Id);
        row.Refresh();
        try
        {
            await _scheduler.RunNowAsync(row.Pair.Id);
        }
        finally
        {
            _running.Remove(row.Pair.Id);
            await RefreshAsync();
        }
    }

    internal async Task TogglePauseAsync(RelayPairViewModel row)
    {
        await _store.SetPausedAsync(row.Pair.Id, !row.Pair.IsPaused);
        await RefreshAsync();
    }

    internal async Task RemoveAsync(RelayPairViewModel row)
    {
        if (RequestConfirmationAsync is { } confirm
            && !await confirm(Loc.F(StringKeys.RelayPairs.RemoveConfirm, row.SourceText, row.DestinationText)))
        {
            return;
        }

        await _store.RemovePairAsync(row.Pair.Id);
        await RefreshAsync();
    }

    private async Task OnRunCompletedAsync(RelayPairRunCompleted run)
    {
        if (_log is { } log)
        {
            var label = Describe(run.Pair.Source, run.Pair.SourcePath);
            foreach (var item in run.Result.NotCopied)
            {
                log(Loc.F(StringKeys.RelayPairs.LogNotCopied, label, item.Source.Path, RelayMessages.WhyNotCopied(item)));
            }

            foreach (var conflict in run.Result.Conflicts)
            {
                log(Loc.F(StringKeys.RelayPairs.LogConflict, label, conflict.RelativePath, Loc.T(conflict.Reason switch
                {
                    RelayConflictReason.DestinationChangedOutside => StringKeys.RelayPairs.ConflictDestinationChanged,
                    RelayConflictReason.ForeignContentInDeletedFolder => StringKeys.RelayPairs.ConflictForeignContent,
                    _ => StringKeys.RelayPairs.ConflictForeign,
                })));
            }

            foreach (var (path, error) in run.Result.Failures)
            {
                log(Loc.F(StringKeys.RelayPairs.LogFailure, label, path, error));
            }
        }

        await RefreshAsync();
    }
}

/// <summary>One drive-to-drive pair on the Sync page.</summary>
public sealed class RelayPairViewModel : ObservableObject
{
    private readonly RelayPairsViewModel _owner;

    public RelayPairViewModel(RelayPair pair, RelayPairsViewModel owner)
    {
        Pair = pair;
        _owner = owner;
        RunNowCommand = new AsyncCommand(() => _owner.RunNowAsync(this), () => !IsRunning && _owner.CanReach(Pair), onError: _owner.ReportError);
        TogglePauseCommand = new AsyncCommand(() => _owner.TogglePauseAsync(this), onError: _owner.ReportError);
        RemoveCommand = new AsyncCommand(() => _owner.RemoveAsync(this), () => !IsRunning, onError: _owner.ReportError);
    }

    public RelayPair Pair { get; }

    public string SourceText => _owner.Describe(Pair.Source, Pair.SourcePath);

    public string DestinationText => _owner.Describe(Pair.Destination, Pair.DestinationPath);

    public bool IsRunning => _owner.IsRunning(Pair.Id);

    public bool IsPaused => Pair.IsPaused;

    public string PauseText => Loc.T(Pair.IsPaused ? StringKeys.RelayPairs.Resume : StringKeys.RelayPairs.Pause);

    public bool HasProblem => !IsRunning && Pair.LastStatus is SyncPairStatus.PartialFailure or SyncPairStatus.Error;

    public string StatusText
    {
        get
        {
            if (IsRunning)
            {
                return Loc.T(StringKeys.RelayPairs.StatusRunning);
            }

            if (_owner.MissingAccount(Pair) is { } missing)
            {
                return Loc.F(StringKeys.RelayPairs.StatusSignIn, missing);
            }

            if (Pair.IsPaused)
            {
                return Loc.T(StringKeys.RelayPairs.StatusPaused);
            }

            var when = Pair.LastRunAt is { } at ? at.ToLocalTime().ToString("g", Localizer.Instance.Culture) : string.Empty;
            return Pair.LastStatus switch
            {
                SyncPairStatus.Ok => Loc.F(StringKeys.RelayPairs.StatusOk, when),
                SyncPairStatus.PartialFailure => Loc.F(StringKeys.RelayPairs.StatusPartial, when),
                SyncPairStatus.Error => Loc.F(StringKeys.RelayPairs.StatusError, when, Pair.LastError),
                _ => Loc.T(StringKeys.RelayPairs.StatusNever),
            };
        }
    }

    public AsyncCommand RunNowCommand { get; }

    public AsyncCommand TogglePauseCommand { get; }

    public AsyncCommand RemoveCommand { get; }

    /// <summary>Re-reads the running state; the owner calls it when a run starts.</summary>
    internal void Refresh()
    {
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(HasProblem));
        RunNowCommand.RaiseCanExecuteChanged();
        RemoveCommand.RaiseCanExecuteChanged();
    }
}
