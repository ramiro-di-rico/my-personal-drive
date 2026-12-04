using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Providers;

namespace MyPersonalDrive.Services.Transfer;

/// <summary>One finished run of a drive-to-drive pair.</summary>
public sealed record RelayPairRunCompleted(RelayPair Pair, RelayRunResult Result);

/// <summary>
/// Runs drive-to-drive pairs on a fixed interval while the app is open
/// (docs/archive/PLAN-CLOUD-TRANSFER.md §4.4), one run at a time. A pair is due when it has never run or its
/// last run is at least <see cref="DefaultInterval"/> old; it runs only while enabled, not paused, and
/// with both of its accounts signed in. A pair waiting for a sign-in is simply not run: its status
/// stays what it was, and the UI says why from <c>isSignedIn</c>.
///
/// Same timing approach as <c>Sync.SyncScheduler</c>: a short tick on <see cref="TimeProvider"/> and a
/// due check per pair, so tests drive it with <see cref="TickAsync"/> and a fake clock rather than
/// real timers. The interval is fixed rather than scaled to scan time for now; a Proton source is a
/// full walk at a few seconds per folder (PLAN-LOCAL-SYNC.md Appendix A #11b), which half an hour
/// leaves ample room for.
/// </summary>
public sealed class RelayPairScheduler
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan DefaultTick = TimeSpan.FromSeconds(30);

    private readonly RelayStateStore _store;
    private readonly RelayPairRunner _runner;
    private readonly Func<ProviderId, ICloudDriveProvider?> _providerFor;
    private readonly Func<ProviderId, bool> _isSignedIn;
    private readonly TimeProvider _time;
    private readonly TimeSpan _interval;
    private readonly TimeSpan _tick;
    private readonly SemaphoreSlim _oneRunAtATime = new(1, 1);
    private CancellationTokenSource? _loopCts;
    private Task? _loop;

    /// <param name="providerFor">The signed-in session's provider for an account, or null when the app has none.</param>
    /// <param name="isSignedIn">Whether settings say the account is signed in (<c>AppSettings.IsProviderAuthenticated</c>).</param>
    public RelayPairScheduler(
        RelayStateStore store,
        RelayPairRunner runner,
        Func<ProviderId, ICloudDriveProvider?> providerFor,
        Func<ProviderId, bool> isSignedIn,
        TimeProvider? time = null,
        TimeSpan? interval = null,
        TimeSpan? tick = null)
    {
        _store = store;
        _runner = runner;
        _providerFor = providerFor;
        _isSignedIn = isSignedIn;
        _time = time ?? TimeProvider.System;
        _interval = interval ?? DefaultInterval;
        _tick = tick ?? DefaultTick;
    }

    /// <summary>Raised after every run, scheduled or not, on whatever thread the run finished on.</summary>
    public event EventHandler<RelayPairRunCompleted>? RunCompleted;

    /// <summary>Whether both of the pair's accounts are signed in and available to run it.</summary>
    public bool CanReach(RelayPair pair) => CanReach(pair.Source) && CanReach(pair.Destination);

    /// <summary>Whether this account is signed in and has a session in the app.</summary>
    public bool CanReach(ProviderId account) => _isSignedIn(account) && _providerFor(account) is not null;

    public void Start()
    {
        if (_loop is not null)
        {
            return;
        }

        _loopCts = new CancellationTokenSource();
        // On the pool, not on the caller's context: the app calls Start from the UI thread and, at
        // shutdown, blocks that same thread waiting for StopAsync. A loop whose continuations need
        // the UI thread could then never observe the cancellation and finish.
        var token = _loopCts.Token;
        _loop = Task.Run(() => LoopAsync(token), CancellationToken.None);
    }

    public async Task StopAsync()
    {
        if (_loopCts is null || _loop is null)
        {
            return;
        }

        // ConfigureAwait(false) for the same reason as Sync.SyncScheduler.StopAsync: the caller may be
        // blocking the UI thread on this.
        await _loopCts.CancelAsync().ConfigureAwait(false);
        try
        {
            await _loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        _loopCts.Dispose();
        _loopCts = null;
        _loop = null;
    }

    /// <summary>Runs every pair that is due now. The loop calls this each tick; tests call it directly.</summary>
    public async Task TickAsync(CancellationToken cancellationToken = default)
    {
        var now = _time.GetUtcNow();
        foreach (var pair in await _store.GetPairsAsync(cancellationToken))
        {
            if (pair.IsEnabled && !pair.IsPaused && CanReach(pair) && (pair.LastRunAt is not { } last || now - last >= _interval))
            {
                await RunPairAsync(pair, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Runs one pair now, paused or not — the user asked. Null when the pair no longer exists or one
    /// of its accounts isn't signed in.
    /// </summary>
    public async Task<RelayRunResult?> RunNowAsync(int pairId, CancellationToken cancellationToken = default)
    {
        var pair = (await _store.GetPairsAsync(cancellationToken)).FirstOrDefault(p => p.Id == pairId);
        return pair is null || !CanReach(pair) ? null : await RunPairAsync(pair, cancellationToken);
    }

    private async Task<RelayRunResult> RunPairAsync(RelayPair pair, CancellationToken cancellationToken)
    {
        await _oneRunAtATime.WaitAsync(cancellationToken);
        try
        {
            var result = await _runner.RunAsync(pair, _providerFor(pair.Source)!, _providerFor(pair.Destination)!, cancellationToken);
            RunCompleted?.Invoke(this, new RelayPairRunCompleted(pair, result));
            return result;
        }
        finally
        {
            _oneRunAtATime.Release();
        }
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                // A run records its own failure on the pair; anything that still escapes (the
                // database unreachable for a moment) must not end the loop for the whole session.
            }

            await Task.Delay(_tick, _time, cancellationToken);
        }
    }
}
