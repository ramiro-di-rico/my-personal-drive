using Microsoft.Data.Sqlite;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Localization;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Providers.GoogleDrive;
using MyPersonalDrive.Services.Providers.OneDrive;
using MyPersonalDrive.Services.Transfer;
using MyPersonalDrive.Tests.Fakes;
using MyPersonalDrive.ViewModels.Sync;
using Xunit;

namespace MyPersonalDrive.Tests.ViewModels;

/// <summary>The Sync page's "Drive to drive" section (docs/archive/PLAN-CLOUD-TRANSFER.md T3c).</summary>
public sealed class RelayPairsViewModelTests : IDisposable
{
    private readonly FolderBackedDrive _google = new(ProviderId.GoogleDrive, RemoteHashAlgorithm.Sha256, new GoogleDrivePathSyntax());
    private readonly FolderBackedDrive _oneDrive = new(ProviderId.OneDrive, RemoteHashAlgorithm.QuickXor, new OneDrivePathSyntax());
    private readonly string _appFolder = Directory.CreateTempSubdirectory("MyPersonalDrive.Tests.RelayPairsVm").FullName;
    private readonly HashSet<ProviderId> _signedIn = [ProviderId.GoogleDrive, ProviderId.OneDrive];
    private readonly List<string> _log = [];
    private readonly RelayStateStore _store;
    private readonly RelayPairsViewModel _sut;

    public RelayPairsViewModelTests()
    {
        _store = new RelayStateStore(Path.Combine(_appFolder, "cache.db"));
        var scheduler = new RelayPairScheduler(
            _store,
            new RelayPairRunner(_store, new CloudFileRelay(new RelayStaging(_appFolder, _ => null))),
            id => id switch { ProviderId.GoogleDrive => _google, ProviderId.OneDrive => _oneDrive, _ => null },
            _signedIn.Contains);
        _sut = new RelayPairsViewModel(_store, scheduler, id => id == ProviderId.GoogleDrive ? "Google Drive" : "OneDrive", _log.Add);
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

    private async Task<RelayPairViewModel> AddAndLoad()
    {
        Assert.True(await _sut.AddAsync(new RelayPair(0, ProviderId.GoogleDrive, "/Photos", ProviderId.OneDrive, "/Backup")));
        return Assert.Single(_sut.Pairs);
    }

    [Fact]
    public async Task APair_IsListed_WithBothSidesAndANotRunYetStatus()
    {
        var row = await AddAndLoad();

        Assert.True(_sut.HasPairs);
        Assert.Equal("Google Drive: /Photos", row.SourceText);
        Assert.Equal("OneDrive: /Backup", row.DestinationText);
        Assert.Equal(Localizer.Instance.T(StringKeys.RelayPairs.StatusNever), row.StatusText);
    }

    [Fact]
    public async Task RunNow_CopiesAndShowsUpToDate()
    {
        var row = await AddAndLoad();

        await row.RunNowCommand.ExecuteAsync();

        Assert.True(File.Exists(_oneDrive.LocalPathOf("/Backup/a.jpg")));
        var refreshed = Assert.Single(_sut.Pairs);
        Assert.StartsWith(Localizer.Instance.F(StringKeys.RelayPairs.StatusOk, string.Empty)[..^2], refreshed.StatusText);
        Assert.False(refreshed.HasProblem);
    }

    [Fact]
    public async Task APairWithAnAccountSignedOut_SaysWhichOne_AndCannotRun()
    {
        await AddAndLoad();
        _signedIn.Remove(ProviderId.OneDrive);
        await _sut.RefreshAsync();
        var row = Assert.Single(_sut.Pairs);

        Assert.Equal(Localizer.Instance.F(StringKeys.RelayPairs.StatusSignIn, "OneDrive"), row.StatusText);
        Assert.False(row.RunNowCommand.CanExecute(null));
    }

    [Fact]
    public async Task Pause_ShowsPaused_AndTheButtonOffersResume()
    {
        var row = await AddAndLoad();

        await row.TogglePauseCommand.ExecuteAsync();

        var paused = Assert.Single(_sut.Pairs);
        Assert.Equal(Localizer.Instance.T(StringKeys.RelayPairs.StatusPaused), paused.StatusText);
        Assert.Equal(Localizer.Instance.T(StringKeys.RelayPairs.Resume), paused.PauseText);
    }

    [Fact]
    public async Task Remove_AsksFirst_AndOnlyRemovesOnYes()
    {
        var row = await AddAndLoad();
        var answer = false;
        string? asked = null;
        _sut.RequestConfirmationAsync = question => { asked = question; return Task.FromResult(answer); };

        await row.RemoveCommand.ExecuteAsync();
        Assert.Single(_sut.Pairs);
        Assert.Equal(Localizer.Instance.F(StringKeys.RelayPairs.RemoveConfirm, "Google Drive: /Photos", "OneDrive: /Backup"), asked);

        answer = true;
        await Assert.Single(_sut.Pairs).RemoveCommand.ExecuteAsync();
        Assert.Empty(_sut.Pairs);
        Assert.False(_sut.HasPairs);
    }

    [Fact]
    public async Task AddingTheSamePairTwice_IsRefused()
    {
        await AddAndLoad();

        Assert.False(await _sut.AddAsync(new RelayPair(0, ProviderId.GoogleDrive, "/Photos", ProviderId.OneDrive, "/Backup")));
        Assert.Single(_sut.Pairs);
    }
}
