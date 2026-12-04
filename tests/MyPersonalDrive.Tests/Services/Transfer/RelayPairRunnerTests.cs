using Microsoft.Data.Sqlite;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Providers.GoogleDrive;
using MyPersonalDrive.Services.Providers.OneDrive;
using MyPersonalDrive.Services.Transfer;
using MyPersonalDrive.Tests.Fakes;
using Xunit;

namespace MyPersonalDrive.Tests.Services.Transfer;

/// <summary>
/// <see cref="RelayPairRunner"/> run after run, Google Drive-shaped → OneDrive-shaped over
/// <see cref="FolderBackedDrive"/>s: the baseline it records has to make the next run see "nothing
/// changed" when nothing did, which is the whole point of keeping one per side
/// (docs/archive/PLAN-CLOUD-TRANSFER.md T3b).
/// </summary>
public sealed class RelayPairRunnerTests : IDisposable
{
    private static readonly DateTime Stamped = new(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    private readonly FolderBackedDrive _google = new(ProviderId.GoogleDrive, RemoteHashAlgorithm.Sha256, new GoogleDrivePathSyntax());
    private readonly FolderBackedDrive _oneDrive = new(ProviderId.OneDrive, RemoteHashAlgorithm.QuickXor, new OneDrivePathSyntax());
    private readonly string _appFolder = Directory.CreateTempSubdirectory("MyPersonalDrive.Tests.RelayPairRunner").FullName;
    private readonly RelayStateStore _store;
    private readonly RelayPairRunner _runner;

    public RelayPairRunnerTests()
    {
        _store = new RelayStateStore(Path.Combine(_appFolder, "cache.db"));
        _runner = new RelayPairRunner(_store, new CloudFileRelay(new RelayStaging(_appFolder, _ => null)));
        Directory.CreateDirectory(_google.LocalPathOf("/Photos"));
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

    private Task<RelayPair> AddPair(bool mirrorDeletes = true, string destination = "/Backup")
        => _store.AddPairAsync(new RelayPair(0, ProviderId.GoogleDrive, "/Photos", ProviderId.OneDrive, destination, mirrorDeletes));

    private Task<RelayRunResult> Run(RelayPair pair) => _runner.RunAsync(pair, _google, _oneDrive);

    [Fact]
    public async Task TheFirstRun_CopiesTheTree_AndTheSecondTransfersNothing()
    {
        _google.Put("/Photos/a.jpg", "a", Stamped);
        _google.Put("/Photos/2024/b.jpg", "b", Stamped);
        var pair = await AddPair();

        var first = await Run(pair);
        var downloadsAfterFirst = _google.DownloadBatchCalls;
        var second = await Run(pair);

        Assert.Equal((SyncPairStatus.Ok, 2), (first.Status, first.Relayed));
        Assert.Equal("b", File.ReadAllText(_oneDrive.LocalPathOf("/Backup/2024/b.jpg")));
        Assert.Equal((SyncPairStatus.Ok, 0, 0, 0), (second.Status, second.Relayed, second.Adopted, second.Trashed));
        Assert.Empty(second.Conflicts);
        Assert.Equal(downloadsAfterFirst, _google.DownloadBatchCalls);
        Assert.Equal(SyncPairStatus.Ok, Assert.Single(await _store.GetPairsAsync()).LastStatus);
    }

    [Fact]
    public async Task AChangedSourceFile_ReplacesItsCopy()
    {
        _google.Put("/Photos/a.jpg", "first", Stamped);
        var pair = await AddPair();
        await Run(pair);
        _google.Put("/Photos/a.jpg", "second version", Stamped.AddHours(1));

        var result = await Run(pair);

        Assert.Equal(1, result.Relayed);
        Assert.Equal("second version", File.ReadAllText(_oneDrive.LocalPathOf("/Backup/a.jpg")));
    }

    [Fact]
    public async Task ARemovedSourceFile_IsTrashedAtTheDestination_WhenMirroring()
    {
        _google.Put("/Photos/a.jpg", "a", Stamped);
        _google.Put("/Photos/Old/b.jpg", "b", Stamped);
        var pair = await AddPair();
        await Run(pair);
        File.Delete(_google.LocalPathOf("/Photos/a.jpg"));
        Directory.Delete(_google.LocalPathOf("/Photos/Old"), recursive: true);

        var result = await Run(pair);

        Assert.Equal(2, result.Trashed);
        Assert.Equal(["/Backup/Old", "/Backup/a.jpg"], _oneDrive.Trashed);
        Assert.Empty(await _store.LoadBaselineAsync(pair.Id));
    }

    [Fact]
    public async Task ARemovedSourceFile_StaysAtTheDestination_WhenNotMirroring()
    {
        _google.Put("/Photos/a.jpg", "a", Stamped);
        var pair = await AddPair(mirrorDeletes: false);
        await Run(pair);
        File.Delete(_google.LocalPathOf("/Photos/a.jpg"));

        var result = await Run(pair);

        Assert.Equal(0, result.Trashed);
        Assert.True(File.Exists(_oneDrive.LocalPathOf("/Backup/a.jpg")));
    }

    [Fact]
    public async Task ACopyEditedAtTheDestination_IsAConflict_AndKept()
    {
        _google.Put("/Photos/a.jpg", "a", Stamped);
        var pair = await AddPair();
        await Run(pair);
        _oneDrive.Put("/Backup/a.jpg", "edited by someone", Stamped.AddDays(1));
        _google.Put("/Photos/a.jpg", "a, changed at the source too", Stamped.AddDays(2));

        var result = await Run(pair);

        Assert.Equal(SyncPairStatus.PartialFailure, result.Status);
        Assert.Equal(new RelayConflict("a.jpg", RelayConflictReason.DestinationChangedOutside), Assert.Single(result.Conflicts));
        Assert.Equal("edited by someone", File.ReadAllText(_oneDrive.LocalPathOf("/Backup/a.jpg")));
    }

    [Fact]
    public async Task FilesAlreadyCopiedOnce_AreAdopted_NotCopiedAgain()
    {
        _google.Put("/Photos/a.jpg", "a", Stamped);
        _oneDrive.Put("/Backup/a.jpg", "a", Stamped);
        var pair = await AddPair();

        var result = await Run(pair);

        Assert.Equal((1, 0), (result.Adopted, result.Relayed));
        Assert.Equal(0, _google.DownloadBatchCalls);
    }

    [Fact]
    public async Task AFileTheDestinationCannotName_IsReported_AndTheRestStillCopy()
    {
        _google.Put("/Photos/q?.jpg", "q", Stamped);
        _google.Put("/Photos/ok.jpg", "ok", Stamped);
        var pair = await AddPair();

        var result = await Run(pair);

        Assert.Equal(SyncPairStatus.PartialFailure, result.Status);
        Assert.Equal(RelaySkipReason.NameNotAllowed, Assert.Single(result.NotCopied).SkipReason);
        Assert.Equal(1, result.Relayed);
    }

    [Fact]
    public async Task APairInTheDestinationsTopFolder_Works()
    {
        _google.Put("/Photos/a.jpg", "a", Stamped);
        var pair = await AddPair(destination: "/");

        var first = await Run(pair);
        var second = await Run(pair);

        Assert.Equal(1, first.Relayed);
        Assert.Equal("a", File.ReadAllText(_oneDrive.LocalPathOf("/a.jpg")));
        Assert.Equal(0, second.Relayed);
    }

    [Fact]
    public async Task ASignedOutDestination_FailsTheRun_AndRecordsWhy()
    {
        _google.Put("/Photos/a.jpg", "a", Stamped);
        var pair = await AddPair();
        _oneDrive.SignedOut = true;

        var result = await Run(pair);

        Assert.Equal(SyncPairStatus.Error, result.Status);
        var stored = Assert.Single(await _store.GetPairsAsync());
        Assert.Equal(SyncPairStatus.Error, stored.LastStatus);
        Assert.False(string.IsNullOrWhiteSpace(stored.LastError));
    }
}
