using Microsoft.Data.Sqlite;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Providers.Generic;
using MyPersonalDrive.Services.Providers.Proton;
using MyPersonalDrive.Services.Sync;
using MyPersonalDrive.Tests.Fakes;
using MyPersonalDrive.ViewModels;
using MyPersonalDrive.ViewModels.Shell;
using MyPersonalDrive.ViewModels.Sync;
using Xunit;

namespace MyPersonalDrive.Tests.ViewModels;

/// <summary>
/// docs/archive/PLAN-UX-ROUND-6.md C1. The sidebar derives everything from <see cref="MainWindowViewModel"/>
/// and forwards to its commands, so these tests drive the real shell and read the sidebar back.
/// The provider-switch tests reproduce the P10 Appendix A2 scenario from
/// <c>ProviderContextSwitcherTests</c> through the sidebar's own entry point.
/// </summary>
[Collection(AppDataCollection.Name)]
public class SidebarViewModelTests : IDisposable
{
    private readonly string _tempAppData = Directory.CreateTempSubdirectory("MyPersonalDrive.Tests.Sidebar").FullName;
    private readonly string _dbPath;
    private readonly string? _originalAppData;

    public SidebarViewModelTests()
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

    private sealed record Harness(MainWindowViewModel Shell, AppSettingsService Settings, SyncStateStore Store, SyncExecutor Executor);

    private async Task<Harness> BuildAsync(StorageUsageStore? usageStore = null, Action<AppSettings>? configure = null)
    {
        var settings = new AppSettingsService();
        settings.Update(s =>
        {
            s.IsAuthenticated = true;
            s.ProtonAccountLabel = "alice@proton.me";
            s.GoogleDriveAccountLabel = "alice@gmail.com";
            s.IsGoogleDriveAuthenticated = true;
            s.IsNextcloudAuthenticated = false;
            configure?.Invoke(s);
        });

        var cli = new FakeCliExecutor();
        cli.RespondForPath("/my-files", """
            [{"uid":"u1","parentUid":"parent","name":{"ok":true,"value":"seed.txt"},"ownedBy":{"email":"a@b.com"},"type":"file","isShared":false,"modificationTime":"2026-01-01T00:00:00.000Z"}]
            """);
        var protonProvider = new ProtonDriveProvider(new ProtonDriveService(cli));
        var store = new SyncStateStore(_dbPath);
        var executor = new SyncExecutor(protonProvider.Operations, store, new LocalScanner(), new RemoteScanner(protonProvider));
        var panel = new SyncPanelViewModel(store, executor, new SyncCrashRecovery(store));
        var cache = new DriveCacheService(Path.Combine(_tempAppData, "cache.db"));
        await cache.SyncItemsAsync("/my-files", [new DriveItem("/my-files/seed.txt", "seed.txt", IsFolder: false)]);
        var vm = new MainWindowViewModel(protonProvider, cache, settings, panel, usageStore: usageStore);

        var google = new GenericCloudDriveProvider(ProviderId.GoogleDrive, "Google Drive", "alice@gmail.com", isAuthenticated: true);
        var googleCache = new DriveCacheService(Path.Combine(_tempAppData, "google-cache.db"));
        await googleCache.SyncItemsAsync("/", [new DriveItem("/gdrive.txt", "gdrive.txt", IsFolder: false)]);
        vm.AddBrowsableAccount(google, googleCache);
        var nextcloud = new GenericCloudDriveProvider(ProviderId.Nextcloud, "Nextcloud", "admin@nextcloud.local", isAuthenticated: false);
        var nextcloudCache = new DriveCacheService(Path.Combine(_tempAppData, "nextcloud-cache.db"));
        await nextcloudCache.SyncItemsAsync("/", [new DriveItem("/nc.txt", "nc.txt", IsFolder: false)]);
        vm.AddBrowsableAccount(nextcloud, nextcloudCache);

        return new Harness(vm, settings, store, executor);
    }

