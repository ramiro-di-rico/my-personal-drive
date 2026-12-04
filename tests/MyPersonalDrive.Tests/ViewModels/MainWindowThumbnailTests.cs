using System.Net;
using Microsoft.Data.Sqlite;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Providers.OneDrive;
using MyPersonalDrive.Services.Providers.Proton;
using MyPersonalDrive.Services.Sync;
using MyPersonalDrive.Tests.Fakes;
using MyPersonalDrive.ViewModels;
using MyPersonalDrive.ViewModels.Sync;
using Xunit;

namespace MyPersonalDrive.Tests.ViewModels;

/// <summary>
/// docs/archive/PLAN-THUMBNAILS.md §1: the view reports which gallery tiles are realized, and the view
/// model decides whether any of them gets a request — only in the gallery, only for images, only
/// where the provider has thumbnails (never Proton).
///
/// The listing is populated through <c>DisplayItems</c> for the reason given on
/// <see cref="MainWindowKindFilterTests"/>. XDG_CONFIG_HOME is redirected for the reason described
/// in <see cref="AppDataCollection"/>.
/// </summary>
[Collection(AppDataCollection.Name)]
public class MainWindowThumbnailTests : IDisposable
{
    private readonly string _tempAppData = Directory.CreateTempSubdirectory("MyPersonalDrive.Tests.Thumbnails").FullName;
    private readonly string? _originalAppData;
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"mypersonaldrive-thumbnails-{Guid.NewGuid():N}.db");
    private readonly FakeHttpMessageHandler _graph = new();

    public MainWindowThumbnailTests()
    {
        _originalAppData = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _tempAppData);
        _graph.When(HttpMethod.Get, "/thumbnails/0/large/content", _ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([9, 9, 9]) });
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _originalAppData);
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_tempAppData, recursive: true);
            File.Delete(_dbPath);
        }
        catch (IOException)
        {
        }
    }

    private int ThumbnailRequests => _graph.Requests.Count(r => r.Url.Contains("/thumbnails/", StringComparison.Ordinal));

    private MainWindowViewModel Build(ICloudDriveProvider provider)
    {
        var store = new SyncStateStore(_dbPath);
        var syncExecutor = new SyncExecutor(provider.Operations, store, new LocalScanner(), new RemoteScanner(provider));
        var panel = new SyncPanelViewModel(store, syncExecutor, new SyncCrashRecovery(store));
        return new MainWindowViewModel(provider, new DriveCacheService(Path.Combine(_tempAppData, "cache.db")), new AppSettingsService(), panel);
    }

    private MainWindowViewModel BuildOneDrive()
    {
        var tokenStore = new OneDriveTokenStore(_tempAppData);
        tokenStore.Save(new StoredOneDriveToken { AccessToken = "token", RefreshToken = "refresh", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) });
        var authenticator = new GraphAuthenticator("client-id", tokenStore, new HttpClient(new FakeHttpMessageHandler()));
        var sut = Build(new OneDriveProvider(authenticator, new GraphHttpClient(authenticator, new HttpClient(_graph))));
        sut.DisplayItems(
        [
            new DriveItem("/photo.jpg", "photo.jpg", IsFolder: false, Size: 10, NodeId: "photo-id"),
            new DriveItem("/notes.txt", "notes.txt", IsFolder: false, Size: 10, NodeId: "notes-id"),
        ]);
        return sut;
    }

    private static DriveNodeViewModel Row(MainWindowViewModel sut, string name)
        => Assert.Single(sut.RootItems, node => node.Item.Name == name);

    [Fact]
    public async Task AnImageTileInTheGallery_GetsItsThumbnail()
    {
        var sut = BuildOneDrive();
        await sut.ShowGalleryViewCommand.ExecuteAsync();
        var photo = Row(sut, "photo.jpg");

        await sut.LoadThumbnailAsync(photo);

        Assert.True(photo.HasThumbnail);
        Assert.Equal(new byte[] { 9, 9, 9 }, photo.ThumbnailBytes);
    }

    [Fact]
    public async Task ANonImageTile_AsksForNothing()
    {
        var sut = BuildOneDrive();
        await sut.ShowGalleryViewCommand.ExecuteAsync();

        await sut.LoadThumbnailAsync(Row(sut, "notes.txt"));

        Assert.Equal(0, ThumbnailRequests);
    }

    [Fact]
    public async Task OutsideTheGallery_NothingIsFetched()
    {
        var sut = BuildOneDrive();
        await sut.ShowIconsViewCommand.ExecuteAsync();
        var photo = Row(sut, "photo.jpg");

        await sut.LoadThumbnailAsync(photo);

        Assert.False(photo.HasThumbnail);
        Assert.Equal(0, ThumbnailRequests);
    }

    [Fact]
    public async Task ARebuiltListing_ReusesTheThumbnailsAlreadyFetched()
    {
        var sut = BuildOneDrive();
        await sut.ShowGalleryViewCommand.ExecuteAsync();
        await sut.LoadThumbnailAsync(Row(sut, "photo.jpg"));

        sut.DisplayItems([new DriveItem("/photo.jpg", "photo.jpg", IsFolder: false, Size: 10, NodeId: "photo-id")]);
        var rebuilt = Row(sut, "photo.jpg");
        await sut.LoadThumbnailAsync(rebuilt);

        Assert.True(rebuilt.HasThumbnail);
        Assert.Equal(1, ThumbnailRequests);
    }

    [Fact]
    public async Task Proton_NeverGetsThumbnails()
    {
        var sut = Build(new ProtonDriveProvider(new ProtonDriveService(new FakeCliExecutor())));
        sut.DisplayItems([new DriveItem("/my-files/photo.jpg", "photo.jpg", IsFolder: false, Size: 10)]);
        await sut.ShowGalleryViewCommand.ExecuteAsync();
        var photo = Row(sut, "photo.jpg");

        await sut.LoadThumbnailAsync(photo);

        Assert.False(photo.HasThumbnail);
    }
}
