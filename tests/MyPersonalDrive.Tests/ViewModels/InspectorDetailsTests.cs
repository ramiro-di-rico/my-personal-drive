using Microsoft.Data.Sqlite;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services;
using MyPersonalDrive.Services.Providers.OneDrive;
using MyPersonalDrive.Services.Providers.Proton;
using MyPersonalDrive.Services.Sync;
using MyPersonalDrive.Tests.Fakes;
using MyPersonalDrive.ViewModels;
using MyPersonalDrive.ViewModels.Sync;
using Xunit;

namespace MyPersonalDrive.Tests.ViewModels;

/// <summary>
/// The inspector's data (docs/archive/PLAN-UX-ROUND-6.md C4): <c>InspectorProperties</c> and
/// <c>InspectorSyncRows</c> on the main view model, filled for exactly one selected item and cleared
/// for none or several, and built by the same method the Properties dialog uses. The sync lookup is
/// asynchronous, so the interesting case is a selection that moves on while it is still pending.
/// </summary>
[Collection(AppDataCollection.Name)]
public class InspectorDetailsTests : IDisposable
{
    private static readonly DateTimeOffset Modified = new(2026, 11, 20, 10, 30, 0, TimeSpan.Zero);
    private static readonly IReadOnlyList<SyncStatusRow> NoRows = [];

    private readonly string _tempAppData = Directory.CreateTempSubdirectory("MyPersonalDrive.Tests.Inspector").FullName;
    private readonly string? _originalAppData;

    public InspectorDetailsTests()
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

    private static SyncStatusRow Row(string account, SyncNodeStatus status = SyncNodeStatus.Synced)
        => new(account, status, status.ToString(), status == SyncNodeStatus.NotInPair ? null : "/my-files <-> /home/u", null);

    private sealed class NoopTextLoader : ITextFilePreviewLoader
    {
        public Task<TextFilePreview> LoadAsync(DriveItem item, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("not loaded in these tests");
    }

    private MainWindowViewModel BuildProton(ITextFilePreviewLoader? previewLoader = null)
    {
        var provider = new ProtonDriveProvider(new ProtonDriveService(new FakeCliExecutor()));
        var store = new SyncStateStore(Path.Combine(_tempAppData, "sync.db"));
        var syncExecutor = new SyncExecutor(provider.Operations, store, new LocalScanner(), new RemoteScanner(provider));
        var panel = new SyncPanelViewModel(store, syncExecutor, new SyncCrashRecovery(store));
        var viewModel = new MainWindowViewModel(provider, new DriveCacheService(Path.Combine(_tempAppData, "cache.db")), new AppSettingsService(), panel, previewLoader: previewLoader);
        viewModel.InspectorSyncLookupOverride = (_, _, _) => Task.FromResult(NoRows);
        return viewModel;
    }

    private MainWindowViewModel BuildOneDrive()
    {
        var handler = new FakeHttpMessageHandler();
        var tokenStore = new OneDriveTokenStore(_tempAppData);
        tokenStore.Save(new StoredOneDriveToken { AccessToken = "token", RefreshToken = "refresh", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) });
        var authenticator = new GraphAuthenticator("client-id", tokenStore, new HttpClient(new FakeHttpMessageHandler()));
        var provider = new OneDriveProvider(authenticator, new GraphHttpClient(authenticator, new HttpClient(handler)));
        var store = new SyncStateStore(Path.Combine(_tempAppData, "sync-od.db"));
        var syncExecutor = new SyncExecutor(provider.Operations, store, new LocalScanner(), new RemoteScanner(provider));
        var panel = new SyncPanelViewModel(store, syncExecutor, new SyncCrashRecovery(store));
        var viewModel = new MainWindowViewModel(provider, new DriveCacheService(Path.Combine(_tempAppData, "cache-od.db")), new AppSettingsService(), panel);
        viewModel.InspectorSyncLookupOverride = (_, _, _) => Task.FromResult(NoRows);
        return viewModel;
    }

    private static void Load(MainWindowViewModel viewModel)
        => viewModel.DisplayItems(
        [
            new DriveItem("/my-files/Docs", "Docs", IsFolder: true, ModifiedAt: Modified),
            new DriveItem("/my-files/a.txt", "a.txt", IsFolder: false, Size: 1_204_331, ModifiedAt: Modified, Owner: "me"),
            new DriveItem("/my-files/b.txt", "b.txt", IsFolder: false, Size: 2_000, ModifiedAt: Modified),
        ]);

    private static DriveNodeViewModel Node(MainWindowViewModel viewModel, string name)
        => viewModel.RootItems.Single(n => n.DisplayName == name);

