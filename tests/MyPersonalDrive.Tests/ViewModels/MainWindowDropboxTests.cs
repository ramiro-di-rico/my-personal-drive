using Microsoft.Data.Sqlite;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Providers.Dropbox;
using MyPersonalDrive.Services.Providers.Proton;
using MyPersonalDrive.Services.Sync;
using MyPersonalDrive.Tests.Fakes;
using MyPersonalDrive.ViewModels;
using MyPersonalDrive.ViewModels.Sync;
using Xunit;

namespace MyPersonalDrive.Tests.ViewModels;

/// <summary>
/// The Dropbox half of the shell's provider plumbing (docs/PLAN-CLOUD-PROVIDERS.md P11.10): which provider is active, the
/// account label, the App key and whether signing in is possible, and switching to Dropbox and back, which is the exact
/// scenario that froze Google Drive's first live switch (Appendix A2 #4).
/// </summary>
[Collection(AppDataCollection.Name)]
public class MainWindowDropboxTests : IDisposable
{
    private readonly string _tempAppData = Directory.CreateTempSubdirectory("MyPersonalDrive.Tests.MainWindowDropbox").FullName;
    private readonly string _dbPath;
    private readonly string? _originalAppData;

    public MainWindowDropboxTests()
    {
        _originalAppData = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _tempAppData);
        _dbPath = Path.Combine(_tempAppData, "sync.db");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _originalAppData);
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_tempAppData, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private DropboxProvider NewDropbox(string appKey = "", string? accountLabel = null)
    {
        var tokenStore = new DropboxTokenStore(Path.Combine(_tempAppData, "dropbox"));
        if (accountLabel is not null)
        {
            tokenStore.Save(new StoredDropboxToken { AccessToken = "token", RefreshToken = "refresh", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1), AccountLabel = accountLabel });
        }

        var authenticator = new DropboxAuthenticator(appKey, tokenStore, new HttpClient(new FakeHttpMessageHandler()));
        return new DropboxProvider(authenticator, new DropboxHttpClient(authenticator, new HttpClient(new FakeHttpMessageHandler())));
    }

    private MainWindowViewModel BuildWithDropboxAsPrimary(Action<AppSettings>? configure = null, string? accountLabel = null)
    {
        var settings = new AppSettingsService();
        if (configure is not null)
        {
            settings.Update(configure);
        }

        var provider = NewDropbox(settings.Load().DropboxAppKey, accountLabel);
        var store = new SyncStateStore(_dbPath);
        var executor = new SyncExecutor(provider.Operations, store, new LocalScanner(), new RemoteScanner(provider));
        var panel = new SyncPanelViewModel(store, executor, new SyncCrashRecovery(store));
        return new MainWindowViewModel(provider, new DriveCacheService(Path.Combine(_tempAppData, "cache.db")), settings, panel);
    }

    [Fact]
    public void WhenDropboxIsThePrimaryProvider_OnlyDropboxIsActive_AtTheRoot()
    {
        var sut = BuildWithDropboxAsPrimary();

        Assert.True(sut.IsDropboxActive);
        Assert.False(sut.IsProtonActive);
        Assert.False(sut.IsOneDriveActive);
        Assert.False(sut.IsGoogleDriveActive);
        Assert.Equal("Dropbox", sut.ActiveProviderDisplayName);
        Assert.Equal("/", sut.RootPath);
    }

    [Fact]
    public void TheAccountLabel_IsTheSignedInEmail_OrTheSamePlaceholderAsTheOthers()
    {
        var signedIn = BuildWithDropboxAsPrimary(accountLabel: "me@example.com");
        Assert.Equal("me@example.com", signedIn.DropboxAccountLabel);
    }

    [Fact]
    public void WithNoSession_TheAccountLabelIsThePlaceholder()
    {
        var sut = BuildWithDropboxAsPrimary();

        Assert.NotEmpty(sut.DropboxAccountLabel);
        Assert.Equal(sut.GoogleDriveAccountLabel, sut.DropboxAccountLabel); // both say "not signed in"
    }

    [Fact]
    public void DropboxIsAuthenticated_FollowsItsOwnSettingsFlag_NotProtons()
    {
        var sut = BuildWithDropboxAsPrimary(s =>
        {
            s.ActiveProvider = nameof(ProviderId.Dropbox);
            s.IsDropboxAuthenticated = true;
            s.IsAuthenticated = false;
        });

        Assert.True(sut.IsDropboxAuthenticated);
        Assert.False(sut.IsProtonAuthenticated);
    }

    [Fact]
    public void TheAppKey_StartsFromSettings_AndEveryEditIsSaved()
    {
        var sut = BuildWithDropboxAsPrimary(s => s.DropboxAppKey = "from-settings");
        Assert.Equal("from-settings", sut.DropboxAppKey);
        var raised = new List<string?>();
        sut.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        sut.DropboxAppKey = "typed-in-settings-page";

        Assert.Equal("typed-in-settings-page", new AppSettingsService().Load().DropboxAppKey);
        Assert.Contains(nameof(MainWindowViewModel.DropboxAppKey), raised);
    }

    [Fact]
    public void SigningInIsPossibleOnlyOnceAnAppKeyIsEntered()
    {
        var sut = BuildWithDropboxAsPrimary();
        Assert.False(sut.AuthenticateCommand.CanExecute(null));

        sut.DropboxAppKey = "   ";
        Assert.False(sut.AuthenticateCommand.CanExecute(null));

        sut.DropboxAppKey = "oqw6nykcm5kipz9";
        Assert.True(sut.AuthenticateCommand.CanExecute(null));
    }

    [Fact]
    public void SignInIsNotOfferedAgain_WhenDropboxIsAlreadySignedIn()
    {
        var sut = BuildWithDropboxAsPrimary(s =>
        {
            s.ActiveProvider = nameof(ProviderId.Dropbox);
            s.DropboxAppKey = "key";
            s.IsDropboxAuthenticated = true;
        });

        Assert.False(sut.AuthenticateCommand.CanExecute(null));
        Assert.True(sut.LogoutCommand.CanExecute(null));
    }

    [Fact]
    public void ADropboxAppKeyDoesNotUnlockSignInForAnotherProvider()
    {
        // CanAuthenticate ends in `_ => true`; Dropbox needs its own arm or it would read another provider's field.
        var sut = BuildWithDropboxAsPrimary(s => s.DropboxAppKey = string.Empty);

        Assert.False(sut.AuthenticateCommand.CanExecute(null));
    }

    /// <summary>A Proton-primary shell with a Dropbox browsing session registered beside it, both caches pre-seeded so a switch never awaits the dispatcher.</summary>
    private async Task<MainWindowViewModel> BuildProtonWithDropboxAsync()
    {
        var protonCache = new DriveCacheService(Path.Combine(_tempAppData, "proton-cache.db"));
        await protonCache.SyncItemsAsync("/my-files", [new DriveItem("/my-files/seed.txt", "seed.txt", IsFolder: false)]);
        var protonCli = new FakeCliExecutor();
        protonCli.RespondForPath("/my-files", """
            [{"uid":"u1","parentUid":"parent","name":{"ok":true,"value":"seed.txt"},"ownedBy":{"email":"a@b.com"},"type":"file","isShared":false,"modificationTime":"2026-01-01T00:00:00.000Z"}]
            """);
        var protonProvider = new ProtonDriveProvider(new ProtonDriveService(protonCli));
        var protonStore = new SyncStateStore(_dbPath, "proton:default");
        var protonExecutor = new SyncExecutor(protonProvider.Operations, protonStore, new LocalScanner(), new RemoteScanner(protonProvider));
        var panel = new SyncPanelViewModel(protonStore, protonExecutor, new SyncCrashRecovery(protonStore))
        {
            GetRemoteFolderChildren = protonProvider.Operations.ListFolderAsync,
        };
        var sut = new MainWindowViewModel(protonProvider, protonCache, new AppSettingsService(), panel);

        var dropboxCache = new DriveCacheService(Path.Combine(_tempAppData, "dropbox-cache.db"));
        await dropboxCache.SyncItemsAsync("/", [new DriveItem("/seed.txt", "seed.txt", IsFolder: false)]);
        sut.AddBrowsableAccount(NewDropbox("key", "me@example.com"), dropboxCache);
        return sut;
    }

    [Fact]
    public async Task SwitchToDropbox_ChangesTheActiveProviderLive_AndSwitchingBackRestoresProtonsRoot()
    {
        var sut = await BuildProtonWithDropboxAsync();
        Assert.True(sut.IsProtonActive);
        Assert.True(sut.SwitchToDropboxCommand.CanExecute(null));

        await sut.SwitchToDropboxCommand.ExecuteAsync();

        Assert.True(sut.IsDropboxActive);
        Assert.False(sut.IsProtonActive);
        Assert.Equal("Dropbox", sut.ActiveProviderDisplayName);
        Assert.Equal("/", sut.RootPath);
        Assert.Equal("/", sut.CurrentPath);
        Assert.False(sut.SwitchToDropboxCommand.CanExecute(null)); // already there
        Assert.Equal(nameof(ProviderId.Dropbox), new AppSettingsService().Load().ActiveProvider);

        await sut.SwitchToProtonCommand.ExecuteAsync();

        Assert.True(sut.IsProtonActive);
        Assert.False(sut.IsDropboxActive);
        Assert.Equal("/my-files", sut.RootPath);
    }

    [Fact]
    public async Task SwitchingToDropboxAndBackSeveralTimes_StaysResponsive()
    {
        var sut = await BuildProtonWithDropboxAsync();

        for (var round = 0; round < 3; round++)
        {
            await sut.SwitchToDropboxCommand.ExecuteAsync();
            Assert.True(sut.IsDropboxActive);
            Assert.False(sut.IsLoading);
            await sut.SwitchToProtonCommand.ExecuteAsync();
            Assert.True(sut.IsProtonActive);
            Assert.False(sut.IsLoading);
        }
    }

    [Fact]
    public async Task TheCatalogsDropboxEntry_IsSelectableByItsIndex_AndMatchesTheProvider()
    {
        var sut = await BuildProtonWithDropboxAsync();
        var index = sut.AvailableProviders.ToList().FindIndex(d => d.Id == ProviderId.Dropbox);

        Assert.Equal(3, index); // the Settings cards bind by position: Proton, OneDrive, Google Drive, Dropbox, Nextcloud, S3
        sut.SelectedProviderIndex = index;

        Assert.True(sut.IsDropboxActive);
    }
}

