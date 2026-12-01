using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Providers.GoogleDrive;
using MyPersonalDrive.Services.Providers.OneDrive;
using MyPersonalDrive.Services.Transfer;
using MyPersonalDrive.Tests.Fakes;
using Xunit;

namespace MyPersonalDrive.Tests.Services.Transfer;

/// <summary><see cref="DriveCopier"/>: the folder tree around <see cref="CloudFileRelay"/> (docs/PLAN-CLOUD-TRANSFER.md T2).</summary>
public sealed class DriveCopierTests : IDisposable
{
    private readonly FolderBackedDrive _google = new(ProviderId.GoogleDrive, RemoteHashAlgorithm.Sha256, new GoogleDrivePathSyntax());
    private readonly FolderBackedDrive _oneDrive = new(ProviderId.OneDrive, RemoteHashAlgorithm.QuickXor, new OneDrivePathSyntax());
    private readonly string _appFolder = Directory.CreateTempSubdirectory("MyPersonalDrive.Tests.DriveCopier").FullName;
    private readonly DriveCopier _copier;

    public DriveCopierTests()
    {
        _copier = new DriveCopier(new CloudFileRelay(new RelayStaging(_appFolder, _ => null)));
        Directory.CreateDirectory(_oneDrive.LocalPathOf("/Backup"));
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

    private async Task<DriveItem> SourceItem(string parent, string name)
        => (await _google.ListFolderAsync(parent)).Single(item => item.Name == name);

    [Fact]
    public async Task ASelectionOfFilesAndFolders_ArrivesWithTheSameStructure()
    {
        _google.Put("/Photos/2024/beach.jpg", "beach");
        _google.Put("/Photos/2024/Summer/sun.jpg", "sun");
        _google.Put("/Photos/cover.jpg", "cover");
        _google.Put("/notes.txt", "notes");

        var results = await _copier.CopyAsync(_google, [await SourceItem("/", "Photos"), await SourceItem("/", "notes.txt")], _oneDrive, "/Backup");

        Assert.Equal(4, results.Count);
        Assert.All(results, result => Assert.Equal(RelayOutcome.Relayed, result.Outcome));
        Assert.Equal("beach", File.ReadAllText(_oneDrive.LocalPathOf("/Backup/Photos/2024/beach.jpg")));
        Assert.Equal("sun", File.ReadAllText(_oneDrive.LocalPathOf("/Backup/Photos/2024/Summer/sun.jpg")));
        Assert.Equal("cover", File.ReadAllText(_oneDrive.LocalPathOf("/Backup/Photos/cover.jpg")));
        Assert.Equal("notes", File.ReadAllText(_oneDrive.LocalPathOf("/Backup/notes.txt")));
    }

    [Fact]
    public async Task RunningTheSameCopyAgain_ReusesTheFolders_AndCountsTheFilesAsDone()
    {
        _google.Put("/Photos/a.jpg", "a");
        var photos = await SourceItem("/", "Photos");
        await _copier.CopyAsync(_google, [photos], _oneDrive, "/Backup");
        _google.Put("/Photos/b.jpg", "b");

        var second = await _copier.CopyAsync(_google, [photos], _oneDrive, "/Backup");

        Assert.All(second, result => Assert.Equal(RelayOutcome.Relayed, result.Outcome));
        Assert.Single(Directory.EnumerateDirectories(_oneDrive.LocalPathOf("/Backup")));
        Assert.Equal("b", File.ReadAllText(_oneDrive.LocalPathOf("/Backup/Photos/b.jpg")));
    }

    [Fact]
    public async Task AFolderTheDestinationCannotName_IsSkipped_WithEverythingInIt()
    {
        _google.Put("/Q?/inside.txt", "inside");

        var result = Assert.Single(await _copier.CopyAsync(_google, [await SourceItem("/", "Q?")], _oneDrive, "/Backup"));

        Assert.True(result.Source.IsFolder);
        Assert.Equal(RelaySkipReason.NameNotAllowed, result.SkipReason);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_oneDrive.LocalPathOf("/Backup")));
    }

    [Fact]
    public async Task FoldersThatWouldMergeAtACaseInsensitiveDestination_AreBothSkipped()
    {
        _google.Put("/Docs/a.txt", "upper");
        _google.Put("/docs/a.txt", "lower");

        var results = await _copier.CopyAsync(_google, [await SourceItem("/", "Docs"), await SourceItem("/", "docs")], _oneDrive, "/Backup");

        Assert.Equal(2, results.Count);
        Assert.All(results, result => Assert.Equal(RelaySkipReason.NameCollision, result.SkipReason));
    }

    [Fact]
    public async Task AFileInTheWayOfAFolder_SkipsThatFolder()
    {
        _google.Put("/Photos/a.jpg", "a");
        _oneDrive.Put("/Backup/Photos", "a file, not a folder");

        var result = Assert.Single(await _copier.CopyAsync(_google, [await SourceItem("/", "Photos")], _oneDrive, "/Backup"));

        Assert.Equal(RelaySkipReason.AlreadyExists, result.SkipReason);
    }

    [Fact]
    public async Task Progress_CountsFilesAsTheyAreFoundAndSettled()
    {
        _google.Put("/Photos/a.jpg", "a");
        _google.Put("/Photos/Sub/b.jpg", "b");
        var reports = new List<DriveCopyProgress>();

        await _copier.CopyAsync(_google, [await SourceItem("/", "Photos")], _oneDrive, "/Backup", progress: new SynchronousProgress(reports.Add));

        Assert.Equal(new DriveCopyProgress(2, 2), reports[^1]);
        Assert.Contains(new DriveCopyProgress(1, 1), reports);
    }

    [Fact]
    public async Task AFailureThatWouldHitEverything_IsThrown()
    {
        _google.Put("/Photos/a.jpg", "a");
        var photos = await SourceItem("/", "Photos");
        _oneDrive.SignedOut = true;

        var ex = await Assert.ThrowsAsync<DriveException>(() => _copier.CopyAsync(_google, [photos], _oneDrive, "/Backup"));

        Assert.Equal(DriveErrorKind.NotAuthenticated, ex.Kind);
    }

    /// <summary><see cref="Progress{T}"/> posts to the thread pool, which would make the order of reports racy here.</summary>
    private sealed class SynchronousProgress(Action<DriveCopyProgress> report) : IProgress<DriveCopyProgress>
    {
        public void Report(DriveCopyProgress value) => report(value);
    }
}