    [Fact]
    public async Task NothingSelected_HasNoPropertiesAndNoSyncRows()
    {
        var viewModel = BuildProton();
        viewModel.InspectorSyncLookupOverride = (_, _, _) => Task.FromResult<IReadOnlyList<SyncStatusRow>>([Row("Proton Drive")]);
        Load(viewModel);

        Assert.Empty(viewModel.InspectorProperties);
        Assert.Empty(viewModel.InspectorSyncRows);

        // And again once a selection has come and gone.
        await Node(viewModel, "a.txt").SelectCommand.ExecuteAsync();
        Assert.NotEmpty(viewModel.InspectorProperties);
        viewModel.ToggleSelection(Node(viewModel, "a.txt"));

        Assert.Equal(0, viewModel.SelectedCount);
        Assert.Empty(viewModel.InspectorProperties);
        Assert.Empty(viewModel.InspectorSyncRows);
    }

    [Fact]
    public async Task OneFile_ListsSizeModifiedOwnerAndPath_AndTheSyncRowsTheLookupReturned()
    {
        var viewModel = BuildProton();
        viewModel.InspectorSyncLookupOverride = (_, _, _) => Task.FromResult<IReadOnlyList<SyncStatusRow>>([Row("Proton Drive")]);
        Load(viewModel);

        await Node(viewModel, "a.txt").SelectCommand.ExecuteAsync();
        await Task.Yield();

        Assert.Equal(["Size", "Modified", "Owner", "Path"], viewModel.InspectorProperties.Select(f => f.Label));
        Assert.Equal(ByteSize.Format(1_204_331), viewModel.InspectorProperties[0].Value);
        var path = viewModel.InspectorProperties[^1];
        Assert.Equal("/my-files/a.txt", path.Value);
        Assert.True(path.IsCopyable);
        Assert.Equal("Proton Drive", Assert.Single(viewModel.InspectorSyncRows).Account);
    }

    [Fact]
    public async Task OneFolder_HasNoSize_AndAsksTheLookupAboutAFolder()
    {
        var viewModel = BuildProton();
        bool? askedAboutAFolder = null;
        viewModel.InspectorSyncLookupOverride = (_, _, isFolder) =>
        {
            askedAboutAFolder = isFolder;
            return Task.FromResult<IReadOnlyList<SyncStatusRow>>([Row("Proton Drive", SyncNodeStatus.NotInPair)]);
        };
        Load(viewModel);

        await Node(viewModel, "Docs").SelectCommand.ExecuteAsync();
        await Task.Yield();

        Assert.Equal(["Modified", "Path"], viewModel.InspectorProperties.Select(f => f.Label));
        Assert.True(askedAboutAFolder);
        Assert.Equal(SyncNodeStatus.NotInPair, Assert.Single(viewModel.InspectorSyncRows).Status);
    }

    [Fact]
    public async Task SeveralSelected_ClearsBoth()
    {
        var viewModel = BuildProton();
        viewModel.InspectorSyncLookupOverride = (_, _, _) => Task.FromResult<IReadOnlyList<SyncStatusRow>>([Row("Proton Drive")]);
        Load(viewModel);
        await Node(viewModel, "a.txt").SelectCommand.ExecuteAsync();
        await Task.Yield();
        Assert.NotEmpty(viewModel.InspectorProperties);
        Assert.NotEmpty(viewModel.InspectorSyncRows);

        viewModel.ToggleSelection(Node(viewModel, "b.txt"));

        Assert.True(viewModel.HasMultipleSelected);
        Assert.Empty(viewModel.InspectorProperties);
        Assert.Empty(viewModel.InspectorSyncRows);
    }

    [Fact]
    public async Task ASelectionThatMovesOnWhileALookupIsPending_IsNotOverwrittenByTheStaleAnswer()
    {
        var viewModel = BuildProton();
        var pending = PendingLookups(viewModel);
        Load(viewModel);

        await Node(viewModel, "a.txt").SelectCommand.ExecuteAsync();
        await Node(viewModel, "b.txt").SelectCommand.ExecuteAsync();

        // The newer lookup answers first, then the older one limps in.
        pending["/my-files/b.txt"].SetResult([Row("for b")]);
        pending["/my-files/a.txt"].SetResult([Row("for a")]);
        await Task.Yield();

        Assert.Equal("for b", Assert.Single(viewModel.InspectorSyncRows).Account);
    }

