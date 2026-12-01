using Microsoft.Data.Sqlite;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Transfer;
using Xunit;

namespace MyPersonalDrive.Tests.Services.Transfer;

public sealed class RelayStateStoreTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"mypersonaldrive-relaystate-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            File.Delete(_dbPath);
        }
        catch (IOException)
        {
        }
    }

    private static readonly DateTimeOffset At = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task APair_RoundTrips_WithBothProvidersAndPaths()
    {
        var store = new RelayStateStore(_dbPath);

        var added = await store.AddPairAsync(new RelayPair(0, ProviderId.GoogleDrive, "/Photos", ProviderId.Proton, "/my-files/Backup/Photos", MirrorDeletes: false));

        var pair = Assert.Single(await store.GetPairsAsync());
        Assert.Equal(added, pair);
        Assert.True(pair.Id > 0);
        Assert.Equal(SyncPairStatus.Never, pair.LastStatus);
        Assert.False(pair.MirrorDeletes);
    }

    [Fact]
    public async Task TheSamePairTwice_IsRefused()
    {
        var store = new RelayStateStore(_dbPath);
        var pair = new RelayPair(0, ProviderId.OneDrive, "/A", ProviderId.Proton, "/my-files/A");
        await store.AddPairAsync(pair);

        await Assert.ThrowsAsync<SqliteException>(() => store.AddPairAsync(pair));
    }

    [Fact]
    public async Task RunResultAndPause_AreRecorded()
    {
        var store = new RelayStateStore(_dbPath);
        var pair = await store.AddPairAsync(new RelayPair(0, ProviderId.OneDrive, "/A", ProviderId.Proton, "/my-files/A"));

        await store.UpdateRunResultAsync(pair.Id, At, SyncPairStatus.PartialFailure, "2 files failed");
        await store.SetPausedAsync(pair.Id, true);

        var stored = Assert.Single(await store.GetPairsAsync());
        Assert.Equal(At, stored.LastRunAt);
        Assert.Equal(SyncPairStatus.PartialFailure, stored.LastStatus);
        Assert.Equal("2 files failed", stored.LastError);
        Assert.True(stored.IsPaused);
    }

    [Fact]
    public async Task TheBaseline_KeepsEachSidesFingerprint_WithItsOwnAlgorithm()
    {
        var store = new RelayStateStore(_dbPath);
        var pair = await store.AddPairAsync(new RelayPair(0, ProviderId.GoogleDrive, "/A", ProviderId.OneDrive, "/B"));
        var entry = new RelayBaselineEntry(
            "sub/a.txt",
            IsFolder: false,
            new NodeFingerprint("sub/a.txt", false, 10, At, "g-1", "sha256-hex", RemoteHashAlgorithm.Sha256),
            new NodeFingerprint("sub/a.txt", false, 10, At, "o-1", "quickxor-b64", RemoteHashAlgorithm.QuickXor));
        var folder = new RelayBaselineEntry("sub", true, new NodeFingerprint("sub", true, null, At, "g-2", null), null);

        await store.RecordAsync(pair.Id, [entry, folder]);

        var baseline = await store.LoadBaselineAsync(pair.Id);
        Assert.Equal(entry, baseline["sub/a.txt"]);
        Assert.Equal(folder, baseline["sub"]);
    }

    [Fact]
    public async Task ClearingAndRemoving_ForgetTheRows()
    {
        var store = new RelayStateStore(_dbPath);
        var pair = await store.AddPairAsync(new RelayPair(0, ProviderId.GoogleDrive, "/A", ProviderId.OneDrive, "/B"));
        var fingerprint = new NodeFingerprint("a.txt", false, 1, At, "n", "h", RemoteHashAlgorithm.Sha256);
        await store.RecordAsync(pair.Id, [new RelayBaselineEntry("a.txt", false, fingerprint, null), new RelayBaselineEntry("b.txt", false, fingerprint, null)]);

        await store.ClearBaselineAsync(pair.Id, ["a.txt"]);
        Assert.Equal(["b.txt"], (await store.LoadBaselineAsync(pair.Id)).Keys);

        await store.RemovePairAsync(pair.Id);
        Assert.Empty(await store.GetPairsAsync());
        Assert.Empty(await store.LoadBaselineAsync(pair.Id));
    }
}
