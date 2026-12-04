using Microsoft.Data.Sqlite;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services;
using MyPersonalDrive.Services.Localization;
using MyPersonalDrive.Services.Providers.Proton;
using MyPersonalDrive.Services.Sync;
using MyPersonalDrive.Tests.Fakes;
using MyPersonalDrive.ViewModels;
using MyPersonalDrive.ViewModels.Sync;
using Xunit;

namespace MyPersonalDrive.Tests.ViewModels;

/// <summary>
/// The explorer top bar's search box says "Search {folder}" (docs/archive/PLAN-UX-ROUND-6.md, C5; pack 05
/// <c>explorer.search.placeholder.in</c>). The folder is the one being browsed, so the text has to
/// follow both a navigation and a language switch.
///
/// XDG_CONFIG_HOME is redirected for the reason described in <see cref="AppDataCollection"/>.
/// </summary>
[Collection(AppDataCollection.Name)]
public class SearchPlaceholderTests : IDisposable
{
    private readonly string _tempAppData = Directory.CreateTempSubdirectory("MyPersonalDrive.Tests.SearchPlaceholder").FullName;
    private readonly string? _originalAppData;
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"mypersonaldrive-searchplaceholder-{Guid.NewGuid():N}.db");

    public SearchPlaceholderTests()
    {
        _originalAppData = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _tempAppData);
        Localizer.Instance.SetLanguage(LanguageCatalog.DefaultCode);
    }

    public void Dispose()
    {
        Localizer.Instance.SetLanguage(LanguageCatalog.DefaultCode);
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

    private MainWindowViewModel Build()
    {
        var provider = new ProtonDriveProvider(new ProtonDriveService(new FakeCliExecutor()));
        var store = new SyncStateStore(_dbPath);
        var executor = new SyncExecutor(provider.Operations, store, new LocalScanner(), new RemoteScanner(provider));
        return new MainWindowViewModel(
            provider,
            new DriveCacheService(Path.Combine(_tempAppData, "cache.db")),
            new AppSettingsService(),
            new SyncPanelViewModel(store, executor, new SyncCrashRecovery(store)));
    }

    /// <summary>
    /// Opens the folder through the row command the view binds. The breadcrumbs move synchronously, before the
    /// command's first real await, and that is all this needs. The listing that follows wants a running UI
    /// dispatcher, which a plain unit test does not have (awaiting it hangs the test host), so the command is
    /// started and not awaited.
    /// </summary>
    private static void OpenFolder(MainWindowViewModel sut, string name)
    {
        sut.DisplayItems([new DriveItem($"{sut.CurrentPath}/{name}", name, IsFolder: true)]);
        _ = sut.RootItems.Single().ActivateCommand.ExecuteAsync();
    }

    [Fact]
    public void AtTheRoot_NamesTheRootFolder()
    {
        var sut = Build();

        Assert.Equal("Search my-files", sut.SearchPlaceholder);
    }

    [Fact]
    public void InANestedFolder_NamesThatFolder_AndRaisesPropertyChanged()
    {
        var sut = Build();
        var raised = new System.Collections.Concurrent.ConcurrentQueue<string?>();
        sut.PropertyChanged += (_, e) => raised.Enqueue(e.PropertyName);

        OpenFolder(sut, "Projects");

        Assert.Equal("/my-files/Projects", sut.CurrentPath);
        Assert.Equal("Search Projects", sut.SearchPlaceholder);
        Assert.Contains(nameof(MainWindowViewModel.SearchPlaceholder), raised);
    }

    [Fact]
    public void SwitchingLanguage_RewritesThePlaceholder_KeepingTheFolder()
    {
        var sut = Build();
        OpenFolder(sut, "Projects");
        var raised = new System.Collections.Concurrent.ConcurrentQueue<string?>();
        sut.PropertyChanged += (_, e) => raised.Enqueue(e.PropertyName);

        Localizer.Instance.SetLanguage("es");

        Assert.Equal("Buscar en Projects", sut.SearchPlaceholder);
        // The language change announces itself with the empty "everything changed" name, which bindings honour.
        Assert.Contains(string.Empty, raised);
    }
}