    [Fact]
    public async Task AStaleAnswerArrivingFirst_IsDropped_AndTheRowsStayEmptyUntilTheCurrentOneLands()
    {
        var viewModel = BuildProton();
        var pending = PendingLookups(viewModel);
        Load(viewModel);

        await Node(viewModel, "a.txt").SelectCommand.ExecuteAsync();
        await Node(viewModel, "b.txt").SelectCommand.ExecuteAsync();

        pending["/my-files/a.txt"].SetResult([Row("for a")]);
        await Task.Yield();
        Assert.Empty(viewModel.InspectorSyncRows);

        pending["/my-files/b.txt"].SetResult([Row("for b")]);
        await Task.Yield();
        Assert.Equal("for b", Assert.Single(viewModel.InspectorSyncRows).Account);
    }

    [Fact]
    public async Task AnAnswerForAnItemThatIsNoLongerSelected_DoesNotAppearWhenNothingIsSelected()
    {
        var viewModel = BuildProton();
        var pending = PendingLookups(viewModel);
        Load(viewModel);

        await Node(viewModel, "a.txt").SelectCommand.ExecuteAsync();
        viewModel.ToggleSelection(Node(viewModel, "a.txt"));
        Assert.Equal(0, viewModel.SelectedCount);

        pending["/my-files/a.txt"].SetResult([Row("for a")]);
        await Task.Yield();

        Assert.Empty(viewModel.InspectorSyncRows);
    }

    [Fact]
    public async Task TheInspectorAndTheDialog_AgreeOnTheSharedFields()
    {
        var viewModel = BuildProton();
        Load(viewModel);
        IReadOnlyList<PropertyField>? dialogFields = null;
        viewModel.RequestShowPropertiesAsync = (_, fields, _) =>
        {
            dialogFields = fields;
            return Task.CompletedTask;
        };

        await Node(viewModel, "a.txt").SelectCommand.ExecuteAsync();
        await viewModel.ShowPropertiesAsync(Node(viewModel, "a.txt").Item);

        // The dialog is unchanged: name, path and type first, then the exact byte count.
        Assert.NotNull(dialogFields);
        Assert.Equal(["Name", "Path", "Type", "Size", "Modified"], dialogFields.Select(f => f.Label));
        Assert.Contains("1,204,331", dialogFields.Single(f => f.Label == "Size").Value);
        Assert.Equal(
            dialogFields.Single(f => f.Label == "Path").Value,
            viewModel.InspectorProperties.Single(f => f.Label == "Path").Value);
        Assert.Equal(
            dialogFields.Single(f => f.Label == "Modified").Value,
            viewModel.InspectorProperties.Single(f => f.Label == "Modified").Value);
    }

    [Fact]
    public async Task Open_IsExecutableAfterAPlainClickOnAFile_WhenAPreviewLoaderIsConfigured_AndNotOnAFolder()
    {
        // The inspector's Open button is ViewSelectedFileCommand. It is only disabled when the view model
        // has no preview loader at all (a bare capture or test harness), never because of how a row is selected.
        var withoutLoader = BuildProton();
        Load(withoutLoader);
        await Node(withoutLoader, "b.txt").SelectCommand.ExecuteAsync();
        Assert.False(withoutLoader.ViewSelectedFileCommand.CanExecute(null));

        var viewModel = BuildProton(new NoopTextLoader());
        Load(viewModel);
        await Node(viewModel, "b.txt").SelectCommand.ExecuteAsync();
        Assert.True(viewModel.ViewSelectedFileCommand.CanExecute(null));

        await Node(viewModel, "Docs").SelectCommand.ExecuteAsync();
        Assert.False(viewModel.ViewSelectedFileCommand.CanExecute(null));
    }

    [Fact]
    public async Task Sharing_IsOnlyListedWhenTheProviderHasShareLinks()
    {
        var proton = BuildProton();
        Load(proton);
        await Node(proton, "a.txt").SelectCommand.ExecuteAsync();
        Assert.DoesNotContain(proton.InspectorProperties, f => f.Label == "Sharing");

        var oneDrive = BuildOneDrive();
        Load(oneDrive);
        await Node(oneDrive, "a.txt").SelectCommand.ExecuteAsync();
        Assert.Equal("No", oneDrive.InspectorProperties.Single(f => f.Label == "Sharing").Value);
    }

    /// <summary>A lookup that stays open until the test completes it, one completion source per remote path.</summary>
    private static Dictionary<string, TaskCompletionSource<IReadOnlyList<SyncStatusRow>>> PendingLookups(MainWindowViewModel viewModel)
    {
        var pending = new Dictionary<string, TaskCompletionSource<IReadOnlyList<SyncStatusRow>>>
        {
            ["/my-files/a.txt"] = new(),
            ["/my-files/b.txt"] = new(),
        };
        viewModel.InspectorSyncLookupOverride = (remote, _, _) => pending[remote!].Task;
        return pending;
    }
}
