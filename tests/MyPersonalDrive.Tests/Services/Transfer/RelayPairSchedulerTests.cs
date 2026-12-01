using Microsoft.Data.Sqlite;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Providers.GoogleDrive;
using MyPersonalDrive.Services.Providers.OneDrive;
using MyPersonalDrive.Services.Transfer;
using MyPersonalDrive.Tests.Fakes;
using Xunit;

namespace MyPersonalDrive.Tests.Services.Transfer;

/// <summary><see cref="RelayPairScheduler"/>: which pairs run, and when, against a fake clock.</summary>
public sealed class RelayPairSchedulerTests : IDisposable
{
    private readonly FolderBackedDrive _google = new(ProviderId.GoogleDrive, RemoteHashAlgorithm.Sha256, new GoogleDrivePathSyntax());
    private readonly FolderBackedDrive _oneDrive = new(ProviderId.OneDrive, RemoteHashAlgorithm.QuickXor, new OneDrivePathSyntax());
    private readonly string _appFolder = Directory.CreateTempSubdirectory("MyPersonalDrive.Tests.RelayScheduler").FullName;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly RelayStateStore _store;
    private readonly HashSet<ProviderId> _signedIn = [ProviderId.GoogleDrive, ProviderId.OneDrive];
    private readonly List<RelayPairRunCompleted> _runs = [];
    private readonly RelayPairScheduler _scheduler;

    public RelayPairSchedulerTests()
    {
        _store = new RelayStateStore(Path.Combine(_appFolder, "cache.db"));
        var runner = new RelayPairRunner(_store, new CloudFileRelay(new RelayStaging(_appFolder, _ => null)), _time);
        _scheduler = new RelayPairScheduler(
            _store, runner,
            id => id switch { ProviderId.GoogleDrive => _google, ProviderId.OneDrive => _oneDrive, _ => null },
            _signedIn.Contains,
            _time,
            interval: TimeSpan.FromMinutes(30));
        _scheduler.RunCompleted += (_, run) => _runs.Add(run);
        _google.Put("/Photos/a.jpg", "a");
        Directory.CreateDirectory(_oneDrive.LocalPathOf("/Backup"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _google.Dispose();
        _oneDrive.Dispose();
        try
        {
            Directory.Delete(_appFolder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private Task<RelayPair> AddPair(bool paused = false)
        => _store.AddPairAsync(new RelayPair(0, ProviderId.GoogleDrive, "/Photos", ProviderId.OneDrive, "/Backup", IsPaused: paused));

    [Fact]
    public async Task ANewPair_RunsOnTheFirstTick_ThenWaitsForTheInterval()
    {
        await AddPair();

        await _scheduler.TickAsync();
        _time.Advance(TimeSpan.FromMinutes(10));
        await _scheduler.TickAsync();
        _time.Advance(TimeSpan.FromMinutes(25));
        await _scheduler.TickAsync();

        Assert.Equal(2, _runs.Count);
        Assert.Equal(1, _runs[0].Result.Relayed);
        Assert.Equal(0, _runs[1].Result.Relayed);
    }

    [Fact]
    public async Task APausedPair_IsNotScheduled_ButRunsWhenAskedTo()
    {
        var pair = await AddPair(paused: true);

        await _scheduler.TickAsync();
        Assert.Empty(_runs);

        var result = await _scheduler.RunNowAsync(pair.Id);
        Assert.Equal(1, result!.Relayed);
    }

    [Fact]
    public async Task APairWithAnAccountSignedOut_IsNotRun_AndKeepsItsStatus()
    {
        var pair = await AddPair();
        _signedIn.Remove(ProviderId.OneDrive);

        await _scheduler.TickAsync();

        Assert.Empty(_runs);
        Assert.False(_scheduler.CanReach(pair));
        Assert.Null(await _scheduler.RunNowAsync(pair.Id));
        Assert.Equal(SyncPairStatus.Never, Assert.Single(await _store.GetPairsAsync()).LastStatus);
    }
}
