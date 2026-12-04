# MyPersonalDrive — Technical Reference

> Reference document describing the current state of the application (branch
> `main`, commit `e7ade68`).
> Meant to give full context to any future chat/session without having to re-read all the code.
>
> **The window.** The Views passages (§3 `Views/`, §7.5, the shell and Explorer diagrams) and the
> passages that name a view of the old window were refreshed for the Workspace shell of
> [PLAN-UX-ROUND-6.md](archive/PLAN-UX-ROUND-6.md) as built on branch `ux/option-b` at `44bf180`. The rest of
> this document still describes `e7ade68`.

---

## 1. What this is

An **Avalonia UI 12** (.NET 10) desktop application that acts as a graphical front-end for the
**official Proton Drive CLI** (`proton-drive`). The app **does not talk to Proton's API directly**:
everything is done by launching CLI processes, parsing their stdout, and rendering the result.

Current functional state: browse `/my-files`, upload, download, rename, copy, create folder,
move to trash, and a live console showing CLI output. There's a local SQLite cache used to
paint the UI instantly while the CLI responds.

The listing can be shown as a **list, an icons grid or a gallery** of large tiles (the choice is
persisted in `settings.json`), with per-type icons from `FileKindClassifier`. On OneDrive and Google
Drive, image tiles in the gallery show the provider's own thumbnail (`IThumbnailSource`,
`ThumbnailLoader`, memory-only cache; [PLAN-THUMBNAILS.md](archive/PLAN-THUMBNAILS.md)); Proton keeps the
glyph. The inspector (right
column of the Explorer) shows **per-directory metrics**: counts, total size and a type histogram computed for free from the
listing already on screen, plus an opt-in **recursive scan** (`FolderStatsScanner`, progress and
cancel) whose result is persisted in the `FolderMetrics` table and then annotated onto folder rows.
A recursive scan costs ~3.5 s per subfolder, so it is never automatic. See
[PLAN-BROWSER-VIEWS.md](archive/PLAN-BROWSER-VIEWS.md).

Synchronization with a local directory is **present** as of commit `87e91d6`: sync pairs
(download-only, upload-only, or two-way) that run on their own, with the on/off choice persisted
across restarts. Several providers may share one local folder, in either direction, provided no
pair sharing it is two-way and no two download pairs sharing it mirror deletes — a shared pair is
marked `SyncPair.SharesLocalFolder`, which is what makes it keep a baseline despite being one-way
and refuse to overwrite a file it did not write (PLAN-LOCAL-SYNC.md §5.2/§12).
See [PLAN-LOCAL-SYNC.md](archive/PLAN-LOCAL-SYNC.md) for the design.

That state is **visible per file and per folder**, on both panes: every row carries a badge saying
whether it is up to date, changed since the last sync, queued, syncing, failed, in conflict,
excluded, paused — or unknown, which is drawn as its own thing and never as success. A local row
aggregates across every provider mapping its folder, and the Properties dialog lists each signed-in
provider separately, including the ones not syncing the item at all. Nothing about it costs a
provider call or a scan: `Services/Sync/SyncStatusIndex` answers from the `SyncState` baseline, the
`SyncQueue` rows and the listing already on screen, and `SyncStatusService` caches one index per
pair, dropping it whenever a cycle finishes or a pair changes. See
[PLAN-SYNC-VISIBILITY.md](archive/PLAN-SYNC-VISIBILITY.md).

The window has a **second shape**: it collapses to a single always-on-top row carrying the active
provider, the connection state, anything transferring and a failure dot — an alternative to
minimising, for leaving the app visible while it syncs. Deliberately not a tray icon. Everything
below the strip binds its visibility to `MainWindowViewModel.IsCompactMode`, while the window's own
size, minimum, topmost and placement are `MainWindow.ApplyCompactMode`'s, since none of them have a
view-model equivalent. See [PLAN-COMPACT-VIEW.md](archive/PLAN-COMPACT-VIEW.md).

Proton is currently the only supported provider, but the app no longer talks to
`ProtonDriveService` directly anywhere outside `Services/Providers/Proton/` — every consumer goes
through `ICloudDriveProvider` (§4, §5). See [PLAN-CLOUD-PROVIDERS.md](PLAN-CLOUD-PROVIDERS.md) for
the seam and the plan to add Microsoft OneDrive as a second provider.

---

## 2. Stack and dependencies

| Component | Version / detail |
|---|---|
| TargetFramework | `net10.0` |
| UI | Avalonia.Desktop / Themes.Fluent / Fonts.Inter `12.0.4` |
| Persistence | `Microsoft.Data.Sqlite` `10.0.10` |
| Linux natives | `SkiaSharp.NativeAssets.Linux.NoDependencies` `3.119.4` |
| PDF rendering | `PDFtoImage` `5.2.1` (PDFium) — rasterizes pages for the viewer |
| PDF merging | `PdfPig` `0.1.16` — pure managed, no transitive dependencies; also builds the image pages |
| Build | `PublishAot=true`, `TrimMode=partial`, `IsAotCompatible=true` |
| Bindings | `AvaloniaUseCompiledBindingsByDefault=true` |

Consequences of **Native AOT** (important for any future change):

- **No unannotated reflection.** Settings JSON serialization uses **source-generated**
  `System.Text.Json` via [`AppJsonContext`](../src/MyPersonalDrive/Services/AppJsonContext.cs).
  Any new type that gets serialized **must** be added with `[JsonSerializable(typeof(X))]`.
  Parsing of the CLI output uses `JsonDocument` (not reflection-based), so that's safe.
- XAML bindings are compiled (`x:DataType` is mandatory on every `DataTemplate`).
- Native libs (`libSkiaSharp.so`, `libHarfBuzzSharp.so`, `libe_sqlite3.so`) are packaged
  manually in the publish script.

---

## 3. Repository layout

```
src/MyPersonalDrive/
  Program.cs                       # Avalonia entrypoint (STAThread)
  App.axaml(.cs)                   # composition root: wires everything by hand
  Models/
    DriveItem.cs                   # immutable record of a drive node
    NodeFingerprint.cs             # per-node snapshot; HashAlgorithm tags which algorithm produced ContentHash
    RemoteHashAlgorithm.cs         # None|Sha1|Sha256|QuickXor
    UploadConflictStrategy.cs      # enum None|KeepBoth|Replace|Skip
  Services/
    Localization/                  # the interface's string table (see §7.6)
      Language.cs / LanguageCatalog.cs   # the languages this build ships; degrade-to-English
      StringKeys.cs                # every key, as a constant; a test pins it against en.json
      Localizer.cs                 # the singleton: T/F/Plural, Culture, SetLanguage
      LocalizedStrings.cs          # the façade the markup binds through; replaced, never mutated
      LocalizedText.cs             # a key plus its arguments, rendered on read
      ILocalizedError.cs           # an exception's English Message plus its translated Detail
      Locales/en.json, es.json, it.json  # embedded resources, globbed
    Providers/
      ICloudDriveProvider.cs       # the facade every consumer talks to (see §5); exposes Paths
      IDriveOperations.cs / IDriveAuthenticator.cs / IRemoteViewInvalidator.cs / IProviderDiagnostics.cs
                                    # IDriveOperations also has UploadBatchAsync/DownloadBatchAsync, one
                                    # FileTransferResult per file (DriveBatch.PerFileAsync by default;
                                    # Proton: one `--json` CLI call). PLAN-CLOUD-TRANSFER.md §2.3
      ContentHashers.cs            # RemoteHashAlgorithm -> IContentHasher, the one mapping
      IProviderPathSyntax.cs       # Combine / IsRemoteNameMappableLocally / Comparison
      IContentHasher.cs / Sha1ContentHasher.cs
      ProviderCapabilities.cs / ProviderId.cs
      ProviderActivity.cs          # provider-neutral activity feed (Started/Output/Finished)
      DriveException.cs / DriveErrorKind.cs
      Proton/
        ProtonPathSyntax.cs        # delegates to ProtonDriveService.CombinePath/HasUnmappableName
        ProtonDriveProvider.cs     # adapts ProtonDriveService to ICloudDriveProvider; maps its
                                    # three Cli*EventArgs events onto one ProviderActivity feed
        ProtonDriveService.cs      # translates domain operations -> CLI args + parsing
        ProtonDriveCliLocator.cs / IProtonDriveCliLocator.cs
        ProtonDriveCliExecutor.cs / IProtonDriveCliExecutor.cs
        CliCommandEventArgs.cs     # Started / Output / Finished — Proton-internal, CLI-shaped
        CliErrorClassifier.cs, CliReleaseFeed.cs, CliUpdateInstaller.cs, CliPlatformKey.cs, CliVersionComparer.cs
    Transfer/                      # drive-to-drive relay, PLAN-CLOUD-TRANSFER.md T1 (no UI yet)
      CloudFileRelay.cs            # download -> verify hash -> stamp mtime -> upload -> confirm, in batches;
                                   # RelayJob runs many folders side by side under shared limits (T2b)
      RelayStaging.cs              # <app folder>/relay-staging; free-space check; startup cleanup
      DriveCopier.cs               # "Copy to another drive": folders top-down, files via one RelayJob (T2)
      RelayReconciler.cs           # drive-to-drive pair decisions, each side vs its own baseline (T3a, pure)
      RelayStateStore.cs           # RelayPairs / RelayState tables in cache.db (migration 11)
      RelayPairRunner.cs           # one run of a pair: scan both, reconcile, execute, record (T3b)
      RelayPairScheduler.cs        # due pairs every 30 min while both accounts are signed in (T3b)
  ViewModels/Sync/RelayPairsViewModel.cs  # the Sync page's "Drive to drive" section (T3c)
  ViewModels/RelayMessages.cs     # how the UI words a file a drive-to-drive copy did not copy
    DriveCacheService.cs           # SQLite cache of listings
    AppSettings.cs / AppSettingsService.cs / AppJsonContext.cs
    LocalFileSystemService.cs      # local pane's only filesystem access (read-only browsing)
  ViewModels/
    ObservableObject.cs            # minimal INotifyPropertyChanged
    AsyncCommand.cs                # async ICommand with re-entrancy guard
    MainWindowViewModel.cs         # ~950 lines, the brain of the app
    DriveNodeViewModel.cs          # one row of the listing
    BreadcrumbSegmentViewModel.cs
    Local/
      LocalExplorerViewModel.cs    # local pane's state (current path, listing, hidden-files toggle)
      LocalNodeViewModel.cs        # one row of the local listing — navigation only, no file ops yet
  Views/
    MainWindow.axaml(.cs)          # the window: CompactStrip, or the Workspace shell (§7.5)
    ExplorerView, SettingsView, SyncPanelView   # the three pages of the main column
    CloudPane, LocalPane, CloudListings, KindFilterBar, AlertStrip, BreadcrumbBar,
      CompactStrip, FilePreviewPanel, FolderMetricsPanel, TransferQueuePanel   # parts of those pages
    Shell/                         # Sidebar, ExplorerTopBar, BottomDrawer, StatusBar
    Explorer/                      # Inspector, ListingHeader, ListingColumns, ListingColumnPlan
    Templates/                     # the row and tile DataTemplates (CloudListRow, LocalListRow, ...)
    Styles/                        # Controls.axaml (shared control classes), ExplorerStyles.axaml
    Dialogs/                       # one class per dialog, plus OperationsWindow
    Debug/                         # StyleGallery, IconGallery: debug-only galleries, not part of the window
  ViewModels/Shell/                # SidebarViewModel, LocationItemViewModel
scripts/publish-linux.sh           # AOT publish + tarball
scripts/install-linux.sh           # installs to ~/.local/share/MyPersonalDrive + .desktop
deploy/linux, dist/, artifacts/    # packaging outputs (not versioned)
```