/// <summary>The listing's sync badges compare a row's remote hash with the baseline's, so the row must be tagged with the algorithm its own provider reports.</summary>
[Collection(AppDataCollection.Name)]
public class MainWindowListingFingerprintTests : IDisposable
{
    private readonly string _tempAppData = Directory.CreateTempSubdirectory("MyPersonalDrive.Tests.Fingerprint").FullName;
    private readonly string? _originalAppData;

    public MainWindowListingFingerprintTests()
    {
        _originalAppData = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _tempAppData);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _originalAppData);
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_tempAppData, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static readonly DriveItem WithHash = new("/a.txt", "a.txt", IsFolder: false, Size: 10, ContentHash: "abc");

    [Theory]
    [InlineData(RemoteHashAlgorithm.Sha1)]
    [InlineData(RemoteHashAlgorithm.Sha256)]
    [InlineData(RemoteHashAlgorithm.QuickXor)]
    [InlineData(RemoteHashAlgorithm.DropboxContentHash)]
    public void ARowIsTaggedWithTheAlgorithmItsProviderReports(RemoteHashAlgorithm algorithm)
        => Assert.Equal(algorithm, MainWindowViewModel.FingerprintOf(WithHash, "a.txt", algorithm).HashAlgorithm);

    [Fact]
    public void ARowWithNoHash_HasNoAlgorithmTag()
        => Assert.Null(MainWindowViewModel.FingerprintOf(new DriveItem("/Folder", "Folder", IsFolder: true), "Folder", RemoteHashAlgorithm.DropboxContentHash).HashAlgorithm);

    [Fact]
    public async Task ADropboxListing_SeesAChangedFile_BecauseTheRowCarriesDropboxsAlgorithm()
    {
        var store = new SyncStateStore(Path.Combine(_tempAppData, "sync.db"));
        var pair = await store.CreatePairAsync("/Docs", "/home/user/Docs", SyncDirection.TwoWay, ConflictPolicy.KeepBoth);
        var at = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
        await store.UpsertBaselineAsync(pair.Id, new SyncBaselineEntry("a.txt", false,
            new NodeFingerprint("a.txt", false, 100, at, null, "dropbox-hash", RemoteHashAlgorithm.DropboxContentHash),
            new NodeFingerprint("a.txt", false, 100, at, null, "dropbox-hash", RemoteHashAlgorithm.DropboxContentHash)), at);
        var lookup = await new SyncStatusService(store, "Dropbox").LookupRemoteAsync("/Docs");
        var unchanged = new DriveItem("/Docs/a.txt", "a.txt", false, 100, at, ContentHash: "dropbox-hash");
        var changed = new DriveItem("/Docs/a.txt", "a.txt", false, 100, at, ContentHash: "another-hash");

        var withTheRightTag = MainWindowViewModel.ComputeRemoteStatuses(lookup!, [unchanged, changed], RemoteHashAlgorithm.DropboxContentHash);

        Assert.Equal(SyncNodeStatus.Synced, withTheRightTag[0].Status);
        Assert.Equal(SyncNodeStatus.OutOfDate, withTheRightTag[1].Status);

        // Why the tag has to be the provider's own: tagged SHA-1 (the old behaviour for every provider), the comparer sees two
        // different algorithms, skips the hash, and falls back to size and time. A file whose content changed but whose size
        // and time did not then reads as synced.
        var withTheOldTag = MainWindowViewModel.ComputeRemoteStatuses(lookup!, [unchanged, changed], RemoteHashAlgorithm.Sha1);
        Assert.Equal(SyncNodeStatus.Synced, withTheOldTag[1].Status);
    }
}
