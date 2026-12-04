using Microsoft.Data.Sqlite;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services;
using MyPersonalDrive.Services.Localization;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Providers.GoogleDrive;
using MyPersonalDrive.Services.Providers.OneDrive;
using MyPersonalDrive.Services.Sync;
using MyPersonalDrive.Services.Transfer;
using MyPersonalDrive.Tests.Fakes;
using MyPersonalDrive.ViewModels;
using MyPersonalDrive.ViewModels.Sync;
using Xunit;

namespace MyPersonalDrive.Tests.ViewModels;

/// <summary>
/// "Copy to another drive" from the shell (docs/archive/PLAN-CLOUD-TRANSFER.md T2): which accounts it
/// offers, that the copy runs as one queue item, and what the user is told afterwards. The two
/// drives are <see cref="FolderBackedDrive"/>s, so the copy really happens.
/// </summary>
[Collection(AppDataCollection.Name)]
public sealed class MainWindowCopyToDriveTests : IDisposable
{
    private readonly string _tempAppData = Directory.CreateTempSubdirectory("MyPersonalDrive.Tests.CopyToDrive").FullName;
    private readonly string? _originalAppData;
    private readonly FolderBackedDrive _google = new(ProviderId.GoogleDrive, RemoteHashAlgorithm.Sha256, new GoogleDrivePathSyntax());
    private readonly FolderBackedDrive _oneDrive = new(ProviderId.OneDrive, RemoteHashAlgorithm.QuickXor, new OneDrivePathSyntax());