There is no test project. There is no DI container: the object graph is wired by hand.

---

## 4. Composition root

[`App.axaml.cs`](../src/MyPersonalDrive/App.axaml.cs) — all the wiring in a single method. Since
the provider seam (docs/PLAN-CLOUD-PROVIDERS.md P1–P5), everything below the composition root
depends on `ICloudDriveProvider`/`IDriveOperations`, never on `ProtonDriveService` directly. Since
P7 Phase A, it builds **one `AccountSyncContext` per provider `ProviderCatalog.Available` lists**
(`Services/AccountSyncContext.cs` — `Provider`, `AccountKey`, `DisplayName`,
`CacheService`/`StateStore`/`MetricsStore`, `Executor`, `Scheduler`), not one provider for the
whole app:

```
ProviderCatalog.Available ──► BuildAccountContext(provider) per entry ──► [AccountSyncContext, AccountSyncContext, …]
                                                                                    │
                             pick "primary" = AppSettings.ActiveProviderOrDefault() │
                                    ├─► MainWindowViewModel (browses only the primary)
                                    ├─► SyncPanelViewModel(primary) + .AddAccount(other) per remaining context
                                    └─► MainWindowViewModel.ObserveAdditionalProviderActivity(other) per remaining context
```

`ProviderCatalog` (`Services/Providers/ProviderCatalog.cs`) is the one place that knows how to
build either provider's construction chain (Proton: `ProtonDriveCliLocator` →
`ProtonDriveCliExecutor` → `ProtonDriveService` → `ProtonDriveProvider`; OneDrive:
`OneDriveTokenStore` → `GraphAuthenticator` → `GraphHttpClient` → `OneDriveProvider`); both
constructors are cheap and side-effect-free even when unconfigured (an empty
`CliPath`/`OneDriveClientId` — real failures surface lazily, on the first actual operation), which
is what makes building a context for every available provider unconditionally safe. `Available`
also feeds `MainWindowViewModel.AvailableProviders` for the settings view's provider picker.
`SyncExecutor`, `RemoteScanner`, `FolderStatsScanner` and `SyncPanelViewModel`'s
`GetRemoteFolderChildren` delegate are all built from `provider`/`provider.Operations`, never from
a provider-specific type — adding OneDrive meant a case in `ProviderCatalog.Create`, not a change
to any of those consumers. Each context picks its own `SyncExecutor` content hasher from
`provider.Capabilities.RemoteHash` (`Sha1ContentHasher` vs `QuickXorHasher`) rather than hardcoding
Proton's, and computes its own `accountKey` as `{provider.Id}:default` lowercased (`"proton:
default"`/`"onedrive:default"`) — without this, every store's own `"proton:default"` constructor
default would apply regardless of which provider is active, letting one account's cache/sync-pair
rows collide with another's under the same sentinel.

