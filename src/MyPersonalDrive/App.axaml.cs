using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services;
using MyPersonalDrive.Services.Localization;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Providers.OneDrive;
using MyPersonalDrive.Services.Providers.Proton;
using MyPersonalDrive.Services.Sync;
using MyPersonalDrive.Services.Transfer;
using MyPersonalDrive.ViewModels;
using MyPersonalDrive.ViewModels.Sync;
using MyPersonalDrive.Views;

namespace MyPersonalDrive;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var settings = new AppSettingsService();
            var startupSettings = settings.Load();
            ApplyTheme(startupSettings.ThemeOrDefault());
            // Before any ViewModel is constructed, so the first labels they compute are already in
            // the right language (docs/archive/PLAN-I18N.md §2.5).
            Localizer.Instance.SetLanguage(startupSettings.LanguageOrDefault());
            // Anything still staged is from a drive-to-drive relay that crashed mid-batch; every
            // file there can be downloaded again (docs/archive/PLAN-CLOUD-TRANSFER.md §2.4).
            var relayStaging = new RelayStaging(settings.BaseFolder);
            relayStaging.CleanUpLeftovers();
            var catalog = new ProviderCatalog();

            // P7 Phase A (docs/PLAN-CLOUD-PROVIDERS.md): a session per provider *type*, not just
            // the one the settings picker names — Proton's CLI has no multi-account concept of its
            // own, so at most one session per provider exists, but both can be active together.
            // Both constructors are cheap and side-effect-free even when unconfigured (an empty
            // CliPath/OneDriveClientId) — real failures surface lazily, on the first actual
            // operation, never here, so building both unconditionally is safe.
            var contexts = catalog.Available
                .Select(descriptor => BuildAccountContext(catalog.Create(descriptor.Id, settings), settings))
                .ToList();

            // Which session the browser opens on: the persisted preference if that provider's
            // session exists (it always will, today — every provider is built above), else
            // whichever one is first, same degrade-gracefully spirit as ProviderCatalog's own
            // ResolveOrDefault.
            var preferredId = settings.Load().ActiveProviderOrDefault();
            var primary = contexts.FirstOrDefault(context => context.Provider.Id == preferredId) ?? contexts[0];
            var others = contexts.Where(context => !ReferenceEquals(context, primary)).ToList();

            var syncPanelViewModel = new SyncPanelViewModel(primary.StateStore, primary.Executor, new SyncCrashRecovery(primary.StateStore), primary.Scheduler, primary.DisplayName)
            {
                GetRemoteFolderChildren = primary.Provider.Operations.ListFolderAsync,
            };
            foreach (var other in others)
            {
                syncPanelViewModel.AddAccount(other.StateStore, other.Executor, new SyncCrashRecovery(other.StateStore), other.Scheduler, other.DisplayName);
            }

            // One relay for both the one-time "Copy to another drive" and the drive-to-drive pairs, so
            // they share one staging folder and its free-space check (docs/archive/PLAN-CLOUD-TRANSFER.md).
            var cloudFileRelay = new CloudFileRelay(relayStaging);

            var mainWindowViewModel = new MainWindowViewModel(
                primary.Provider, primary.CacheService, settings, syncPanelViewModel, releaseFeed: new CliReleaseFeed(),
                metricsStore: primary.MetricsStore,
                usageStore: primary.UsageStore,
                statsScanner: new FolderStatsScanner(primary.Provider),
                providerCatalog: catalog,
                previewLoader: new TextFilePreviewService(primary.Provider.Operations),
                imagePreviewLoader: new ImageFilePreviewService(primary.Provider.Operations),
                pdfPreviewLoader: new PdfFilePreviewService(primary.Provider.Operations),
                driveCopier: new DriveCopier(cloudFileRelay));

            // The console shows every active account's activity regardless of which is browsed —
            // background sync on an account you're not currently looking at is still something
            // you'd want to see happening. The browser itself can now switch to any of them live,
            // no restart (P7 Phase B, docs/PLAN-CLOUD-PROVIDERS.md) — AddBrowsableAccount registers
            // the same per-account toolchain built for the primary above.
            foreach (var other in others)
            {
                mainWindowViewModel.ObserveAdditionalProviderActivity(other.DisplayName, other.Provider);
                mainWindowViewModel.AddBrowsableAccount(
                    other.Provider, other.CacheService,
                    metricsStore: other.MetricsStore,
                    usageStore: other.UsageStore,
                    statsScanner: new FolderStatsScanner(other.Provider),
                    previewLoader: new TextFilePreviewService(other.Provider.Operations),
                    imagePreviewLoader: new ImageFilePreviewService(other.Provider.Operations),
                    pdfPreviewLoader: new PdfFilePreviewService(other.Provider.Operations));
            }

            // Drive-to-drive pairs (T3c): one store and one scheduler for every account, since a pair
            // spans two. Each run reaches its accounts through the sessions built above, and only
            // while settings say both are signed in.
            var relayStore = new RelayStateStore(Path.Combine(settings.BaseFolder, "cache.db"));
            var relayScheduler = new RelayPairScheduler(
                relayStore,
                new RelayPairRunner(relayStore, cloudFileRelay),
                id => contexts.FirstOrDefault(context => context.Provider.Id == id)?.Provider,
                id => settings.Load().IsProviderAuthenticated(id));
            var relayPairs = new RelayPairsViewModel(
                relayStore,
                relayScheduler,
                id => contexts.FirstOrDefault(context => context.Provider.Id == id)?.DisplayName ?? id.ToString(),
                mainWindowViewModel.Console.Append);
            syncPanelViewModel.RelayPairs = relayPairs;
            _ = relayPairs.RefreshAsync();
            relayScheduler.Start();

            desktop.MainWindow = new MainWindow
            {
                DataContext = mainWindowViewModel
            };

            // Fire and forget on purpose: the window must not wait on a network round-trip to
            // appear, and a failed check only ever writes text into the settings view.
            _ = mainWindowViewModel.CheckForCliUpdateInBackgroundAsync();

            // Stop every account's loop before the process exits, so a cycle isn't killed
            // mid-transfer when it could just as easily finish — and so the next start has nothing
            // to recover. Bounded on purpose, per scheduler: this blocks the UI thread, acceptable
            // while the window is closing but not indefinitely — ten seconds each is enough for a
            // loop to observe cancellation and for its executor to kill an in-flight CLI process;
            // past that, exiting anyway is safe because SyncCrashRecovery reclaims interrupted
            // queue rows on the next startup.
            desktop.ShutdownRequested += (_, _) =>
            {
                // All of them at once, and ten seconds for the set rather than ten seconds each:
                // a session exists per provider *type* whether or not it is signed in, so the
                // serial version spent up to fifty seconds — five accounts, four of them with
                // nothing to stop — with the UI thread blocked and the window still on screen.
                //
                // Task.Run so the wait happens on a pool thread: SyncScheduler.StopAsync is careful
                // not to capture this context, and this is the second half of that — nothing in the
                // stop path should need the very thread the line below is blocking.
                var stopping = Task.Run(() => Task.WhenAll(contexts.Select(context => context.Scheduler.StopAsync()).Append(relayScheduler.StopAsync())));
                if (!stopping.Wait(TimeSpan.FromSeconds(10)))
                {
                    var stillRunning = contexts.Where(context => context.Scheduler.IsRunning).Select(context => context.DisplayName);
                    CrashLog.Write($"Sync schedulers did not stop within 10s of shutdown ({string.Join(", ", stillRunning)}); exiting anyway.");
                }
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    public static void ApplyTheme(string theme)
    {
        if (Current is null) return;
        Current.RequestedThemeVariant = theme?.ToLowerInvariant() switch
        {
            "light" => Avalonia.Styling.ThemeVariant.Light,
            "dark" => Avalonia.Styling.ThemeVariant.Dark,
            _ => Avalonia.Styling.ThemeVariant.Default
        };
    }

    private static AccountSyncContext BuildAccountContext(ICloudDriveProvider provider, AppSettingsService settings)
    {
        // Lowercased provider id + ":default" — for Proton this is exactly "proton:default",
        // matching what migration 6 backfilled every pre-existing row to (P4), so existing Proton
        // installs see no change. ":default" rather than a real per-account identity either way —
        // P7's own scope limit (at most one account per provider type) means it doesn't need to be
        // yet; a real per-account key is P7's *general* form, not attempted here.
        var accountKey = $"{provider.Id.ToString().ToLowerInvariant()}:default";
        var dbPath = Path.Combine(settings.BaseFolder, "cache.db");
        var cacheService = new DriveCacheService(dbPath, accountKey);
        // Same underlying cache.db as cacheService above; SyncStateStore/FolderMetricsStore apply
        // the same shared DriveDatabaseMigrations, so each can be constructed independently — and,
        // per P7, once per active provider rather than once for the whole app.
        var syncStateStore = new SyncStateStore(dbPath, accountKey);
        var metricsStore = new FolderMetricsStore(dbPath, accountKey);
        var usageStore = new StorageUsageStore(dbPath, accountKey);

        // One suppressor per context, shared only by that context's own executor/scheduler pair
        // (which registers its own writes and deletions) and that pair's own watchers (which
        // consult it). Two instances *within one account* would defeat it (docs/archive/PLAN-LOCAL-SYNC.md
        // §9) — one per account is correct, not a violation of that rule.
        var echoSuppressor = new SyncEchoSuppressor();
        // Which hasher/algorithm-tag pair matches this provider's own Capabilities.RemoteHash —
        // SyncExecutor's own default (Sha1ContentHasher) is only correct for Proton
        // (docs/PLAN-CLOUD-PROVIDERS.md P3/P6/P10, and SyncExecutor's own doc comment on `hasher`).
        // ContentHashers holds the switch that keeps Google Drive's Sha256 from falling through to
        // SHA-1 (R2); a provider reporting no hash keeps the old Sha1 default.
        var hasher = ContentHashers.For(provider.Capabilities.RemoteHash) ?? new Sha1ContentHasher();
        // Delta-based scanning only for a provider whose backend actually supports it (P8) — Proton
        // has none, and stays on the full-walk RemoteScanner it always used.
        var deltaScanner = provider.Capabilities.SupportsDelta && provider.DeltaSource is not null
            ? new DeltaRemoteScanner(provider, syncStateStore)
            : null;
        var syncExecutor = new SyncExecutor(
            provider.Operations, syncStateStore, new LocalScanner(), new RemoteScanner(provider),
            echoSuppressor: echoSuppressor, hasher: hasher, remoteHashAlgorithm: provider.Capabilities.RemoteHash,
            deltaScanner: deltaScanner);
        var syncScheduler = new SyncScheduler(
            syncStateStore, syncExecutor, echoSuppressor,
            // The bool that actually matters is this provider's own — mirrors
            // MainWindowViewModel's own IsAuthenticated field selection.
            isAuthenticated: () => settings.Load().IsProviderAuthenticated(provider.Id));

        return new AccountSyncContext(provider, accountKey, provider.DisplayName, cacheService, syncStateStore, metricsStore, usageStore, syncExecutor, syncScheduler);
    }
}