    // SelectedProviderIndex's setter starts the switch and does not wait for it, exactly as the
    // ComboBox's binding does, so the tests wait for the outcome the same way a user would.
    private static async Task UntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition(), "the condition was not reached in time");
    }

    // A switch announces the new provider a few statements before it clears its own re-entrancy
    // guard (that is what the guard is for), so a second activation fired the instant the first one
    // looks done is ignored. A user cannot click that fast; a test can, so it waits the switch out.
    private static async Task SettledAsync(Harness h, Func<bool> condition)
    {
        await UntilAsync(() => condition() && !h.Shell.IsLoading);
        await Task.Delay(100);
    }

    private static LocationItemViewModel Location(SidebarViewModel sidebar, ProviderId id)
        => sidebar.Locations.Single(l => l.Provider == id);

    [Fact]
    public async Task Locations_HaveOneItemPerProvider_ThenThisComputer()
    {
        var h = await BuildAsync();
        var locations = h.Shell.Sidebar.Locations;

        Assert.Equal(h.Shell.AvailableProviders.Count + 1, locations.Count);
        for (var i = 0; i < h.Shell.AvailableProviders.Count; i++)
        {
            Assert.Equal(h.Shell.AvailableProviders[i].Id, locations[i].Provider);
            Assert.Equal(h.Shell.AvailableProviders[i].DisplayName, locations[i].Title);
            Assert.Equal(i, locations[i].ProviderIndex);
        }

        var local = locations[^1];
        Assert.Null(local.Provider);
        Assert.True(local.IsLocal);
        Assert.Equal("This computer", local.Title);
        Assert.Equal(h.Shell.LocalExplorer.FreeSpaceLabel, local.Subtitle);
        Assert.True(local.IsSignedIn);
        Assert.False(local.ShowsStatusDot);
    }

    [Fact]
    public async Task EachLocation_ShowsItsAccountAndSignedInState_AndNamesItselfForScreenReaders()
    {
        var h = await BuildAsync();
        var sidebar = h.Shell.Sidebar;

        var proton = Location(sidebar, ProviderId.Proton);
        Assert.True(proton.IsSignedIn);
        Assert.Equal("alice@proton.me", proton.Subtitle);
        Assert.Equal("Proton Drive, signed in as alice@proton.me", proton.AccessibleName);

        var nextcloud = Location(sidebar, ProviderId.Nextcloud);
        Assert.False(nextcloud.IsSignedIn);
        Assert.True(nextcloud.IsSignedOut);
        Assert.Equal("Sign in…", nextcloud.Subtitle);
        Assert.Equal("Nextcloud, not signed in", nextcloud.AccessibleName);
    }

    [Fact]
    public async Task ActiveState_FollowsTheShell_AcrossExplorerSyncAndSettings()
    {
        var h = await BuildAsync();
        var sidebar = h.Shell.Sidebar;
        var proton = Location(sidebar, ProviderId.Proton);

        // Explorer: the browsed provider is the active location, Sync and Settings are not.
        Assert.True(proton.IsActive);
        Assert.True(proton.ShowsActiveBar);
        Assert.False(sidebar.IsSyncActive);
        Assert.False(sidebar.IsSettingsActive);
        Assert.Single(sidebar.Locations, l => l.IsActive);

        await h.Shell.ShowSyncCommand.ExecuteAsync();
        Assert.True(sidebar.IsSyncActive);
        Assert.False(sidebar.IsSettingsActive);
        Assert.DoesNotContain(sidebar.Locations, l => l.IsActive);

        await h.Shell.ShowSettingsCommand.ExecuteAsync();
        Assert.False(sidebar.IsSyncActive);
        Assert.True(sidebar.IsSettingsActive);
        Assert.DoesNotContain(sidebar.Locations, l => l.IsActive);

        await h.Shell.ShowExplorerCommand.ExecuteAsync();
        Assert.False(sidebar.IsSettingsActive);
        Assert.True(proton.IsActive);
    }

    [Fact]
    public async Task ActiveState_RaisesPropertyChanged_SoTheViewRepaints()
    {
        var h = await BuildAsync();
        var raised = new List<string?>();
        h.Shell.Sidebar.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        await h.Shell.ShowSyncCommand.ExecuteAsync();

        Assert.Contains(nameof(SidebarViewModel.IsSyncActive), raised);
    }

    [Fact]
    public async Task ThisComputer_IsSecondaryActive_OnlyWhileTheSplitIsOpenInTheExplorer()
    {
        var h = await BuildAsync(configure: s => s.ShowLocalExplorerPanel = false);
        var local = h.Shell.Sidebar.Locations[^1];

        Assert.False(local.IsSecondaryActive);

        await h.Shell.ToggleLocalExplorerPanelCommand.ExecuteAsync();
        Assert.True(local.IsSecondaryActive);
        Assert.True(local.ShowsActiveBar);
        // Secondary: the bar, not the fill, because the cloud location is still the one on screen.
        Assert.False(local.IsActive);
        Assert.True(Location(h.Shell.Sidebar, ProviderId.Proton).IsActive);

        await h.Shell.ShowSettingsCommand.ExecuteAsync();
        Assert.False(local.IsSecondaryActive);
    }

    // The same path as the header ComboBox: the index goes into SelectedProviderIndex, from any view.
    [Fact]
    public async Task ActivatingAProviderLocation_SwitchesThroughSelectedProviderIndex()
    {
        var h = await BuildAsync();
        var sidebar = h.Shell.Sidebar;
        var google = Location(sidebar, ProviderId.GoogleDrive);

        await google.ActivateCommand.ExecuteAsync();
        await UntilAsync(() => h.Shell.IsGoogleDriveActive);

        Assert.Equal(google.ProviderIndex, h.Shell.SelectedProviderIndex);
        Assert.Equal("Google Drive", h.Shell.ActiveProviderDisplayName);
        await UntilAsync(() => google.IsActive);
        Assert.Single(sidebar.Locations, l => l.IsActive);
    }

    [Fact]
    public async Task ActivatingAProviderLocation_FromSync_ReturnsToTheExplorerFirst()
    {
        var h = await BuildAsync();
        await h.Shell.ShowSyncCommand.ExecuteAsync();

        await Location(h.Shell.Sidebar, ProviderId.GoogleDrive).ActivateCommand.ExecuteAsync();
        await UntilAsync(() => h.Shell.IsGoogleDriveActive);

        Assert.Equal(MainView.Explorer, h.Shell.ActiveView);
        await UntilAsync(() => Location(h.Shell.Sidebar, ProviderId.GoogleDrive).IsActive);
        Assert.False(h.Shell.Sidebar.IsSyncActive);
    }

    [Fact]
    public async Task ActivatingTheCurrentProvider_FromSettings_JustReturnsToTheExplorer()
    {
        var h = await BuildAsync();
        await h.Shell.ShowSettingsCommand.ExecuteAsync();

        await Location(h.Shell.Sidebar, ProviderId.Proton).ActivateCommand.ExecuteAsync();

        Assert.Equal(MainView.Explorer, h.Shell.ActiveView);
        Assert.True(h.Shell.IsProtonActive);
        Assert.True(Location(h.Shell.Sidebar, ProviderId.Proton).IsActive);
    }

    // P10 Appendix A2: the ComboBox lost its selection because the provider list was replaced or
    // recomputed under it. The sidebar must keep working when a descriptor is recomputed between
    // two activations: same rows, updated in place, and an old row still lands on the right provider.
    [Fact]
    public async Task ActivatingAProviderLocation_SurvivesADescriptorRecomputation()
    {
        var h = await BuildAsync();
        var sidebar = h.Shell.Sidebar;
        var rowsBefore = sidebar.Locations.ToList();
        var providersBefore = h.Shell.AvailableProviders;
        var changes = 0;
        sidebar.Locations.CollectionChanged += (_, _) => changes++;

        // Google's label changes in settings; the next switch recomputes every descriptor, which
        // replaces Google's element in AvailableProviders.
        h.Settings.Update(s => s.GoogleDriveAccountLabel = "alice.new@gmail.com");
        await Location(sidebar, ProviderId.Nextcloud).ActivateCommand.ExecuteAsync();
        await SettledAsync(h, () => h.Shell.IsNextcloudActive);

        Assert.Same(providersBefore, h.Shell.AvailableProviders);
        Assert.Equal("alice.new@gmail.com", Location(sidebar, ProviderId.GoogleDrive).Subtitle);
        Assert.Equal(rowsBefore.Count, sidebar.Locations.Count);
        for (var i = 0; i < rowsBefore.Count; i++)
        {
            Assert.Same(rowsBefore[i], sidebar.Locations[i]);
        }

        Assert.Equal(0, changes);

        // The row captured before the recomputation still resolves to the right provider.
        var google = rowsBefore.Single(l => l.Provider == ProviderId.GoogleDrive);
        await google.ActivateCommand.ExecuteAsync();
        await UntilAsync(() => h.Shell.IsGoogleDriveActive);

        Assert.Equal(google.ProviderIndex, h.Shell.SelectedProviderIndex);
        await UntilAsync(() => google.IsActive);
        Assert.Single(sidebar.Locations, l => l.IsActive);
    }

    [Fact]
    public async Task WalkingThroughEveryLocation_KeepsExactlyOneActive_AndTheIndexPointingAtIt()
    {
        var h = await BuildAsync();
        var sidebar = h.Shell.Sidebar;

        foreach (var id in new[] { ProviderId.GoogleDrive, ProviderId.Nextcloud, ProviderId.Proton, ProviderId.GoogleDrive })
        {
            var row = Location(sidebar, id);
            await row.ActivateCommand.ExecuteAsync();
            await SettledAsync(h, () => row.IsActive);

            Assert.Single(sidebar.Locations, l => l.IsActive);
            Assert.Equal(row.ProviderIndex, h.Shell.SelectedProviderIndex);
            Assert.Equal(row.Title, h.Shell.ActiveProviderDisplayName);
        }
    }

    [Fact]
    public async Task ActivatingThisComputer_OpensTheSplit_AndAsksTheViewToFocusIt()
    {
        var h = await BuildAsync(configure: s => s.ShowLocalExplorerPanel = false);
        Assert.False(h.Shell.IsLocalExplorerPanelVisible);
        await h.Shell.ShowSyncCommand.ExecuteAsync();
        var focusRequests = 0;
        h.Shell.Sidebar.FocusLocalPaneRequested += (_, _) => focusRequests++;

        await h.Shell.Sidebar.Locations[^1].ActivateCommand.ExecuteAsync();

        Assert.Equal(MainView.Explorer, h.Shell.ActiveView);
        Assert.True(h.Shell.IsLocalExplorerPanelVisible);
        Assert.Equal(1, focusRequests);

        // A second activation does not toggle the split shut again.
        await h.Shell.Sidebar.Locations[^1].ActivateCommand.ExecuteAsync();
        Assert.True(h.Shell.IsLocalExplorerPanelVisible);
        Assert.Equal(2, focusRequests);
    }

    [Fact]
    public async Task TheStorageMeter_IsHidden_WhenNoUsageWasMeasured()
    {
        var h = await BuildAsync();

        // Files whose size no provider reported: nothing was measured (docs/archive/PLAN-UX-ROUND-4.md Y2).
        h.Shell.DisplayItems(new List<DriveItem>
        {
            new("/my-files/Notas.gdoc", "Notas.gdoc", false, null),
        });

        Assert.False(h.Shell.IsQuotaUsageKnown);
        Assert.False(h.Shell.Sidebar.IsStorageMeterVisible);
        Assert.Equal(string.Empty, h.Shell.Sidebar.StorageLabel);
    }

    [Fact]
    public async Task TheStorageLabel_WithoutATotal_IsTextOnly_AndSaysWhenItIsALowerBound()
    {
        var h = await BuildAsync();

        h.Shell.DisplayItems(new List<DriveItem>
        {
            new("/my-files/a.pdf", "a.pdf", false, 100L * 1024 * 1024),
            new("/my-files/Docs", "Docs", true, null),
        });

        var sidebar = h.Shell.Sidebar;
        Assert.True(h.Shell.IsQuotaUsageKnown);
        Assert.StartsWith("Proton Drive · ", sidebar.StorageLabel);
        Assert.Contains("100", sidebar.StorageLabel);
        Assert.Contains("≥", sidebar.StorageLabel);
        // No total was reported, so there is nothing to draw a bar against (D13).
        Assert.False(sidebar.IsStorageMeterVisible);
        Assert.Equal(0, sidebar.StorageFraction);
    }

    [Fact]
    public async Task TheStorageMeter_IsShownWithAFraction_WhenTheAccountReportedATotal()
    {
        var usage = new StorageUsageStore(_dbPath, "proton:default");
        await usage.SaveAsync(new StorageUsage(5L * 1024 * 1024 * 1024, 15L * 1024 * 1024 * 1024), DateTimeOffset.UtcNow);
        var h = await BuildAsync(usage);
        var sidebar = h.Shell.Sidebar;

        await UntilAsync(() => sidebar.IsStorageMeterVisible);

        Assert.Equal(1d / 3, sidebar.StorageFraction, precision: 3);
        Assert.Contains("5", sidebar.StorageLabel);
        Assert.Contains("15", sidebar.StorageLabel);
        Assert.StartsWith("Proton Drive · ", sidebar.StorageLabel);
        Assert.Equal($"Storage used: {sidebar.StorageLabel}", sidebar.StorageAccessibleName);
    }

    [Fact]
    public async Task Dropbox_IsOneOfTheLocations_WithItsOwnSignInState()
    {
        var h = await BuildAsync(configure: s =>
        {
            s.IsDropboxAuthenticated = true;
            s.DropboxAccountLabel = "alice@dropbox.example";
        });

        var dropbox = Location(h.Shell.Sidebar, ProviderId.Dropbox);

        Assert.Equal("Dropbox", dropbox.Title);
        Assert.True(dropbox.IsSignedIn);
        Assert.False(Location(h.Shell.Sidebar, ProviderId.Nextcloud).IsSignedIn); // not Dropbox's flag by mistake
    }

    [Fact]
    public async Task FailingPairCount_FollowsTheSyncPanel_AndTheLabelIsPlural()
    {
        var h = await BuildAsync();
        var sidebar = h.Shell.Sidebar;
        Assert.Equal(0, sidebar.FailingPairCount);
        Assert.False(sidebar.HasFailingPairs);

        var raised = new List<string?>();
        sidebar.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        var localRoot = Directory.CreateDirectory(Path.Combine(_tempAppData, "sync-a")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(_tempAppData, "sync-b")).FullName;
        var first = await h.Store.CreatePairAsync("/a", localRoot, SyncDirection.RemoteToLocal, ConflictPolicy.Ask);
        var second = await h.Store.CreatePairAsync("/b", other, SyncDirection.RemoteToLocal, ConflictPolicy.Ask);
        await h.Store.UpdatePairStatusAsync(first.Id, DateTimeOffset.UtcNow, SyncPairStatus.Error, "failed");
        await h.Store.UpdatePairStatusAsync(second.Id, DateTimeOffset.UtcNow, SyncPairStatus.Error, "failed");

        await h.Shell.SyncPanel.InitializeAsync();

        Assert.Equal(2, sidebar.FailingPairCount);
        Assert.True(sidebar.HasFailingPairs);
        Assert.Equal("2 sync pairs need attention", sidebar.FailingPairsLabel);
        Assert.Contains(nameof(SidebarViewModel.FailingPairCount), raised);
    }

    [Fact]
    public async Task TransferCount_FollowsTheTransferQueue()
    {
        var h = await BuildAsync();
        var sidebar = h.Shell.Sidebar;
        Assert.Equal(0, sidebar.TransferCount);
        Assert.False(sidebar.HasTransfers);

        h.Shell.TransferQueue.Items.Add(new TransferItemViewModel(TransferDirection.Upload, "a.txt", "/", new CancellationTokenSource()));

        Assert.Equal(1, sidebar.TransferCount);
        Assert.True(sidebar.HasTransfers);
    }

    [Fact]
    public async Task ShowTransfers_SwitchesAnOpenLogDrawerToTheTransfersTab()
    {
        var h = await BuildAsync();
        await h.Shell.Console.ShowLogCommand.ExecuteAsync();
        Assert.True(h.Shell.Console.IsCommandConsoleVisible);
        Assert.Equal(DrawerTab.Log, h.Shell.Console.ActiveDrawerTab);

        await h.Shell.Sidebar.ShowTransfersCommand.ExecuteAsync();

        Assert.True(h.Shell.Console.IsCommandConsoleVisible);
        Assert.Equal(DrawerTab.Transfers, h.Shell.Console.ActiveDrawerTab);
    }

    [Fact]
    public async Task ShowTransfers_OpensAClosedDrawerOnTheTransfersTab()
    {
        var h = await BuildAsync();
        Assert.False(h.Shell.Console.IsCommandConsoleVisible);

        await h.Shell.Sidebar.ShowTransfersCommand.ExecuteAsync();

        Assert.True(h.Shell.Console.IsCommandConsoleVisible);
        Assert.Equal(DrawerTab.Transfers, h.Shell.Console.ActiveDrawerTab);
    }

    [Fact]
    public async Task New_IsEnabledOnlyWhileSignedIn()
    {
        var h = await BuildAsync();
        Assert.True(h.Shell.Sidebar.IsNewEnabled);

        await h.Shell.SwitchBrowserAccountAsync(ProviderId.Nextcloud);

        Assert.False(h.Shell.Sidebar.IsNewEnabled);
    }

    [Fact]
    public async Task TheFooterAndNavCommands_AreTheShellsOwn()
    {
        var h = await BuildAsync();
        var sidebar = h.Shell.Sidebar;

        Assert.Same(h.Shell.ShowSyncCommand, sidebar.ShowSyncCommand);
        Assert.Same(h.Shell.ShowSettingsCommand, sidebar.ShowSettingsCommand);
        Assert.Same(h.Shell.ToggleThemeCommand, sidebar.ToggleThemeCommand);
        Assert.Same(h.Shell.ToggleCompactModeCommand, sidebar.ToggleCompactModeCommand);
        Assert.Same(h.Shell.CreateFolderCommand, sidebar.CreateFolderCommand);
        Assert.Same(h.Shell.UploadCommand, sidebar.UploadCommand);

        await sidebar.ToggleCompactModeCommand.ExecuteAsync();
        Assert.True(h.Shell.IsCompactMode);
    }
}