**P7 Phase A** (docs/PLAN-CLOUD-PROVIDERS.md): Proton and OneDrive can both be configured and
syncing *at once*, not just one "active" provider — narrowed from a general multi-account design
because Proton's CLI has no multi-account concept of its own, so at most one session per provider
*type* exists. Only the *browsing* UI still shows one account (the "primary" — the persisted
`ActiveProvider` preference); sync and the console activity feed run for every built context
regardless. `SyncPanelViewModel.AddAccount` merges a second account's pairs into one `Pairs` list
(labeled per row once there's more than one account) with its own independent
`AccountSyncToggleViewModel`, and `MainWindowViewModel.ObserveAdditionalProviderActivity` tags
console lines by account. A real gap P7 Phase A's own live testing found and fixed: `AppSettings`
(`CliPath`/`IsAuthenticated` vs `OneDriveClientId`/`IsOneDriveAuthenticated`) are still flat rather
than a shared provider-keyed structure (deliberately — see §5.4's "Settings surface" note); a
provider-picker switch still confirms and restarts for changing what's *browsed*
(browsing-account-switch-without-restart is Phase B, not built yet), and does not warn about
affected sync pairs; `":default"` is still a fixed per-provider suffix, not a real per-account
identity — true same-provider multi-account (P7's general form) stays out of scope, needing Proton
CLI config-directory isolation.

Nothing is a container singleton; they're single instances created by hand.

---

## 5. The providers

Two backends exist behind `ICloudDriveProvider` (§4): Proton (a CLI process) and, since P6,
OneDrive (Microsoft Graph over HTTP). Everything in §5.1–§5.3 lives under
`Services/Providers/Proton/` and is reached only through `ICloudDriveProvider` — nothing outside
that folder should name these types directly except the composition root and the doc-flagged P3
follow-ups in `RemoteScanner`/`MainWindowViewModel` (path-syntax calls not yet behind an
interface). §5.4 covers OneDrive, under `Services/Providers/OneDrive/`, on the same rule.

### 5.1 `ProtonDriveCliLocator`

Resolution order ([`ProtonDriveCliLocator.cs:31`](../src/MyPersonalDrive/Services/Providers/Proton/ProtonDriveCliLocator.cs)):

1. `settings.CliPath` if the file exists.
2. Sweep of `$PATH` looking for `proton-drive` (on Windows, cross-referenced with `PATHEXT`).
3. If not found: `FileNotFoundException`.

Relevant detail: **it re-reads `settings.Load()` on every `Locate()`** — i.e., the settings JSON
is read from disk on every command. Inefficient, but it makes changing the path in the UI take
effect immediately.

### 5.2 `ProtonDriveCliExecutor`

[`ProtonDriveCliExecutor.cs`](../src/MyPersonalDrive/Services/Providers/Proton/ProtonDriveCliExecutor.cs) —
`ExecuteAsync(arguments, ct)`:

- `ProcessStartInfo` with `UseShellExecute=false`, `CreateNoWindow=true`, stdout+stderr redirected.
- Reads stdout and stderr **line by line in parallel**, accumulating into a `StringBuilder`
  (with `lock`) and emitting `CommandOutput` per line → this feeds the live console.
- `cancellationToken.Register` → `process.Kill(entireProcessTree: true)`.
- Events: `CommandStarted(commandText)` → N×`CommandOutput(text, isError)` → `CommandFinished(commandText, exitCode)`.
- **Exit code ≠ 0 ⇒ throws `InvalidOperationException`** with the stderr text (or stdout if
  stderr is empty). This is the error contract for the whole app: almost every `catch` block
  above specifically catches `InvalidOperationException`.
- Concurrency is controlled here, not by callers: `list`, `info` and `download` run N-wide, and
  `upload` and `create-folder` run in shared slots too, each process with its own `XDG_CACHE_HOME`; every other
  command runs alone. Each slot discards its own cache when a mutation made it stale
  (PLAN-LOCAL-SYNC.md Appendix A #16, #20).

Known limitations of this layer:

- No timeout.
- `ReadStreamAsync` checks the token between lines, but `ReadLineAsync()` itself is not
  cancelable (it unblocks because the process gets killed).

### 5.3 `ProtonDriveService`

[`ProtonDriveService.cs`](../src/MyPersonalDrive/Services/Providers/Proton/ProtonDriveService.cs) — maps each
operation to a command line. **This is the catalog of what's currently known about the CLI:**

| Method | Command emitted |
|---|---|
| `LoadFolderAsync` / `GetChildrenAsync` | `filesystem list --json "<path>"` |
| `AuthenticateAsync` | `auth login` |
| `LogoutAsync` | `auth logout` |
| `DownloadFileAsync` | `filesystem download "<path>" "<localFolder>"` |
| `TrashItemAsync` | `filesystem trash "<path>"` |
| `RenameItemAsync` | `filesystem rename "<path>" "<newName>"` |
| `CreateFolderAsync` | `filesystem create-folder "<parent>" "<name>"` |
| `CopyItemAsync` | `filesystem copy [-n "<newName>"] "<src>" "<targetParent>"` |
| `MoveItemsAsync` | `filesystem move "<src1>" "<src2>"… "<targetParent>"` |
| `UploadFilesAsync` | `filesystem upload [-f rename\|replace\|skip] [-d rename\|replace\|skip] "<f1>" "<f2>"… "<parent>"` |
| `GetCliVersionAsync` | `--version` |

`--version` is the one command here that is not a subcommand. Captured from `cli-drive@0.8.0`:

```
Proton Drive CLI cli-drive@0.8.0+06e8c605
Proton Drive SDK js@0.21.0+06e8c605
```

**Regression found live (2026-08-28):** `cli-drive` 0.8.0 replaced the single `-c keep-both|replace|skip`
flag `filesystem upload` used to take with two separate ones (`-f`/`--file-conflict-strategy` and
`-d`/`--folder-conflict-strategy`), and renamed `keep-both` to `rename`. The old `-c` is simply
unrecognized now, which silently broke every upload that specified a strategy — including this
app's own default `Replace`-strategy retry for a plain changed-file upload
(`SyncExecutor.UploadFileAsync`), not just conflict resolution. A sync pair with any file edited on
both sides would upload the initial version fine, then fail every subsequent update forever, always
landing back in "Conflict"/"Failed" no matter how many times the user retried or resolved it by
hand — because the retry and the resolution both route through the same broken upload call. Fixed
in `ProtonDriveService.UploadFilesAsync` to send both new flags with the same resolved value.

The service returns the first line verbatim and parses nothing — the app only displays it, and
splitting `cli-drive@0.6.0+f8e16aac` into fields would assume a format the CLI hasn't promised.
The second line is the bundled SDK, not the CLI, so it is dropped. `--help` on that build lists
**no `update`/`self-update` subcommand**, so checking for a newer release needs an external source —
Proton's published release manifest. See §10.

Forwards all three executor events upward.

**Listing parsing** — `ParseListing` tries JSON first and falls back to text:

1. `TryParseJsonListing`: accepts a root array, or an object with `items` / `entries` / `children`.
   For each entry it uses alias-tolerant readers:
   - name: `name` | `title` | `label`
   - type: `type` | `kind` | `entryType`; it's a folder if it contains `folder`/`directory`/`dir`
   - size: `size` | `bytes`
   - date: `modifiedAt` | `updatedAt` | `lastModified` (**stored as a raw string, not parsed
     into a DateTime**)
   - owner: `owner` | `user` | `createdBy`
   - shared: `isShared` | `shared` | `linkShared`
   All of these also accept the nested form `{ "value": … }`.
   If the result has 0 items, it **returns false** and falls back to the text parser (this means
   "empty folder" and "couldn't parse" get conflated).
2. `ParseTextListing`: heuristic over plain text — `isFolder` = the line contains `🗂`, and the
   name is whatever comes after the **last space**. Fragile with names that contain spaces.

**Paths**: `CombinePath(parent, name)` — string join with `/`, normalizing the root.
`Quote(v)` = double quotes with `"` escaped. Arguments are concatenated as a string, not as an
array; quoting is the only defense (`LoadFolderAsync` even interpolates the quotes by hand
instead of using `Quote`).

### 5.4 The OneDrive provider (Microsoft Graph)

No CLI to shell out to — this provider talks HTTP directly. docs/PLAN-CLOUD-PROVIDERS.md §4 has
the full request-by-request design; this is the as-built shape.

| Piece | Role |
|---|---|
| [`GraphAuthenticator`](../src/MyPersonalDrive/Services/Providers/OneDrive/GraphAuthenticator.cs) | `IDriveAuthenticator`. Authorization-code + PKCE via a loopback `HttpListener` (no MSAL, no device-code fallback — a documented gap); exchanges/refreshes tokens against `login.microsoftonline.com`; `GetValidAccessTokenAsync`/`ForceRefreshAsync` are what `GraphHttpClient` calls before/after a 401 |
| [`OneDriveTokenStore`](../src/MyPersonalDrive/Services/Providers/OneDrive/OneDriveTokenStore.cs) | Persists the refresh/access token pair to `onedrive-token.json` under `AppSettingsService.BaseFolder`, chmod 600 — at-rest plaintext, an accepted risk (R3) matching where Proton's own CLI keeps its session |
| [`GraphHttpClient`](../src/MyPersonalDrive/Services/Providers/OneDrive/GraphHttpClient.cs) | Attaches the bearer token, retries once on 401 after forcing a refresh, honors `Retry-After` on 429/503, raises `Activity` events per request so the console shows Graph calls the same way it shows a Proton CLI command |
| [`GraphErrorClassifier`](../src/MyPersonalDrive/Services/Providers/OneDrive/GraphErrorClassifier.cs) | Reads the structured `{"error":{"code":…}}` body → `DriveErrorKind`, instead of substring-matching like Proton's classifier has to |
| [`OneDriveOperations`](../src/MyPersonalDrive/Services/Providers/OneDrive/OneDriveOperations.cs) | `IDriveOperations`. Paginated listing (follows `@odata.nextLink` to exhaustion), small vs. chunked upload (4 MiB single-shot ceiling, 320 KiB-multiple chunks; both keep the local modified time through `fileSystemInfo`, a small file by a follow-up `PATCH`), asynchronous copy (`202` + polled monitor URL), one `GET` per distinct move/copy target parent (cached per instance — `SupportsBatchMove = false`) |
| [`OneDrivePathSyntax`](../src/MyPersonalDrive/Services/Providers/OneDrive/OneDrivePathSyntax.cs) | `Comparison = OrdinalIgnoreCase` (OneDrive is case-insensitive, unlike Proton/Linux); `IsLocalNameMappableRemotely` (§4.6/O6 reserved-name rule — new `IProviderPathSyntax` member this phase added, Proton implements it as always-true) |
| [`QuickXorHasher`](../src/MyPersonalDrive/Services/Providers/OneDrive/QuickXorHasher.cs) | `IContentHasher` for `RemoteHashAlgorithm.QuickXor`. Live-verified (Appendix A #3) — its first version was wrong (a 192-bit accumulator storage detail leaking into what must be a genuinely circular 160-bit width), caught by comparing against Graph's own reported hash; fixed and confirmed matching on two separate uploads |

**Hash tagging**: `OneDriveOperations.ToDriveItem` only ever reads `file.hashes.quickXorHash` —
deliberately never falling back to `sha1Hash`/`sha256Hash` when a drive doesn't return it, because
this provider's `Capabilities.RemoteHash` is the fixed value `QuickXor`; tagging a sha1-only item's
hash as QuickXor would silently mislabel it, exactly the "hash-algorithm mismatch is silent and
destructive" failure P3's `IsAlgorithmMismatch` guard exists to prevent. A file with no
quickXorHash just gets no content hash, a safe degrade (RemoteScanner already treats a null hash
as "unknown algorithm, don't compare").

**Auth flow, mechanically**: `AuthenticateAsync` reserves a loopback port (a throwaway
`TcpListener` on port 0, then handed to `HttpListener` by exact port number — `HttpListener` has
no "any free port" mode of its own), builds the `login.microsoftonline.com` authorize URL against
the registered port-less `http://localhost` redirect URI, launches the system browser
(`Process.Start(UseShellExecute: true)`) and also emits the URL through `Activity` so it's visible
in the console even if no browser could be launched, then blocks on the loopback listener for the
redirect carrying the authorization code. `AppSettings.OneDriveClientId` (entered in Settings, not
embedded in the binary) is the public-client application id; `Files.ReadWrite.All offline_access
User.Read` is the fixed scope set. **Azure setup note (Appendix A #1):** the app registration needs
its "Mobile and desktop applications" platform added explicitly (Authentication → Add a platform),
registered with the port-less `http://localhost` redirect URI — without that specific platform,
Microsoft rejects the loopback redirect with `invalid_request: redirect_uri is not valid` even
though the registration itself exists.

**Settings surface**: `AppSettings.OneDriveClientId` (string) and `IsOneDriveAuthenticated` (bool)
sit alongside Proton's `CliPath`/`IsAuthenticated` rather than a shared provider-keyed structure —
the two providers' connection cards are structurally different (CLI path + version vs. sign-in/out
+ account label), so there was nothing to share. `MainWindowViewModel.IsAuthenticated` reads/writes
whichever of the two backs the active provider, decided once at construction
(`_provider.Id == ProviderId.OneDrive`) — switching providers requires a restart (§2.7 in the
plan), so this never changes mid-session.

**Verification status**: sign-in, `ListFolderAsync`, small-file upload, and `QuickXorHasher` are
live-verified against a real account (docs/PLAN-CLOUD-PROVIDERS.md Appendix A). Pagination past one
page, chunked upload, async copy, rate-limiting, and the exact O6 reserved-name list remain per
Microsoft's documentation only, not yet captured live — R6 still applies to those specifically.

### 5.5 The Google Drive provider (Drive API v3)

Also no CLI — HTTP directly against `www.googleapis.com/drive/v3`. docs/PLAN-CLOUD-PROVIDERS.md §8
has the full request-by-request design; this is the as-built shape, following the OneDrive
provider's split as closely as Drive's own differences allow.

| Piece | Role |
|---|---|
| [`GoogleDriveAuthenticator`](../src/MyPersonalDrive/Services/Providers/GoogleDrive/GoogleDriveAuthenticator.cs) | `IDriveAuthenticator`. Authorization-code + PKCE via a loopback `HttpListener` at the loopback **IP** `http://127.0.0.1:{port}/` (Google's own recommendation, unlike Azure's literal `localhost` requirement); `access_type=offline` + `prompt=consent` on the authorize URL (without both, Google either never issues a refresh token or stops issuing one on re-auth); sends a `client_secret` on the token exchange/refresh (Google still issues one for a "Desktop app" OAuth client, unlike OneDrive's public client) |
| [`GoogleDriveTokenStore`](../src/MyPersonalDrive/Services/Providers/GoogleDrive/GoogleDriveTokenStore.cs) | Persists to `google-drive-token.json`, chmod 600 — same accepted-risk plaintext shape as `OneDriveTokenStore` |
| [`GoogleDriveHttpClient`](../src/MyPersonalDrive/Services/Providers/GoogleDrive/GoogleDriveHttpClient.cs) | Bearer attach, 401→refresh→retry-once, honors `Retry-After` on 429 and on a 403 whose `error.errors[0].reason` is `rateLimitExceeded`/`userRateLimitExceeded` |
| [`GoogleDriveErrorClassifier`](../src/MyPersonalDrive/Services/Providers/GoogleDrive/GoogleDriveErrorClassifier.cs) | Reads `error.errors[0].reason` (v3's structured error shape) → `DriveErrorKind`, falling back to status-code-only classification when that array is absent/malformed |
| [`GoogleDriveOperations`](../src/MyPersonalDrive/Services/Providers/GoogleDrive/GoogleDriveOperations.cs) | `IDriveOperations`. Drive has **no native path** — every operation resolves its path-string argument to an internal id first, via a per-instance path→id cache seeded with the `root` alias; paginated listing (`nextPageToken` to exhaustion); client-side conflict-strategy enforcement before every upload, since Drive never rejects a duplicate name server-side; synchronous `copy` (no monitor-URL polling, unlike Graph); `addParents`/`removeParents` move; multipart upload ≤ 5 MiB, resumable session above it |
| [`GoogleDrivePathSyntax`](../src/MyPersonalDrive/Services/Providers/GoogleDrive/GoogleDrivePathSyntax.cs) | `Comparison = Ordinal` (Drive is case-sensitive, like Proton/Linux, unlike OneDrive); `AllowsDuplicateNamesInSameParent = true` — a new `IProviderPathSyntax` member this phase added (default `false`, so Proton/OneDrive needed no change), since Drive's own File resource docs state names are *not* unique within a folder |
| [`Sha256ContentHasher`](../src/MyPersonalDrive/Services/Providers/Sha256ContentHasher.cs) | `IContentHasher` for `RemoteHashAlgorithm.Sha256` — a thin `SHA256` wrapper, lowercase hex to match Drive's `sha256Checksum` format |

**Hash tagging**: `GoogleDriveOperations.ToDriveItem` only ever reads `sha256Checksum` — same
no-fallback rule as OneDrive's `quickXorHash`-only handling, for the same reason (tagging an
`md5Checksum`-only item's hash as `Sha256` would silently mislabel it).

**Google-native files** (Docs/Sheets/Slides/…, `mimeType` starting
`application/vnd.google-apps.` other than `folder`) have no binary content or checksum at all.
`ListFolderAsync` still returns them (so a plain folder browse still shows them), but
`GoogleDriveOperations.ToDriveItem` sets the new `DriveItem.IsRemoteOnlyDocument` flag, and
`RemoteScanner` skips a flagged item during a *sync* scan (`NodeSkipReason.RemoteOnlyDocument`) the
same way it already skips an unmappable name. Proton Docs/Sheets (`mediaType` starting
`application/vnd.proton.`) carry the same flag, set by `ProtonDriveService`: the CLI lists them as
files but its `download` skips them ([PLAN-LOCAL-SYNC.md](archive/PLAN-LOCAL-SYNC.md) Appendix A #17, B11).

**Duplicate names**: `RemoteScanner`'s sibling-collision filter (originally built for OneDrive's
case-insensitivity, §2.4) now also fires whenever `Paths.AllowsDuplicateNamesInSameParent` is
true — the same exact-duplicate-name group its existing `Ordinal`-comparer grouping already
detects, reported as `NodeSkipReason.DuplicateName` instead of `CaseCollision`. Every member of a
colliding group is skipped and reported, never silently merged; the underlying check-then-act
during upload has a known, accepted TOCTOU race against a concurrent Drive client (R8/§8.6),
documented rather than solved.

**Settings surface**: `AppSettings.GoogleDriveClientId`/`GoogleDriveClientSecret` (both plaintext
strings — the "secret" isn't a real confidentiality boundary for a Desktop-app OAuth client) and
`IsGoogleDriveAuthenticated`/`GoogleDriveAccountLabel`, alongside Proton's and OneDrive's own
fields, same "no shared provider-keyed structure yet" reasoning as §5.4.

**Verification status**: unit-tested against a fake HTTP transport only. **Not yet live-verified
against a real Google account** — sign-in, a real listing, a real upload/download and
`sha256Checksum` comparison, and a real Google Doc being skipped are all still pending a follow-up
session with real credentials (docs/PLAN-CLOUD-PROVIDERS.md P10's own status entry).

---

## 6. Persistence

### 6.1 Settings

`%APPDATA%/MyPersonalDrive` (on Linux, via `SpecialFolder.ApplicationData` ⇒ `~/.config/MyPersonalDrive`).

- `settings.json` → `{ CliPath, IsAuthenticated }`. Serialized with the generated
  `JsonSerializerContext`.
- `IsAuthenticated` is a **local assumption**: it's set to `true` after a successful `auth login`
  and to `false` after `auth logout` or if any error message contains `"login first"`. It is not
  verified against the CLI on startup.

### 6.2 SQLite cache

`<BaseFolder>/cache.db`. The schema below is migration 1's; eight migrations have landed since
(see [`DriveDatabaseMigrations.cs`](../src/MyPersonalDrive/Services/DriveDatabaseMigrations.cs)
for the current, authoritative shape). Notably, migration 6
(docs/PLAN-CLOUD-PROVIDERS.md P4) added an `AccountKey` column to `DriveItems`, `FolderMetrics`
and `SyncPairs` — `"<providerId>:<accountId>"`, defaulted to `'proton:default'` — and
`DriveCacheService`/`FolderMetricsStore`/`SyncStateStore` all take the active account key in
their constructor now, scoping every query to it.

Original migration 1, for the shape/reasoning it started from:

```sql
CREATE TABLE IF NOT EXISTS DriveItems (
    Path TEXT PRIMARY KEY,
    ParentPath TEXT,
    Name TEXT,
    IsFolder INTEGER,
    Size INTEGER,
    ModifiedAt TEXT,
    Owner TEXT,
    IsShared INTEGER
);
CREATE INDEX IF NOT EXISTS idx_ParentPath ON DriveItems(ParentPath);
```

API: `GetCachedItemsAsync(parentPath)`, `SyncItemsAsync(parentPath, remoteItems)` (delete-diff +
upsert inside a transaction), `RemoveItemAsync(path)` (deletes the node **and its subtree** via
`LIKE 'path/%'`), `AddOrUpdateItemAsync(parent, item)`.

Notes:
- Opens and closes a connection per operation (no explicit pooling or long-lived connection).
- **No schema versioning or migrations.** Adding columns requires thinking through the upgrade.
- `SyncItemsAsync` calls `GetCachedItemsAsync` **outside** the transaction (opens a second connection).
- No "cached at" timestamp: the cache never expires based on time.

---

## 7. Presentation layer

### 7.1 Primitives

- `ObservableObject`: `SetProperty(ref field, value)` with `[CallerMemberName]`.
- `AsyncCommand`: `ICommand` with `async void Execute`; blocks re-entrancy with `_isExecuting`
  and re-evaluates `CanExecute` before/after. `RaiseCanExecuteChanged()` is manual.
  **Uncaught exceptions inside the `Func<Task>` crash the process** (`async void`), which is
  why every handler in the VM has its own try/catch.

### 7.2 `MainWindowViewModel`

Central state. Key pieces:

- `_rootPath = "/my-files"` — hardcoded; the app is anchored to that root.
- `_navigationHistory : Stack<string>` — "back" history (no forward).
- `_cts : CancellationTokenSource` — **a single one**; every `LoadFolderAsync` cancels the previous one.
- `RootItems : ObservableCollection<DriveNodeViewModel>` — the visible listing.
- `BreadcrumbItems` — rebuilt entirely on every navigation from the path string.
- `Selected*` block — flat strings (`SelectedName/Kind/Size/Modified/...`) that fed the old Status
  panel's detail card. No view binds them since the Workspace shell replaced that panel with the
  inspector (`Views/Explorer/Inspector.axaml`, which binds the selected node view model directly);
  they are still on the class, unused by markup (PLAN-UX-ROUND-6.md, follow-ups).
- `LocalExplorer : Local.LocalExplorerViewModel` — composed the same way `SyncPanel` is; the local
  pane's own state (current path, listing, breadcrumb, hidden-files toggle), backed by
  `LocalFileSystemService`. Read-only browsing only — no local file operations yet.
- `IsLocalExplorerPanelVisible` / `IsStatusPanelVisible` — whether the local pane and the
  **inspector** are shown, each persisted (`AppSettings.ShowLocalExplorerPanel`/`ShowStatusPanel`)
  so the choice is also next launch's default. (`IsStatusPanelVisible` keeps its name from the
  Status panel it used to switch; the inspector replaced that panel.) Both toggle from
  `Shell/ExplorerTopBar` — the local pane through `ToggleLocalExplorerPanelCommand`, the inspector
  through a two-way-bound toggle on the property (no command), which Settings also offers as a
  checkbox. The local pane's column is `*`-sized (for the splitter), so `ExplorerView.axaml.cs`
  collapses `ExplorerColumnsGrid.ColumnDefinitions[2]` directly; the inspector's column
  (`ColumnDefinitions[4]`) is in pixels and is also set from code-behind (§7.5). The window can
  close the inspector for layout alone when it is too narrow (D21); that never writes
  `ShowStatusPanel`.
- Console block (`Console : ActivityConsoleViewModel`): `_commandLogLines` (ring buffer of 200),
  `CommandLogText`, `ActiveCommand`. It drives the **bottom drawer** and the **status bar** of the
  Workspace shell: `IsCommandConsoleVisible` is whether the drawer is shown (persisted as
  `AppSettings.ShowCommandConsole`, so the default is closed; `Ctrl/Cmd+~` toggles it),
  `ActiveDrawerTab` is the tab (`DrawerTab.Transfers` or `DrawerTab.Log`),
  `CommandConsoleHeight` is the persisted body height the drawer's top-edge handle resizes, and
  `LastExitCode`/`LastDuration` feed the status bar's command segment. `ShowOnlyWarningsAndErrors`/
  `LogSearchText` re-render `CommandLogText` from `CommandLogBuffer.Lines` through `RefreshCommandLogText`
  rather than keeping a second filtered copy; `ActiveOperationCount` is a real Started/Finished-pair
  count (not the fabricated "transfer rate" Task 4's wishlist asks for — nothing in the activity feed
  reports bytes/sec, and AGENTS.md rules out inventing a shape for it). The old collapse animation
  properties (`CommandConsoleMaxHeight/Opacity/HitTestVisible/ToggleLabel/Glyph`) and the floating
  `LastLogLine` line belonged to the deleted `ActivityConsolePanel`; the members are still on the
  class and no markup binds them.
- `TransferQueue : TransferQueueViewModel` — the drag-and-drop transfer queue
  (docs/archive/INTERFACE_IMPROVEMENT_PLAN.md Task 5), sequential and cancellable, shown in the bottom
  drawer's Transfers tab (`TransferQueuePanel`) and counted on the sidebar's Transfers item. Two entry points, one per direction, are the only calls code-behind's
  drag/drop handlers make into the VM:
  - `HandleLocalFilesDroppedAsync(localPaths, targetPath)` — local pane onto cloud pane. Resolves
    the upload-conflict strategy (reusing `UploadAsync`'s own check, factored out as
    `ResolveUploadConflictStrategyAsync`) and hands off to the queue.
  - `HandleCloudItemsDroppedAsync(items, targetPath)` — cloud pane onto local pane. Checks each
    item's name against the local target via `LocalFileSystemService.Exists` (the VM's own
    `_localFileSystem` field) and, on a conflict, can only honor "Skip" beyond a plain download —
    `filesystem download` has no conflict-strategy flag the way upload's `-f`/`-d` do, so
    "Replace"/"Keep Both" both just fall through to downloading normally; there's no verified way
    to make the CLI (or this app, without an unbuilt download-to-temp-then-rename step) rename the
    incoming file instead.

  Drag-and-drop mechanics themselves (`OnLocalRowPointerPressed/Moved`, `OnCloudRowPointerPressed/
  Moved`, `OnCloudListingDragOver/Drop`, `OnLocalListingDragOver/Drop`) live entirely in
  `MainWindow.axaml.cs`, per the same "no Avalonia types in the VM" rule as everything else — the
  row Button's own click still works normally below a small pixel threshold; only a real drag
  (past it) calls `DragDrop.DoDragDropAsync`. The app's selection model is single-item, so a drag
  always carries just the row under the pointer, not a multi-selection.
- **Drop-target affordances** (Phase 4): a `.dropTarget` CSS-like class, toggled imperatively from
  the same `DragOver`/`DragLeave` handlers (not bound to any VM property — this is transient
  gesture feedback the VM has no reason to know about), highlights the pane and, when the drop
  would land inside a specific folder rather than the pane's current path, that folder's row too.
  `CloudDropOverlay`/`LocalDropOverlay` (named `Border`s, last child of each pane's overlapping
  `Grid` cell so they paint above whichever view mode is active) show a "+ Subir a X"/"↓ Descargar
  a X" badge, its target text computed by the same `ResolveCloudDropTargetPath`/
  `ResolveLocalDropTargetPath` the `Drop` handlers themselves use — so the badge can never say one
  folder while the drop actually lands in another.

**Extension points toward the View** — the VM doesn't know about Avalonia except for
`Dispatcher`; dialogs are injected as delegates the View sets in `OnDataContextChanged`:

```
RequestUploadFilesAsync      : Func<Task<IReadOnlyList<string>>>
RequestConflictStrategyAsync : Func<IReadOnlyList<string>, Task<UploadConflictStrategy>>
RequestRenameAsync           : Func<string, Task<string?>>
RequestCopyNameAsync         : Func<string, Task<string?>>
RequestCreateFolderAsync     : Func<Task<string?>>
RequestDownloadFolderAsync   : Func<Task<string?>>
RequestSaveActivityAsync     : Func<Task<string?>>
```

This is **the pattern to follow** for any new dialog (e.g. picking a local folder to sync).

**In-app viewer (text and images).** `PreviewItemAsync`/`ViewSelectedFileCommand`/
`CloseViewerCommand` open a panel (`IsViewerVisible` + `ViewerTitle/Path/Note`, `IsViewerLoading`,
plus `ViewerText`/`HasViewerText` or `ViewerImageBytes`/`HasViewerImage` depending on what's shown)
reachable from the inspector's Open button (`ViewSelectedFileCommand`; the old window's "Visor" tab is gone).
`PreviewItemAsync` routes to one of two independent flows by file kind and policy:

- Text: `Services.TextPreviewPolicy` decides which files qualify (text/code kinds, delimited
  spreadsheets, extensionless files; capped at 1 MB), and `Services.TextFilePreviewService`
  (behind `ITextFilePreviewLoader`) downloads, reads and decodes up to the policy's byte/line
  limits (UTF-8 first, Latin-1 fallback, binary sniffed by a NUL byte).
  The same service implements `ITextFileSaver`, which makes the text editable
  (`FilePreviewViewModel.EditCommand`/`SaveCommand`/`StopEditingCommand`, `EditorText`,
  `HasUnsavedChanges`). Only a file shown in full (not truncated, not binary) is editable, and only
  through a loader that also saves. `SaveAsync` re-encodes in the encoding it was read with
  (refusing a character a Latin-1 file cannot hold), lists the parent folder and refuses with
  `ChangedRemotely` when the file's hash (or size and date, without one) no longer matches what was
  opened, then uploads with `UploadConflictStrategy.Replace` from a private temp folder and lists
  again so the next save compares against its own upload. The view model asks through
  `RequestConfirmationAsync` before overwriting a remote change and before discarding unsaved edits
  (close, open another file, leave the editor). While the editor is open, `ExplorerShortcuts` hands
  it the keyboard: only Ctrl+S (save) and Escape (leave the editor) are acted on.
  `ITextFileSaver.CreateAsync` backs the New menu's "New text file" (`CreateTextFileCommand`): it
  lists the folder and refuses a name already there (ignoring case), uploads an empty file with
  `Skip`, and `FilePreviewViewModel.CreateAndEditAsync` opens the listed result in the editor
  without a download. `FilePreviewViewModel.CloseAsync` is the one way the viewer closes — its own
  button, and every way of going somewhere else (`NavigateIntoAsync`, `GoBackAsync`, a provider
  switch, the three page commands, a sidebar location); a `false` from it (unsaved edits kept)
  stops that navigation.
- Images: `Services.ImagePreviewPolicy` narrows `FileKind.Image` down to formats
  `Avalonia.Media.Imaging.Bitmap` (SkiaSharp) actually decodes — png/jpg/jpeg/gif/bmp/webp/ico,
  excluding RAW formats, .psd and .svg despite those sharing the same `FileKind` — capped at 25 MB.
  `Services.ImageFilePreviewService` (behind `IImageFilePreviewLoader`) downloads and hands back
  the raw bytes undecoded; `Views.Converters.BytesToBitmapConverter` turns them into a `Bitmap` in
  the View, since view models never touch Avalonia types (AGENTS.md).

Both loaders are optional VM dependencies with the same shape: the CLI has no "read a file"
command, so each downloads into a private temp folder and deletes it again — a preview never
leaves a copy on disk. The row's `DriveNodeViewModel.CanPreview` (true when either policy accepts
the file) drives the eye button/context-menu entry's visibility; the actual routing decision is
made again, from the same policies, in `PreviewItemAsync`.

**Combining files into a PDF.** `MergeSelectedCommand` exists on both `MainWindowViewModel` and
`ViewModels.Local.LocalExplorerViewModel`, gated on `SelectedMergeableCount >= 2`. What can take
part is `Services.PdfMergePolicy.CanMerge` — a PDF (`PdfPreviewPolicy.IsPdfName`) or an image
(`ImagePreviewPolicy.IsSupportedImageName`), so the merge accepts exactly the image formats the
viewer can already decode and no wider; a RAW file or a `.psd` is excluded for the same reason it
has no preview. Other kinds in the selection are ignored rather than refused, the way the batch
download already skips folders. A selection of images with no PDF in it is valid — the output is
a PDF either way.

The join itself is `Services.PdfMergeService` (behind `IPdfMergeService`), over PdfPig's
`PdfMerger`. Deliberately **not** PDFium: the `PDFtoImage` package the viewer uses can only
rasterize, so merging through it would replace every page with a picture of itself and discard the
text layer. PdfPig re-writes the page objects instead. The merge is CPU-bound and synchronous, so
it runs on `Task.Run` rather than on whichever thread the `AsyncCommand` was invoked from.

Images get there by conversion, not by a second mechanism: `Services.ImageToPdfPageConverter` turns
each one into a single-page PDF in a scratch folder, and those paths go into the same `PdfMerger`
call as the real PDFs. Building the output page-by-page in a `PdfDocumentBuilder` also works and
was measured to — this route was chosen because it leaves the PDF-to-PDF path, the one with the
most to lose, byte-identical to what it was before images were supported. The scratch folder is
only created when an image is actually present, and is deleted in a `finally`.

Two things the converter decides, both deliberate. **The page follows the image**: a landscape
photo gets a landscape A4 page rather than being letterboxed into a portrait one (a square image
gets portrait, so the choice stays deterministic), and within it the image is scaled to fit and
centred, never stretched. **Nothing is resampled**: a JPEG's original bytes are embedded as-is,
since PdfPig stores them directly and re-encoding would cost quality for nothing, and every other
format is transcoded to PNG — the only other thing PdfPig accepts — at full resolution. That keeps
detail but means a large photo is a large page, which is why `ImageToPdfPageConverter.MaxImageBytes`
refuses at the same 25 MB ceiling the image viewer already refuses at.

The order is not implicit. Selection in this app is a per-row `IsSelected` flag, which records
*what* was selected but not the order it was clicked — so `Views.Dialogs.PdfMergeDialog` shows the
list and lets it be reordered or trimmed, and returns a `Models.PdfMergeRequest` holding indexes
(not names — two selected files can share a name) plus the output name. It reaches both view models
through a `RequestPdfMergeAsync` delegate, the same way every other dialog does.

The two panes differ only in what surrounds the merge. Locally the sources are already on disk, so
it is dialog → merge → refresh. In the cloud pane each source is downloaded first, **each into its
own numbered subfolder** — two files selected from different folders can share a name, and one
shared temp directory would let the second download overwrite the first and silently merge a file
with itself — then merged, then uploaded back through the same `ResolveUploadConflictStrategyAsync`
path a normal upload uses. The temp workspace is deleted in a `finally`, success or failure.

One ordering constraint worth knowing: the local pane's `NavigateAsync` clears `StatusMessage` on
entry, so the merge refreshes **before** setting its status, not after — otherwise the result would
appear in the listing with nothing said about it.

### 7.3 Folder-loading flow (cache-first)

[`LoadFolderAsync`](../src/MyPersonalDrive/ViewModels/MainWindowViewModel.cs#L655):

```
LoadFolderAsync(path)
 ├─ cancels the previous CTS, creates a new one
 ├─ CurrentPath = path; UpdateBreadcrumbs(path)     ← optimistic, immediate
 ├─ cached = cache.GetCachedItemsAsync(path)
 ├─ if there's a cache:
 │    DisplayItems(cached); IsLoading = false
 │    _ = FetchFromCliAndUpdateCacheAsync(path, …)  ← fire-and-forget
 └─ if not:
      DisplayItems(empty)
      await FetchFromCliAndUpdateCacheAsync(path, …)

FetchFromCliAndUpdateCacheAsync
 ├─ items = service.LoadFolderAsync(path, token)    ← proton-drive filesystem list --json
 ├─ cache.SyncItemsAsync(path, items)
 └─ Dispatcher.UIThread.InvokeAsync: if CurrentPath is still path and not canceled →
      DisplayItems(items); StatusMessage = "Loaded N items"
```

`DisplayItems` sorts folders first, then by name, case-insensitively.

Mutations (create folder, rename, trash, move) update the cache **optimistically** before firing
off a background `RefreshAsync()`. `Upload` and `Copy` only refresh.

"Move to..." (`MoveItemAsync` / `MoveSelectedAsync`) is gated on
`ProviderCapabilities.SupportsServerSideMove` — true for all three providers today — and asks
`RequestMoveTargetAsync` for the destination, which `MainWindow.axaml.cs` answers with
`Views/Dialogs/RemoteFolderPickerDialog`, a listing-only browser over `ListRemoteFolderAsync`.
Two refusals are made locally rather than paid for in a round trip: the folder the item is
already in, and a folder's own subtree. A whole multi-selection goes out as one
`MoveItemsAsync` call, not one per row.

### 7.4 Error handling

`HandleLoadError` classifies by **substring of the CLI message**:

- contains `"does not exist"` / `"not found"` → warning "the path no longer exists".
- contains `"login first"` → `IsAuthenticated = false`.
- otherwise → `FormatCliError`, which also handles `"login first"` and the pseudo-paths
  `"auth login"` / `"auth logout"` used as context labels.

In other words: **error detection depends on English-language substrings from the CLI**.
Fragile against CLI version changes.

### 7.5 View

The window is the **Workspace shell** ([PLAN-UX-ROUND-6.md](archive/PLAN-UX-ROUND-6.md), Option B). The
views of the previous window (`HeaderBar`, `ViewTabs`, `CloudToolbar`, `StatusPanel`,
`ActivityConsolePanel`) were deleted in task I3; their jobs moved as the plan's pack 04 §2 maps
(provider and account to the sidebar, breadcrumb and view modes to the top bar, the status card to
the inspector, the console to the drawer and the status bar).

[`MainWindow.axaml`](../src/MyPersonalDrive/Views/MainWindow.axaml):

```
MainWindow
└─ Grid
   ├─ CompactStrip                          IsVisible = IsCompactMode          (unchanged, PLAN-COMPACT-VIEW.md)
   └─ Grid  ColumnDefinitions="Auto,*"  RowDefinitions="*,Auto,Auto"          IsVisible = !IsCompactMode
      ├─ Shell/Sidebar        Col 0, Row 0, RowSpan 2   DataContext = Sidebar (SidebarViewModel)
      ├─ Grid (main column)   Col 1, Row 0              RowDefinitions="Auto,*"
      │  ├─ AlertStrip        Row 0   IsVisible = !IsExplorerView    (Sync and Settings; Explorer hosts its own)
      │  ├─ ExplorerView      Row 1   IsVisible = IsExplorerView
      │  ├─ SettingsView      Row 1   IsVisible = IsSettingsView
      │  └─ ContentControl → SyncPanelView   Row 1   IsVisible = IsSyncView   (DataContext = SyncPanel)
      ├─ Shell/BottomDrawer   Col 1, Row 1   IsVisible = Console.IsCommandConsoleVisible   (closed by default)
      └─ Shell/StatusBar      Col 0, Row 2, ColumnSpan 2
```

The three pages are `IsVisible`-toggled siblings of one row, not routed. The sidebar spans the page
and the drawer, so the status bar is the only thing that runs the full width. The drawer holds two
tabs, Transfers (`TransferQueuePanel`) and CLI log; the sidebar's Transfers item opens it on the
first. Each region root carries a `TabIndex` (sidebar, main column, drawer, status bar) inside a
container whose `KeyboardNavigation.TabNavigation` is `Local`, which is what makes the index sort.

[`ExplorerView.axaml`](../src/MyPersonalDrive/Views/ExplorerView.axaml):

```
ExplorerView   Grid RowDefinitions="Auto,Auto,Auto,*"
├─ Shell/ExplorerTopBar                       Row 0   (back, breadcrumb, search, view modes, split and inspector toggles)
├─ AlertStrip                                 Row 1
├─ KindFilterBar                              Row 2
├─ Grid x:Name="ExplorerColumnsGrid"          Row 3   ColumnDefinitions="*,Auto,*,Auto,300"
│  ├─ CloudPane                    Col 0
│  ├─ GridSplitter ExplorerSplitter   Col 1   IsVisible = IsLocalExplorerPanelVisible
│  ├─ LocalPane                    Col 2      IsVisible = IsLocalExplorerPanelVisible
│  ├─ Thumb InspectorSplitter      Col 3      (shown with the inspector)
│  └─ Explorer/Inspector           Col 4      (Details and Sync tabs; also the multi-select actions)
└─ FilePreviewPanel (overlay)                 Row 3   IsVisible = Preview.IsViewerVisible
```

- `ExplorerSplitState` owns columns 0 and 2 (the two stars); double-click on `ExplorerSplitter`
  resets them to 50/50.
- **The inspector column is in pixels and is set from code-behind** (`ExplorerView.ApplyInspectorLayout`),
  because it is 0 whenever the inspector is hidden, by the user or by D21. Its width is
  `AppSettings.InspectorWidth`, clamped to 260–480 and persisted when a drag or a keyboard step
  completes. `InspectorSplitter` is a `Thumb`, not a `GridSplitter`: a `GridSplitter` resizes the
  column before it as well, and with the local pane hidden that column is collapsed, so it could not
  widen the inspector.
- **D21, narrow windows.** `ExplorerView.MinimumListingWidth` (278 px, derived from
  `ListingColumnPlan.RequiredWidth` with Modified, Actions and Size hidden) is the narrowest a
  listing pane may get. If showing the inspector would leave a visible pane below it, the inspector
  closes for layout only (`ExplorerView.IsInspectorAutoClosed`) and reopens when there is room;
  `ShowStatusPanel` is never written.

**The table.** `CloudPane` and `LocalPane` are each a `Explorer/ListingHeader` (sortable column
headers) over the rows. The header and every row are one `Grid` of the same
`SharedSizeGroup` columns (Kind, Name, Sync, Modified, Size, Actions), under a `Grid.IsSharedSizeScope`
that each pane declares for itself, so the two panes never share widths. The local pane's header has
no Actions column (`ShowActions="False"`). When the listing is narrow, the
`Explorer/ListingColumns` attached behaviour asks `Explorer/ListingColumnPlan` which columns fit
and hides the same ones in the header and in the rows: **Modified, then Actions, then Size**, with
Name never below 160 px and Kind and Sync always shown. The decision is per listing, from the width
its rows are laid out in, so in a split each pane decides for itself. The listing renders in one of
three modes over the same `RootItems`: a `ListBox` (list) and two `ItemsRepeater`s (icons, gallery).
The `ListingHeader` also stays in the icon and gallery modes, where it is the only sort control.
The gallery repeater's `ElementPrepared`/`ElementClearing` call `MainWindowViewModel.LoadThumbnailAsync`/
`ReleaseThumbnail`, so only realized image tiles fetch a thumbnail; `ThumbnailBitmapConverter`
decodes it at tile size.
The row and tile `DataTemplate`s are in `Views/Templates/`.

[`MainWindow.axaml.cs`](../src/MyPersonalDrive/Views/MainWindow.axaml.cs) keeps only what a window
alone can do: the compact strip's size, position and always-on-top, the window-level key handler
(§7.7; the shortcut table is `ExplorerShortcuts.cs`) and starting the view model.
`MainWindowDialogs.cs` answers the view models' `Request…Async` callbacks with the pickers
(`StorageProvider`) and the dialogs, which are one class each in `Views/Dialogs/`. Row gestures
and drag sources are `RowGestures.cs` and `RowDragSource.cs`; `ExplorerView.axaml.cs` owns the
column layout above.

---

### 7.7 Interaction, keyboard and theming

The rules a new control has to follow (docs/archive/PLAN-UX-ROUND-3.md, and the
[`a11y-theming`](../.claude/skills/a11y-theming/SKILL.md) skill):

- **Click selects, double click opens** — in both panes and all three view modes. Node view models
  expose `SelectCommand` and `ActivateCommand`; a container binds the first to a click and the
  second to `DoubleTapped`. `Ctrl`/`Shift+Click` and drag are resolved by walking up from the hit
  element to whatever is bound to a node, so they work regardless of container type.
- **Keyboard**: `Ctrl+,` settings, `Ctrl+~` the bottom drawer, `F5` refresh, `F2` rename, `Delete` trash,
  `Backspace`/`Alt+←` up, `Ctrl+F` search, `Ctrl+A` select all, `Escape` closes the viewer,
  `Enter`/`Space` opens the focused row. All of it is one window-level bubble-phase `KeyDown`
  handler, so an editing `TextBox` keeps the keys it needs by marking them handled first. Which
  pane a keystroke means is decided by focus, defaulting to the remote pane.
- **Every icon-only control carries `AutomationProperties.Name`**, bound to the same value as its
  tooltip. Gated by `IconOnlyControlsAreNamedTests`.
- **No colour literals in a view.** The palette — including the eight `Status*`/`WarningCard*`
  brushes — lives in `App.axaml`'s two `ThemeDictionaries` and is consumed with `DynamicResource`.
  Gated by `NoHardcodedColorsTests`, which also pins that both dictionaries define the same keys.
- **A warning goes to the alert strip, progress to the inspector.** `IsStatusBannerVisible` and
  `IsInformationalStatus` split them; the strip is shown on every page (Explorer hosts its own under
  the top bar, `MainWindow` shows one above Sync and Settings), so no preference and no active view
  can hide a failure.
- **Every listing has an empty state** (`IsListingEmpty`, `IsListingFilteredToNothing`), which
  distinguishes an empty folder from a filter that hid everything.

---

### 7.6 Localization

The interface ships in **English (default), Spanish and Italian**, chosen in Settings and applied
without a restart. See [PLAN-I18N.md](archive/PLAN-I18N.md) for the design and
[`.claude/skills/add-language/SKILL.md`](../.claude/skills/add-language/SKILL.md) for adding a
third.

- **Not `.resx`.** Satellite assemblies resolve by reflection, which `PublishAot` /
  `TrimMode=partial` is hostile to. One flat embedded JSON per language, loaded through
  `AppJsonContext`.
- **Markup** binds `{Binding Loc[some.key]}` — `ObservableObject.Loc` makes every view model a
  binding source, so these stay *compiled* bindings. `Loc` returns `Localizer.Strings`, an
  immutable façade that `SetLanguage` **replaces**: a compiled binding re-reads an indexer only
  when the object it sits on is a different one, so notifying on the singleton left the interface
  frozen at load-time language (PLAN-I18N.md §3.1). The one template typed against a model rather
  than a view model (`ProviderDescriptor`, in the since-deleted `HeaderBar`) walked up to the window's
  view model — never a static source, which cannot notify. The provider picker is now the sidebar's
  Locations list, which binds `LocationItemViewModel`s.
- **A message that stays on screen stores its key, not its text** — `LocalizedText`, held by every
  status line (`MainWindowViewModel`, `LocalExplorerViewModel`, `SyncPanelViewModel`,
  `SyncPairViewModel`). Rendering at read time is what makes them follow the picker.
- **Services name reasons, the UI words them.** `SyncPairValidator` and `LocalFolderInspector`
  return a `SyncPairIssue`; `SyncIssuePresenter` and `DriveErrorPresenter` do the wording. A
  service may use the string table for pure presentation copy (file-kind labels, sync progress).
- **An exception carries two sentences.** `ILocalizedError` gives it an English `Message` — what
  the CLI console and the crash log see, stable and greppable — alongside a translatable `Detail`
  for the screen. `DriveException` and `CliUpdateException` implement it; `LocalizedIOException`,
  `LocalizedFileNotFoundException` and `LocalizedInvalidOperationException` cover framework types
  while staying catchable as their base. The UI reads `exception.DescribeForUser()`, which falls
  back to `Message` verbatim — so a provider's own words are never paraphrased.
- **Culture is split deliberately.** `Localizer.Culture` formats what a person reads; machine data
  (paths, SQLite, CLI and API payloads, `settings.json`) is explicitly
  `CultureInfo.InvariantCulture`. `.editorconfig` turns CA1304/CA1305/CA1310 on as warnings so the
  split cannot erode.
- **Four gates** in `tests/.../Localization/`: every locale is key-for-key identical to English
  with matching placeholders; `StringKeys` matches `en.json` exactly; no `.axaml` carries a
  literal user-facing attribute or a word-bearing `StringFormat` outside a seven-entry allowlist;
  and no source file outside `Locales/` carries a Spanish sentence.

## 8. Packaging

- `scripts/publish-linux.sh` → AOT `dotnet publish` for linux-x64, copies `libSkiaSharp.so`,
  `libHarfBuzzSharp.so`, `libe_sqlite3.so` into the package, produces a tarball under
  `artifacts/linux-x64/`.
- `scripts/install-linux.sh` → installs to `~/.local/share/MyPersonalDrive` + `.desktop` + icon.
- `scripts/appimagetool-x86_64.AppImage` is present but not wired into the versioned scripts.

---

## 9. Technical debt / known risks

List to keep handy when planning any feature.
**Remediation plan: [PLAN-TECH-DEBT.md](PLAN-TECH-DEBT.md)** — note that items 1, 7 and 8
compose into three reachable crashes documented there.

1. **No tests.** There is no test project or fakes; `IProtonDriveCliExecutor` is the natural
   seam to introduce them.
2. **Fragile CLI parsing**: the text fallback based on spaces/emoji breaks with unusual names;
   `ModifiedAt` is an unnormalized string (a blocker for comparing mtimes for sync).
3. **English-substring error handling.**
4. **`0 items` == `parsing failed`** in `TryParseJsonListing`.
5. **Commands built by string concatenation** — quoting is the only defense.
6. **A single `CancellationTokenSource`** shared across all navigation; fire-and-forget
   operations (`_ = RefreshAsync()`) without await or failure handling.
7. **`async void Execute`** in `AsyncCommand`: any uncaught exception = crash.
8. **Cache with no versioning or TTL**, and `IsAuthenticated` with no real verification.
9. **No persistent logging** beyond the in-memory 200-line ring buffer.
10. **`_rootPath` hardcoded** to `/my-files`.
11. **No recursive download**: a whole folder cannot be downloaded
    (`DownloadCommand` is disabled for folders). `TrashCommand` supports folders — the CLI's
    `filesystem trash` moves the whole subtree server-side in one call, no client-side walk needed
    — and asks for confirmation first since it's destructive.
12. **No progress or throughput** for upload/download: just the raw CLI text.

---

## 10. CLI self-update (Proton's one outbound network call)

Everything else in this app reaches Proton by launching `proton-drive`. **This is the single
exception on the Proton side**, and it is deliberately narrow: it reads one public static file and
never touches the Drive API. (OneDrive has no such distinction to draw — every OneDrive operation
is itself an HTTP call to Microsoft Graph; see §5.4.)

| Piece | Role |
|---|---|
| [`CliReleaseFeed`](../src/MyPersonalDrive/Services/Providers/Proton/CliReleaseFeed.cs) | GETs `https://proton.me/download/drive/cli/version.json`, picks the `Stable` release and the file for this platform |
| [`CliPlatformKey`](../src/MyPersonalDrive/Services/Providers/Proton/CliPlatformKey.cs) | Maps the running machine to the manifest's platform key, **including the glibc/musl split** |
| [`CliVersionComparer`](../src/MyPersonalDrive/Services/Providers/Proton/CliVersionComparer.cs) | Lifts `0.6.0` out of `cli-drive@0.6.0+f8e16aac` and compares it with the manifest's bare `0.7.0` |
| [`CliUpdateInstaller`](../src/MyPersonalDrive/Services/Providers/Proton/CliUpdateInstaller.cs) | Downloads, verifies SHA-512, then atomically replaces the executable |

The manifest is the same source of truth as the human download page — the SHA-512 values match.
`CliReleaseManifest`'s PascalCase property names are the manifest's own and are registered in
`AppJsonContext`, so this stays AOT-safe.

**Why a self-update exists at all**: `proton-drive --help` on `cli-drive@0.6.0` lists no `update`
or `self-update` subcommand, so there is nothing to delegate to.

### The install invariant

After any outcome the binary on disk is **either the old working one or the verified new one** —
never a partial write, never an unverified download. The order is what buys that:

```
stream download → temp file in the target's own directory   (same filesystem → rename, not copy)
      │           hashing as it streams (~115 MB, one pass)
      ▼
SHA-512 == manifest?  ── no ──▶ delete temp, throw CliUpdateException, original untouched
      │ yes
      ▼
chmod 0755 → File.Move(temp, target, overwrite: true)       (atomic on POSIX)
```

A process already running the old binary keeps its own inode, so an in-flight CLI call is not
corrupted by a swap underneath it. The install is still refused while a sync is mid-cycle
(`SyncPanelViewModel.IsSyncInProgress`), because the *next* call in that cycle would otherwise land
on a different version mid-operation.

Two refusals are load-bearing and covered by tests: a checksum mismatch, and an installed version
that could not be parsed — the app does not offer to overwrite a working CLI on a guess.

The check runs once in the background at startup (fired from the composition root, never from a
constructor) and on demand from the settings view.

## 11. Glossary of invariants

- Every remote path starts with `/` and hangs off `/my-files`.
- `DriveItem.Path` is the primary key in the cache and the unique identifier in the UI.
  **There is no stable ID from Proton's side**: renaming = changing identity.
  This is the most important design constraint for synchronization.
- A CLI failure always surfaces upward as `InvalidOperationException`.
- The app makes **exactly one** outbound network call of its own: `CliReleaseFeed` reading the
  published CLI release manifest. Everything else goes through a `proton-drive` process. Adding a
  second one is an architectural decision, not a detail.
- The `proton-drive` binary is only ever replaced after its SHA-512 matches the published one, and
  only by an atomic rename.
- Anything touching `RootItems` / bound properties must run on the UI thread
  (`Dispatcher.UIThread.InvokeAsync` / `.Post`).
- **No user-facing string is a literal.** Markup binds `Loc[key]`; code calls `Loc.T`/`F`/`Plural`.
  A message that persists on screen stores a `LocalizedText`, not rendered text.
- **`Localizer.Culture` for what a person reads; `CultureInfo.InvariantCulture` for machine data.**
  Neither is the machine's ambient culture, and an unqualified `Parse`/`ToString` is a build
  warning.
