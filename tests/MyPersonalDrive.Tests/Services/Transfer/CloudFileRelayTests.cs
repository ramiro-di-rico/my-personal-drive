using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Localization;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Providers.GoogleDrive;
using MyPersonalDrive.Services.Providers.OneDrive;
using MyPersonalDrive.Services.Transfer;
using MyPersonalDrive.Tests.Fakes;
using Xunit;

namespace MyPersonalDrive.Tests.Services.Transfer;

/// <summary>
/// <see cref="CloudFileRelay"/> between two <see cref="FolderBackedDrive"/>s shaped like Google Drive
/// (SHA-256, anything-goes names) and OneDrive (QuickXor, reserved characters, case-insensitive),
/// so the hash checks and the name rules are the real ones. docs/archive/PLAN-CLOUD-TRANSFER.md §2.
/// </summary>
public sealed class CloudFileRelayTests : IDisposable
{
    private static readonly DateTime Stamped = new(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    private readonly FolderBackedDrive _google = new(ProviderId.GoogleDrive, RemoteHashAlgorithm.Sha256, new GoogleDrivePathSyntax());
    private readonly FolderBackedDrive _oneDrive = new(ProviderId.OneDrive, RemoteHashAlgorithm.QuickXor, new OneDrivePathSyntax());
    private readonly string _appFolder = Directory.CreateTempSubdirectory("MyPersonalDrive.Tests.Relay").FullName;

    public CloudFileRelayTests()
    {
        Directory.CreateDirectory(_oneDrive.LocalPathOf("/Docs"));
    }

    public void Dispose()
    {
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

    private RelayStaging Staging(long? freeBytes = null) => new(_appFolder, _ => freeBytes);

    private CloudFileRelay Relay(RelayOptions? options = null, long? freeBytes = null) => new(Staging(freeBytes), options);

    private Task<IReadOnlyList<DriveItem>> SourceFiles() => _google.ListFolderAsync("/Docs");

    private bool NothingStaged() => !Directory.Exists(Staging().Root) || !Directory.EnumerateFileSystemEntries(Staging().Root).Any();

    [Fact]
    public async Task EachFileArrives_WithItsContentAndModifiedTime_AndTheDestinationHashIsReported()
    {
        _google.Put("/Docs/a.txt", "alpha", Stamped);
        _google.Put("/Docs/b.txt", "bravo", Stamped.AddDays(1));

        var results = await Relay().RelayAsync(_google, await SourceFiles(), _oneDrive, "/Docs");

        Assert.All(results, result => Assert.Equal(RelayOutcome.Relayed, result.Outcome));
        Assert.Equal("alpha", File.ReadAllText(_oneDrive.LocalPathOf("/Docs/a.txt")));
        Assert.Equal("bravo", File.ReadAllText(_oneDrive.LocalPathOf("/Docs/b.txt")));
        Assert.Equal(Stamped, File.GetLastWriteTimeUtc(_oneDrive.LocalPathOf("/Docs/a.txt")));
        Assert.Equal(Stamped.AddDays(1), File.GetLastWriteTimeUtc(_oneDrive.LocalPathOf("/Docs/b.txt")));

        var listed = await _oneDrive.ListFolderAsync("/Docs");
        Assert.Equal(listed.Single(i => i.Name == "a.txt").ContentHash, results[0].DestinationHash);
        Assert.Equal(RemoteHashAlgorithm.QuickXor, results[0].DestinationHashAlgorithm);
        Assert.True(NothingStaged());
    }

    [Fact]
    public async Task ARemoteOnlyDocument_IsSkipped_WithoutBeingDownloaded()
    {
        _google.PutRemoteOnlyDocument("/Docs/Plan");

        var result = Assert.Single(await Relay().RelayAsync(_google, await SourceFiles(), _oneDrive, "/Docs"));

        Assert.Equal(RelayOutcome.Skipped, result.Outcome);
        Assert.Equal(RelaySkipReason.RemoteOnlyDocument, result.SkipReason);
        Assert.Equal(0, _google.DownloadBatchCalls);
    }

    [Fact]
    public async Task ANameTheDestinationRejects_IsSkipped()
    {
        _google.Put("/Docs/q?.txt", "question");
        _google.Put("/Docs/ok.txt", "fine");

        var results = await Relay().RelayAsync(_google, await SourceFiles(), _oneDrive, "/Docs");

        Assert.Equal(RelaySkipReason.NameNotAllowed, results.Single(r => r.Source.Name == "q?.txt").SkipReason);
        Assert.Equal(RelayOutcome.Relayed, results.Single(r => r.Source.Name == "ok.txt").Outcome);
    }

    [Fact]
    public async Task NamesThatDifferOnlyInCase_AreBothSkipped_GoingToACaseInsensitiveDestination()
    {
        _google.Put("/Docs/Report.txt", "upper");
        _google.Put("/Docs/report.txt", "lower");

        var results = await Relay().RelayAsync(_google, await SourceFiles(), _oneDrive, "/Docs");

        Assert.All(results, result => Assert.Equal(RelaySkipReason.NameCollision, result.SkipReason));
        Assert.Empty(Directory.EnumerateFiles(_oneDrive.LocalPathOf("/Docs")));
    }

    [Fact]
    public async Task ADownloadThatDoesNotMatchTheSourceHash_Fails_AndIsNotUploaded()
    {
        _google.Put("/Docs/a.txt", "alpha");
        _google.Put("/Docs/b.txt", "bravo");
        _google.CorruptDownloads.Add("a.txt");

        var results = await Relay().RelayAsync(_google, await SourceFiles(), _oneDrive, "/Docs");

        var corrupted = results.Single(r => r.Source.Name == "a.txt");
        Assert.Equal(RelayOutcome.Failed, corrupted.Outcome);
        Assert.Equal(StringKeys.Error.RelaySourceHashMismatch, corrupted.Error.Key);
        Assert.False(File.Exists(_oneDrive.LocalPathOf("/Docs/a.txt")));
        Assert.Equal(RelayOutcome.Relayed, results.Single(r => r.Source.Name == "b.txt").Outcome);
        Assert.True(NothingStaged());
    }

    [Fact]
    public async Task OneFailedUpload_FailsOnlyThatFile()
    {
        _google.Put("/Docs/a.txt", "alpha");
        _google.Put("/Docs/b.txt", "bravo");
        _oneDrive.FailUploadOf = name => name == "a.txt" ? "Access denied." : null;

        var results = await Relay().RelayAsync(_google, await SourceFiles(), _oneDrive, "/Docs");

        Assert.Equal(new RelayFileResult(results[0].Source, RelayOutcome.Failed, Error: LocalizedText.Verbatim("Access denied.")), results[0]);
        Assert.Equal(RelayOutcome.Relayed, results[1].Outcome);
    }

    [Fact]
    public async Task UnderSkip_ADifferentFileAlreadyAtTheDestination_IsKept_AndReportedAsAlreadyExists()
    {
        _google.Put("/Docs/a.txt", "new content");
        _oneDrive.Put("/Docs/a.txt", "old content");

        var result = Assert.Single(await Relay().RelayAsync(_google, await SourceFiles(), _oneDrive, "/Docs", UploadConflictStrategy.Skip));

        Assert.Equal(RelaySkipReason.AlreadyExists, result.SkipReason);
        Assert.Equal("old content", File.ReadAllText(_oneDrive.LocalPathOf("/Docs/a.txt")));
    }

    [Fact]
    public async Task UnderSkip_TheSameFileAlreadyAtTheDestination_CountsAsRelayed()
    {
        _google.Put("/Docs/a.txt", "same");
        _oneDrive.Put("/Docs/a.txt", "same");

        var result = Assert.Single(await Relay().RelayAsync(_google, await SourceFiles(), _oneDrive, "/Docs", UploadConflictStrategy.Skip));

        Assert.Equal(RelayOutcome.Relayed, result.Outcome);
    }

    [Fact]
    public async Task UnderReplace_ADifferentFileAlreadyAtTheDestination_IsOverwritten()
    {
        _google.Put("/Docs/a.txt", "new content");
        _oneDrive.Put("/Docs/a.txt", "old content");

        var result = Assert.Single(await Relay().RelayAsync(_google, await SourceFiles(), _oneDrive, "/Docs", UploadConflictStrategy.Replace));

        Assert.Equal(RelayOutcome.Relayed, result.Outcome);
        Assert.Equal("new content", File.ReadAllText(_oneDrive.LocalPathOf("/Docs/a.txt")));
    }

    [Fact]
    public async Task ABatchingProvider_GetsEachBatchInOneCall_GroupedByCount()
    {
        using var source = new FolderBackedDrive(ProviderId.GoogleDrive, RemoteHashAlgorithm.Sha256, new GoogleDrivePathSyntax(), batchesTransfers: true);
        using var destination = new FolderBackedDrive(ProviderId.OneDrive, RemoteHashAlgorithm.QuickXor, new OneDrivePathSyntax(), batchesTransfers: true);
        Directory.CreateDirectory(destination.LocalPathOf("/Docs"));
        foreach (var name in new[] { "a", "b", "c", "d", "e" })
        {
            source.Put($"/Docs/{name}.txt", name);
        }

        var results = await Relay(new RelayOptions(MaxFilesPerBatch: 2)).RelayAsync(source, await source.ListFolderAsync("/Docs"), destination, "/Docs");

        Assert.All(results, result => Assert.Equal(RelayOutcome.Relayed, result.Outcome));
        Assert.Equal(3, source.DownloadBatchCalls);
        Assert.Equal(3, destination.UploadBatchCalls);
    }

    [Fact]
    public async Task ABatchingProvider_GetsBatchesGroupedByBytes_AndAFileLargerThanTheCapGetsItsOwn()
    {
        using var source = new FolderBackedDrive(ProviderId.GoogleDrive, RemoteHashAlgorithm.Sha256, new GoogleDrivePathSyntax(), batchesTransfers: true);
        source.Put("/Docs/big.txt", new string('x', 100));
        source.Put("/Docs/s1.txt", "1");
        source.Put("/Docs/s2.txt", "2");

        await Relay(new RelayOptions(MaxBytesPerBatch: 10)).RelayAsync(source, await source.ListFolderAsync("/Docs"), _oneDrive, "/Docs");

        // big.txt alone (over the cap), then s1 + s2 together.
        Assert.Equal(2, source.DownloadBatchCalls);
    }

    [Fact]
    public async Task AProviderThatDoesNotBatch_GetsOneCallPerFile_SeveralAtOnce()
    {
        foreach (var name in new[] { "a", "b", "c", "d", "e", "f" })
        {
            _google.Put($"/Docs/{name}.txt", name);
        }

        _google.CallDelay = TimeSpan.FromMilliseconds(50);
        _oneDrive.CallDelay = TimeSpan.FromMilliseconds(50);

        var results = await Relay().RelayAsync(_google, await SourceFiles(), _oneDrive, "/Docs");

        Assert.All(results, result => Assert.Equal(RelayOutcome.Relayed, result.Outcome));
        Assert.Equal((6, 6), (_google.DownloadBatchCalls, _oneDrive.UploadBatchCalls));
        Assert.InRange(_google.MaxCallsInFlight, 2, _google.Capabilities.MaxRecommendedConcurrency);
        Assert.InRange(_oneDrive.MaxCallsInFlight, 2, _oneDrive.Capabilities.MaxRecommendedConcurrency);
    }

    [Fact]
    public async Task AConcurrencyOfOne_GivesEachProviderOneCallAtATime()
    {
        foreach (var name in new[] { "a", "b", "c", "d" })
        {
            _google.Put($"/Docs/{name}.txt", name);
        }

        _google.CallDelay = TimeSpan.FromMilliseconds(20);

        await Relay(new RelayOptions(MaxFilesPerBatch: 1, MaxConcurrency: 1)).RelayAsync(_google, await SourceFiles(), _oneDrive, "/Docs");

        Assert.Equal((1, 1), (_google.MaxCallsInFlight, _oneDrive.MaxCallsInFlight));
    }

    [Fact]
    public async Task NotEnoughFreeSpace_RefusesBeforeDownloadingAnything()
    {
        _google.Put("/Docs/a.txt", "alpha");
        var files = await SourceFiles();

        var ex = await Assert.ThrowsAsync<LocalizedIOException>(() =>
            Relay(freeBytes: 1).RelayAsync(_google, files, _oneDrive, "/Docs"));

        Assert.Equal(StringKeys.Error.RelayNotEnoughSpace, ex.Detail.Key);
        Assert.Equal(0, _google.DownloadBatchCalls);
    }

    [Fact]
    public async Task AFailureThatWouldHitEveryFile_IsThrown_AndLeavesNothingStaged()
    {
        _google.Put("/Docs/a.txt", "alpha");
        var files = await SourceFiles();
        _oneDrive.SignedOut = true;

        var ex = await Assert.ThrowsAsync<DriveException>(() => Relay().RelayAsync(_google, files, _oneDrive, "/Docs"));

        Assert.Equal(DriveErrorKind.NotAuthenticated, ex.Kind);
        Assert.True(NothingStaged());
    }

    [Fact]
    public async Task AFolder_IsRejected()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Relay().RelayAsync(_google, [new DriveItem("/Docs/sub", "sub", IsFolder: true)], _oneDrive, "/Docs"));
    }
}