    public MainWindowCopyToDriveTests()
    {
        _originalAppData = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _tempAppData);
        Directory.CreateDirectory(_oneDrive.LocalPathOf("/Backup"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _originalAppData);
        SqliteConnection.ClearAllPools();
        _google.Dispose();
        _oneDrive.Dispose();
        try
        {
            Directory.Delete(_tempAppData, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private RelayPairScheduler? _relayScheduler;

    /// <summary>Google Drive is the account being browsed; OneDrive is the other one, signed in unless told otherwise.</summary>
    private MainWindowViewModel Build(bool oneDriveSignedIn = true, bool withRelayPairs = false)
    {
        var settings = new AppSettingsService();
        settings.Update(s =>
        {
            s.IsGoogleDriveAuthenticated = true;
            s.IsOneDriveAuthenticated = oneDriveSignedIn;
        });
        var store = new SyncStateStore(Path.Combine(_tempAppData, "sync.db"));
        var syncExecutor = new SyncExecutor(_google.Operations, store, new LocalScanner(), new RemoteScanner(_google));
        var panel = new SyncPanelViewModel(store, syncExecutor, new SyncCrashRecovery(store));
        var copier = new DriveCopier(new CloudFileRelay(new RelayStaging(_tempAppData, _ => null)));
        var viewModel = new MainWindowViewModel(_google, new DriveCacheService(Path.Combine(_tempAppData, "cache.db")), settings, panel, driveCopier: copier);
        viewModel.AddBrowsableAccount(_oneDrive, new DriveCacheService(Path.Combine(_tempAppData, "onedrive-cache.db")));
        if (withRelayPairs)
        {
            var relayStore = new RelayStateStore(Path.Combine(_tempAppData, "relay.db"));
            _relayScheduler = new RelayPairScheduler(
                relayStore,
                new RelayPairRunner(relayStore, new CloudFileRelay(new RelayStaging(_tempAppData, _ => null))),
                id => id switch { ProviderId.GoogleDrive => _google, ProviderId.OneDrive => _oneDrive, _ => null },
                _ => true);
            panel.RelayPairs = new RelayPairsViewModel(relayStore, _relayScheduler, id => id.ToString());
        }

        return viewModel;
    }

    private async Task<DriveItem> Item(string name) => (await _google.ListFolderAsync("/")).Single(item => item.Name == name);

    [Fact]
    public async Task TheSelectionArrivesInTheChosenFolder_AsOneQueueItem_AndTheUserIsTold()
    {
        _google.Put("/Photos/beach.jpg", "beach");
        _google.Put("/notes.txt", "notes");
        var viewModel = Build();
        viewModel.RequestCopyToDriveAsync = (_, _, _) => Task.FromResult<CopyToDriveRequest?>(new CopyToDriveRequest(ProviderId.OneDrive, "/Backup", UploadConflictStrategy.Skip));

        await viewModel.CopyItemsToDriveAsync([await Item("Photos"), await Item("notes.txt")]);

        Assert.Equal("beach", File.ReadAllText(_oneDrive.LocalPathOf("/Backup/Photos/beach.jpg")));
        Assert.Equal("notes", File.ReadAllText(_oneDrive.LocalPathOf("/Backup/notes.txt")));
        var queued = Assert.Single(viewModel.TransferQueue.Items);
        Assert.Equal(TransferDirection.Copy, queued.Direction);
        Assert.Equal(TransferStatus.Done, queued.Status);
        Assert.Equal(LocalizedText.Plural(StringKeys.Status.CopyToDriveDone, 2, "OneDrive: /Backup").Render(), viewModel.StatusMessage);
        Assert.False(viewModel.IsWarning);
    }

    [Fact]
    public async Task OnlyOtherSignedInAccountsAreOffered_EachStartingAtItsRoot()
    {
        _google.Put("/notes.txt", "notes");
        var viewModel = Build();
        string? what = null;
        IReadOnlyList<CopyDestination>? offered = null;
        viewModel.RequestCopyToDriveAsync = (w, destinations, _) =>
        {
            what = w;
            offered = destinations;
            return Task.FromResult<CopyToDriveRequest?>(null);
        };

        await viewModel.CopyItemsToDriveAsync([await Item("notes.txt")]);

        Assert.Equal("notes.txt", what);
        var destination = Assert.Single(offered!);
        Assert.Equal(ProviderId.OneDrive, destination.Id);
        Assert.Equal("/", destination.RootPath);
    }

    [Fact]
    public async Task WithNoOtherSignedInAccount_ItWarnsAndAsksNothing()
    {
        _google.Put("/notes.txt", "notes");
        var viewModel = Build(oneDriveSignedIn: false);
        var asked = false;
        viewModel.RequestCopyToDriveAsync = (_, _, _) => { asked = true; return Task.FromResult<CopyToDriveRequest?>(null); };

        await viewModel.CopyItemsToDriveAsync([await Item("notes.txt")]);

        Assert.False(asked);
        Assert.Equal(Localizer.Instance.T(StringKeys.Status.CopyToDriveNoDestination), viewModel.StatusMessage);
        Assert.True(viewModel.IsWarning);
    }

    [Fact]
    public async Task CancellingTheDialog_QueuesNothing()
    {
        _google.Put("/notes.txt", "notes");
        var viewModel = Build();
        viewModel.RequestCopyToDriveAsync = (_, _, _) => Task.FromResult<CopyToDriveRequest?>(null);

        await viewModel.CopyItemsToDriveAsync([await Item("notes.txt")]);

        Assert.Empty(viewModel.TransferQueue.Items);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_oneDrive.LocalPathOf("/Backup")));
    }

    [Fact]
    public async Task WhatWasNotCopied_IsNamedWithItsReason_AsAWarning()
    {
        _google.Put("/Docs/ok.txt", "fine");
        _google.Put("/Docs/q?.txt", "question");
        var viewModel = Build();
        viewModel.RequestCopyToDriveAsync = (_, _, _) => Task.FromResult<CopyToDriveRequest?>(new CopyToDriveRequest(ProviderId.OneDrive, "/Backup", UploadConflictStrategy.Skip));

        await viewModel.CopyItemsToDriveAsync([await Item("Docs")]);

        var reason = Localizer.Instance.T(StringKeys.Status.CopyToDriveReasonNameNotAllowed);
        var listed = Localizer.Instance.F(StringKeys.Status.CopyToDriveItem, "q?.txt", reason);
        Assert.Equal(Localizer.Instance.F(StringKeys.Status.CopyToDrivePartial, 1, 2, "OneDrive: /Backup", listed), viewModel.StatusMessage);
        Assert.True(viewModel.IsWarning);
    }

    [Fact]
    public async Task ACopyThatFails_MarksItsQueueItemFailed_AndSaysWhy()
    {
        _google.Put("/notes.txt", "notes");
        var viewModel = Build();
        var notes = await Item("notes.txt");
        _oneDrive.SignedOut = true;
        viewModel.RequestCopyToDriveAsync = (_, _, _) => Task.FromResult<CopyToDriveRequest?>(new CopyToDriveRequest(ProviderId.OneDrive, "/Backup", UploadConflictStrategy.Skip));

        await viewModel.CopyItemsToDriveAsync([notes]);

        Assert.Equal(TransferStatus.Failed, Assert.Single(viewModel.TransferQueue.Items).Status);
        Assert.StartsWith(Localizer.Instance.F(StringKeys.Status.CopyToDriveFailed, "OneDrive: /Backup", string.Empty).TrimEnd(), viewModel.StatusMessage);
    }

    [Fact]
    public async Task KeepInSync_IsOffered_OnlyForASingleFolder()
    {
        _google.Put("/Photos/a.jpg", "a");
        _google.Put("/Docs/b.txt", "b");
        _google.Put("/notes.txt", "notes");
        var viewModel = Build(withRelayPairs: true);
        var offered = new List<bool>();
        viewModel.RequestCopyToDriveAsync = (_, _, canKeepInSync) => { offered.Add(canKeepInSync); return Task.FromResult<CopyToDriveRequest?>(null); };

        await viewModel.CopyItemsToDriveAsync([await Item("Photos")]);
        await viewModel.CopyItemsToDriveAsync([await Item("notes.txt")]);
        await viewModel.CopyItemsToDriveAsync([await Item("Photos"), await Item("Docs")]);

        Assert.Equal([true, false, false], offered);
    }

    [Fact]
    public async Task KeepInSync_CreatesAPair_FromTheFolderToItsCopy_WhoseFirstRunAdoptsInsteadOfCopyingAgain()
    {
        _google.Put("/Photos/a.jpg", "a");
        _google.Put("/Photos/2024/b.jpg", "b");
        var viewModel = Build(withRelayPairs: true);
        viewModel.RequestCopyToDriveAsync = (_, _, _) => Task.FromResult<CopyToDriveRequest?>(
            new CopyToDriveRequest(ProviderId.OneDrive, "/Backup", UploadConflictStrategy.Skip, KeepInSync: true, MirrorDeletes: false));

        await viewModel.CopyItemsToDriveAsync([await Item("Photos")]);

        var pair = Assert.Single(viewModel.SyncPanel.RelayPairs!.Pairs).Pair;
        Assert.Equal((ProviderId.GoogleDrive, "/Photos", ProviderId.OneDrive, "/Backup/Photos", false),
            (pair.Source, pair.SourcePath, pair.Destination, pair.DestinationPath, pair.MirrorDeletes));
        Assert.Contains(Localizer.Instance.F(StringKeys.Status.CopyToDriveKeptInSync, "GoogleDrive: /Photos", "OneDrive: /Backup/Photos"), viewModel.StatusMessage);

        var downloadsBefore = _google.DownloadBatchCalls;
        var firstRun = await _relayScheduler!.RunNowAsync(pair.Id);
        Assert.Equal((SyncPairStatus.Ok, 0, 3), (firstRun!.Status, firstRun.Relayed, firstRun.Adopted));
        Assert.Equal(downloadsBefore, _google.DownloadBatchCalls);
    }

    [Fact]
    public async Task KeepInSync_TheSamePairTwice_SaysItIsAlreadyKeptInSync()
    {
        _google.Put("/Photos/a.jpg", "a");
        var viewModel = Build(withRelayPairs: true);
        viewModel.RequestCopyToDriveAsync = (_, _, _) => Task.FromResult<CopyToDriveRequest?>(
            new CopyToDriveRequest(ProviderId.OneDrive, "/Backup", UploadConflictStrategy.Skip, KeepInSync: true));
        var photos = await Item("Photos");

        await viewModel.CopyItemsToDriveAsync([photos]);
        await viewModel.CopyItemsToDriveAsync([photos]);

        Assert.Single(viewModel.SyncPanel.RelayPairs!.Pairs);
        Assert.Equal(Localizer.Instance.F(StringKeys.Status.CopyToDriveAlreadyPaired, "GoogleDrive: /Photos", "OneDrive: /Backup/Photos"), viewModel.StatusMessage);
        Assert.True(viewModel.IsWarning);
    }

    [Fact]
    public async Task KeepInSync_AfterAFailedCopy_CreatesNoPair()
    {
        _google.Put("/Photos/a.jpg", "a");
        var viewModel = Build(withRelayPairs: true);
        var photos = await Item("Photos");
        _oneDrive.SignedOut = true;
        viewModel.RequestCopyToDriveAsync = (_, _, _) => Task.FromResult<CopyToDriveRequest?>(
            new CopyToDriveRequest(ProviderId.OneDrive, "/Backup", UploadConflictStrategy.Skip, KeepInSync: true));

        await viewModel.CopyItemsToDriveAsync([photos]);

        Assert.Empty(viewModel.SyncPanel.RelayPairs!.Pairs);
    }
}
