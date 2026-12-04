# Technical Plan — Drive-to-Drive Transfer and Sync

> **Archived 2026-12-04.** Finished, kept as the record that code comments cite by section. What it
> still had open is in [PLAN-TECH-DEBT.md](../PLAN-TECH-DEBT.md) B7.

> Copy, and then keep copying, a folder tree from one connected provider to another (Google Drive →
> Proton Drive, OneDrive → Google Drive, …), keeping the folder structure, **without leaving the
> files on the local disk** once a transfer is done. The machine running the app acts only as a
> relay. First, the desktop app relays while it is open (T1–T4). Later, the same engine runs with
> no UI on an always-on machine (T5). A hosted multi-user service is explicitly not the goal (§7).
>
> Companions: [PLAN-CLOUD-PROVIDERS.md](../PLAN-CLOUD-PROVIDERS.md) (the `ICloudDriveProvider` seam,
> capabilities, per-provider naming rules, P7's one-session-per-provider model),
> [PLAN-LOCAL-SYNC.md](PLAN-LOCAL-SYNC.md) (the reconciler, baselines, crash recovery, and
> Appendix A, the verified CLI behavior this plan leans on, including the new #17).
> Work happens on `main`.

## Status

- [x] **T0 — Verification.** The last open question for T1, how a Proton batch reports one bad
  file, was answered 2026-12-01 (A9). Done 2026-11-30 against `cli-drive@0.9.0+75612299` on the real
  account, plus a code reading of the OneDrive and Google upload paths. Findings are in Appendix A
  below and in [PLAN-LOCAL-SYNC.md Appendix A #17](PLAN-LOCAL-SYNC.md#17--relay-relevant-behavior-of-cli-drive-090-new-finding-2026-11-30).
  They changed T1 (stamping the modified time and skipping documents become required steps), T3
  (the baseline keeps a fingerprint for *each* side) and the order of T4 (streaming can never
  apply to Proton).
- [x] **T1 — The relay: move one file from provider A to provider B** — done 2026-12-01, service
  code only (no UI yet). The T1.0 prerequisites (§2.6) landed first: Proton Docs/Sheets are flagged
  as remote-only documents (PLAN-LOCAL-SYNC.md B11); OneDrive uploads keep the modified time,
  verified live, which also turned up and fixed a broken OneDrive chunked upload; the capability is
  now `UploadKeepsModificationTime`, true for all three providers. Then:
  - `IDriveOperations.UploadBatchAsync`/`DownloadBatchAsync` return a `FileTransferResult` per
    file. Their default (`DriveBatch.PerFileAsync`) calls the single-file methods one at a time;
    Proton overrides both with one `--json` CLI call and the §2.3 fallback. `UploadFilesAsync` is
    unchanged (see §2.3 for why this is a second method, not a new return type).
  - `Services/Transfer/CloudFileRelay` runs §2.2's steps per batch, batches by count and bytes
    (`RelayOptions`, defaults 32 files / 256 MiB), and runs batches in parallel up to the lower
    `MaxRecommendedConcurrency`. Results are `Models/RelayFileResult` (Relayed / Skipped with a
    `RelaySkipReason` / Failed with the provider's error, plus the destination hash for T3).
  - `Services/Transfer/RelayStaging`: `<app folder>/relay-staging/<batch>/`, a free-space check
    before any download (`error.relay.notenoughspace` in en/es/it), and `CleanUpLeftovers()`, which
    `App.axaml.cs` already calls at startup.
  - `ContentHashers.For(algorithm)` is the one algorithm → hasher mapping, now shared with the
    composition root.
  - Google Drive's path→id cache and OneDrive's target-id cache became `ConcurrentDictionary`:
    parallel batches write them from several threads, and a plain `Dictionary` can corrupt.
  - Tests: `CloudFileRelayTests` (Google-shaped → OneDrive-shaped `FolderBackedDrive` fakes with the
    real hashers and name rules), `ProtonDriveServiceBatchTests` (Appendix A #18's output shapes),
    `DriveBatchTests`, `RelayStagingTests`. Live: `RealRelayTests` relays Proton → OneDrive and back,
    including a 5 MiB file and a name OneDrive rejects, and passed against the real accounts.
- [x] **T2 — "Copy to another drive" (one-time)** — done 2026-12-01. **Click-through started the
  same day:** a real copy into Proton moved 273 of 274 files; the one that failed had `[859]` in its
  name, which the Proton CLI reads as a glob. That led to PLAN-LOCAL-SYNC.md Appendix A #19 and its
  fixes (upload paths escaped, brace patterns refused per file, download names restored), which
  also affected local sync. A copy into Google Drive then failed every file over 5 MiB "at byte 0":
  Google's resumable upload had never worked (PLAN-CLOUD-PROVIDERS.md Appendix A2 #9), fixed.
  - `Services/Transfer/DriveCopier` walks the selection folder by folder (depth first, not
    `RemoteTreeWalker`: each level needs the destination folder its parent produced). A destination
    folder of the same name is reused, so a re-run continues instead of creating a second tree
    (Google would accept the duplicate). A folder whose name the destination rejects, two folders
    that would merge there, or a file already sitting on the folder's name skip that folder and
    everything in it. Each level's files go through `CloudFileRelay` in one call;
    `DriveCopyProgress` counts files found and settled.
  - `MainWindowViewModel.CopyItemsToDriveAsync` (`CopyToDriveSelectedCommand` for a selection,
    `DriveNodeViewModel.CopyToDriveCommand` per row): offers every other account that settings say
    is signed in, captures the source account up front, runs the whole copy as one
    `TransferQueue.EnqueueCopy` item whose row shows "Copying n of m…", then reports done / partial
    (up to five not-copied names with the reason in the banner, every one in the CLI log) /
    cancelled / failed.
  - `Views/Dialogs/CopyToDriveDialog`: drive, folder (through `RemoteFolderPickerDialog`, which
    gained an optional title), and Skip (default) / Replace / Keep both, plus a note that files pass
    through this computer. Menu entries next to "Move to…" in the list row, both tiles and the
    Inspector's two menus, and a button in the Inspector's multi-select panel.
  - The relay's own failure sentences and every skip reason are translated (en/es/it), done before
    the UI as §3 required.
  - Fixed on the way: `TransferQueueViewModel` caught only `InvalidOperationException`, so any other
    failure left its item unsettled and the queue stuck for good. It now fails the item and moves on.
  - Tests: `DriveCopierTests`, `MainWindowCopyToDriveTests` (both over `FolderBackedDrive`, so the
    copy really happens), two `TransferQueueViewModelTests`, and `CopyToDriveDialogTests` in the UI
    project (nothing past the dialog's edge in en/es/it; Copy and Cancel return the right thing).
    The AOT build starts against the real configuration.
- [x] **T3 — Persistent drive-to-drive pairs, one-way** — done 2026-12-01, pending a manual click-through of the UI, in three parts:
  - [x] **T3a — state and decisions** (2026-12-01). `Models/RelayPair.cs` (the pair, the per-side
    `RelayBaselineEntry`, `RelayPlan` with `RelayAction`s and `RelayConflict`s);
    `Services/Transfer/RelayReconciler` (pure, §4.3's table as built below); migration 11
    (`RelayPairs`, `RelayState`) and `Services/Transfer/RelayStateStore`. Tests:
    `RelayReconcilerTests` (one per table row, plus ordering), `RelayStateStoreTests`. Nothing runs
    a pair yet and nothing shows one.
  - [x] **T3b — running a pair** (2026-12-01). `Services/Transfer/RelayPairRunner` scans both
    sides with `RemoteScanner` (one `PathMapper` per side), reconciles, then creates folders, relays
    per folder through `CloudFileRelay` (Skip for new files, so one that appears at the destination
    after the scan becomes a conflict instead of being overwritten; Replace for changed ones),
    trashes, adopts, and writes the baseline in one go. The destination side of a relayed file is
    recorded as the source's size and modified time plus the hash of the uploaded bytes in the
    destination's algorithm: exactly what the next scan reports. A run that fails as a whole is
    stored as `Error` with its reason, not thrown. `RelayPairScheduler` runs due pairs every 30
    minutes, one at a time, only while enabled, unpaused and with both accounts signed in, plus
    `RunNowAsync`; same tick-and-due-check timing as `SyncScheduler`. Not started by the app yet:
    T3c does that with the UI.
    Fixed on the way: `PathMapper.ToRemoteAbsolute` produced `//name` for a root of `/` (the top of
    OneDrive or Google Drive), which local sync pairs at a drive's top level would hit too.
    Tests: `RelayPairRunnerTests` (second run transfers nothing, edits, mirrored and unmirrored
    deletes, a destination edit kept as a conflict, adoption, a top-level destination, signed out),
    `RelayPairSchedulerTests`, `PathMapperTests`. Live: `RealRelayTests` runs a Proton → OneDrive
    pair four times (copy 2, then 0 with nothing changed, 1 after an edit, 1 trashed after a
    delete) and passed.
  - [x] **T3c — UI** (2026-12-01). "Keep in sync" (with "also remove there what is removed here")
    in the "Copy to another drive" dialog, offered only for a single folder; after a copy that ran
    to the end, `MainWindowViewModel` creates the pair from that folder to its copy, and the pair's
    first run adopts the copy instead of copying again. `ViewModels/Sync/RelayPairsViewModel` is the
    Sync page's "Drive to drive" section (shown once a pair exists): source over destination, a
    status line (not run yet / copying / up to date / some items not copied / failed / paused /
    waiting for an account's sign-in) and Run now, Pause/Resume, Remove (asks first). After each run
    every item not copied, left alone as a conflict, or failed goes to the CLI log, one line each.
    The app builds one `CloudFileRelay` shared by copies and pairs, a `RelayStateStore`, a
    `RelayPairScheduler` started at launch and stopped with the sync schedulers on exit (its loop
    runs on the pool so the shutdown wait can't deadlock on the UI thread). `RelayMessages` is the
    shared wording for why a file wasn't copied.
    **Not done, on purpose:** conflicts are reported (status line and CLI log), not resolved from
    the UI — the user deals with the destination file and the next run settles it; a sign-in made
    while the Sync page is open shows up in the status only on the next refresh (a run, or an
    action on the section); the interval is a fixed 30 minutes.
    Tests: four keep-in-sync cases in `MainWindowCopyToDriveTests` (offered only for one folder; the
    pair and its adopting first run; the same pair twice; none after a failed copy),
    `RelayPairsViewModelTests`, `RelayPairsSectionTests` and two new `CopyToDriveDialogTests` in the
    UI project. The AOT build starts against the real configuration and applies migration 11.
  Started before T2 had been used on real data, at the user's request.
- [x] **T2b — Copies side by side** — done 2026-12-01, after the click-through showed a copy
  moving one file at a time. Three things serialized it: `DriveCopier` relayed one folder after
  another, and a folder of small files is a single batch; OneDrive's and Google's batch was a loop,
  one file after the other; and Proton's executor ran every command but `list`/`info` alone, so
  every Proton transfer in the app queued behind the last one.
  - `CloudFileRelay.StartJob` returns a `RelayJob` whose `RelayAsync` calls overlap. One job covers
    a whole copy (`DriveCopier` starts each folder's relay and keeps walking, then returns the
    results in walk order) or a whole pair run (`RelayPairRunner` starts every folder at once).
    Its limits are shared by every folder in it: the lower `MaxRecommendedConcurrency` of the two
    providers for batches staged at once, and each provider's own for its calls at once. A failure
    that would hit everything cancels the whole job and is the one thrown; the folders still in
    flight stop and leave nothing staged.
  - `ProviderCapabilities.BatchesTransfers` (true for Proton only): a batching provider gets a
    batch in one call, the others one call per file, side by side.
  - `ProtonDriveCliExecutor`: `download` runs as a read, and `upload` and `create-folder` run in
    shared slots, each process with its own cache, after PLAN-LOCAL-SYNC.md Appendix A #20's probes
    (0 failures in 44 concurrent calls). Cache staleness became per slot, discarded only by the
    slot's own next command; `ResetRemoteCacheAsync` marks instead of draining every slot.
  - Measured live by `RealRelayTests.ATreeOfSmallFolders_CopiesFasterSideBySide_ThanOneAtATime`
    (6 folders × 3 files of 256 KiB, each copy checked complete): OneDrive → Proton 177.7 s one
    at a time, 93.8 s side by side (**1.9×**); Proton → OneDrive 149.5 s and 70.9 s (**2.1×**). A
    first run with `create-folder` still exclusive gained only 1.24× towards Proton: per-command
    timings showed each new folder waiting for the upload in flight and holding up the next.
  - Tests: `CloudFileRelayTests` (a batching provider gets one call per batch; another gets one
    call per file, several at once; a concurrency of one means one call at a time),
    `DriveCopierTests` (folders overlap and results keep walk order; a quota failure in one folder
    stops the rest and leaves nothing staged), `ProtonDriveCliExecutorTests` (four new cases).
  - **Not done:** the walk itself is still one folder at a time, so a tree of many tiny folders is
    bounded by listing and creating them; Proton's ~3–6 s per command is the floor for each.
- [ ] **T4 — Streaming relay for HTTP providers** — **not built, by measurement** (2026-12-01).
  §5's own gate ("only if profiling shows staging is the bottleneck") was checked on a 256 MiB file,
  the batch cap: staging write 129 ms, read for upload 21 ms, SHA-1 and SHA-256 about 180 ms each,
  against roughly 40 s to move 256 MiB down and up at 100 Mbit/s. Streaming would save under 1 %.
  The same measurement found the real cost: the app's own QuickXor hasher, 6,832 ms (37 MB/s),
  slower than a fast connection and paid for every file going to OneDrive whether staged or
  streamed, and by OneDrive local sync too. It now works byte-wise instead of bit by bit: 477 ms
  (about 14× faster), checked against the per-bit version over every length to 1,000 bytes with
  random chunking (`QuickXorReferenceTests`), against Graph's golden vector, and live by
  `RealRelayTests`, whose OneDrive hashes matched. Revisit streaming only if a relay is measured
  slow on a fast link.
- [ ] **T5 — Headless runner** — not started; needs T3.

---

## 0. Executive summary

### 0.1 Why this fits the app

Almost everything already exists. One live session per provider at the same time (P7 Phase A,
`AccountSyncContext`), a provider-neutral `IDriveOperations`, a tree walker (`RemoteTreeWalker`),
delta scanning for OneDrive and Google (`IDeltaSource`), per-provider name rules
(`IProviderPathSyntax`), a reconciler that only compares data (`SyncReconciler`), crash recovery,
and a transfer console. What's missing is a component that moves bytes *between* two providers,
and a pair type whose two sides are both remote.

### 0.2 What "nothing stays locally" can and cannot mean

The Proton CLI has no stdin/stdout transfer mode (Appendix A, finding A1): `download` writes into a
folder, `upload` reads from file paths. So any transfer that touches Proton **must stage the file
on disk** for a moment. The promise is "the disk ends up as it was": each file is staged, uploaded
and deleted, peak use is bounded (§2.4), and crash leftovers are cleaned up at startup. OneDrive ↔
Google can skip the disk entirely (T4), but that's an optimization, not the base design.

The app's own state (`cache.db`: pairs and baselines) does stay on the machine. Ongoing sync can't
work without it.

### 0.3 The real difficulty: detecting changes, not copying

The three providers hash content with three different algorithms: Proton SHA-1, OneDrive QuickXor,
Google SHA-256. `NodeFingerprintComparer.AreEquivalent` already refuses to compare hashes from
different algorithms and falls back to size + modified time. That fallback can't be trusted across
providers, because the modified time is **not preserved on OneDrive uploads today** (A5). So a
drive-to-drive pair never compares source against destination directly. Each side is compared
against **its own** baseline fingerprint, recorded when the file was relayed (§4.2).

### 0.4 Costs to be honest about

- **Every byte crosses the relay's connection twice**, once down and once up. A 500 GB migration
  is about 1 TB of traffic through a home connection. This, not "keeping the PC on," is the
  strongest argument for T5.
- **Proton process start-up is still ~4–6.5 s per CLI call** (A6). A naive "one call per file"
  relay of 10 000 small files from or to Proton takes the better part of a day. Batching per
  folder (§2.3) and the existing per-process cache isolation (8-way) are required, not optional.
- **A relay on someone else's server sees Proton data decrypted.** Proton is end-to-end encrypted;
  a relay that decrypts on a machine the user doesn't control undoes that. This is why T5 is "run
  it on your own box," not a service (§7).

### 0.5 Ordering rationale

T1 first because everything else is built on it. T2 before T3 because a one-time copy is the most
common real use (migrating one drive into another) and puts the relay under real data, real names
and real sizes before a scheduler starts repeating it. T3 is the larger design piece (new store,
both-sides baseline). T4 is a pure optimization and can wait for profiling. T5 needs the engine
separated from Avalonia, which is a refactor worth doing only once T3's shape is stable.

---

## 1. T0 — Verification (done)

The questions and their answers. Evidence is in Appendix A.

| # | Question | Answer | Effect on the plan |
|---|---|---|---|
| A1 | Can the Proton CLI stream through stdin/stdout? | **No.** `download … localFolder`, `upload localPath… parentPath`, nothing else | Proton transfers always stage on disk. T4 is HTTP-only |
| A2 | Does Proton keep the original modified time on upload? | **Yes**, it takes the local file's modified time (`claimedModificationTime` = the stamped `2020-01-02T03:04:05Z`) | T1 stamps the staged file with the source modified time *before* uploading. Proton's `CanSetRemoteModificationTime: false` understates this for the relay case |
| A3 | Does a Proton download restore the modified time? | **No** (re-confirmed on 0.9.0; matches PLAN-LOCAL-SYNC #6) | The relay never trusts the staged file's modified time; it stamps from the source listing |
| A4 | Does re-uploading identical content to Proton do anything? | **Skipped**, even with `-f replace`; exit 0, `Skipped: 1 items` | Re-running a relay into Proton is cheap on the upload side and idempotent |
| A5 | Do OneDrive and Google keep the modified time on upload? | **Google: yes** (`GoogleDriveOperations` sends `modifiedTime` from the local file). **OneDrive: no**. Neither the small `PUT …/content` nor `createUploadSession` sends `fileSystemInfo` (code reading). **Fixed and verified live 2026-12-01**: whole seconds kept | T1 needs OneDrive to send `fileSystemInfo` (in the upload-session `item`, and a `PATCH` after a small `PUT`). `CanSetRemoteModificationTime` is declared on every provider and read by nothing |
| A6 | How expensive is a Proton call? | Upload of 13 B: 4.1 s; download of 13 B: 6.5 s, cold start dominated (PLAN-LOCAL-SYNC #11a). Per-process `XDG_CACHE_HOME` isolation already lets 8 run safely (#16) | Batch by folder; relay concurrency follows `MaxRecommendedConcurrency` |
| A7 | What happens to Proton Docs/Sheets? | Listed as `type: file`, `mediaType: application/vnd.proton.sheet` (or `.doc`), with an `activeRevision` that carries **no size, no modified time and no hash**. `download` skips them with **exit 0** and `Skipped: 1 items` | They must be flagged `IsRemoteOnlyDocument` like Google-native files, otherwise a relay "succeeds" at downloading nothing and then fails to upload. Nothing flagged them, and existing sync pairs failed on them every run. **Fixed** as PLAN-LOCAL-SYNC.md B11 |
| A8 | Which names cross providers safely? | Proton accepts `: ? * < > \| " \` and a trailing `.` (all uploaded fine). OneDrive rejects all of those, leading/trailing spaces, `~$…` and reserved names, and is case-insensitive (`OneDrivePathSyntax`). Google accepts anything but `/` and **allows duplicate names in one folder** (`GoogleDrivePathSyntax`) | Destination name check up front, with skip-and-report (§2.5) |
| A9 | How does a multi-file Proton `upload`/`download` report one bad file? (checked 2026-12-01) | **Two different ways.** A path that can't be resolved before transfer starts (a local file that doesn't exist for `upload`, a remote node that doesn't exist for `download`) **aborts the whole call**: exit 1, nothing transferred. A file that fails *during* transfer (an unreadable local file) **fails alone**: the others go through, exit is still 1, and the failure is named. `--json` (after the subcommand) gives `{transferredItems, transferredBytes, skippedItems, failedItems, failures: [{name, error}]}`; skipped files are counted, not named | §2.3: batch only paths just confirmed, read per-file failures from `--json`, and fall back to one call per file when a batch aborts. `IDriveOperations` returns nothing per file today, so T1 needs a batch result on the seam |

Still **not verified** (carried into the phases that need them):

- Size, rate and quota limits (PLAN-LOCAL-SYNC #13) under a sustained relay, on all three
  providers.
- Parseable per-file progress from the Proton CLI (PLAN-LOCAL-SYNC #12). Not blocking, since
  per-file progress ("12 of 480") needs none of it.

---

## 2. T1 — The relay

### 2.1 Shape

`Services/Transfer/CloudFileRelay`: given a source provider, a list of source items (all in one
source folder), a destination provider and a destination parent path, it relays each file and
reports a per-file result. No UI types, no `Process`. It goes through `IDriveOperations` on both
sides, so it stays provider-neutral.

### 2.2 Per-file steps

1. **Skip what can't be relayed** before any I/O: `DriveItem.IsRemoteOnlyDocument` (Google-native,
   and Proton Docs/Sheets once T1.0 lands), and names the destination's
   `IsLocalNameMappableRemotely` rejects (§2.5).
2. **Stage**: `Operations.DownloadFileAsync(path, stagingFolder)` into a per-batch folder.
3. **Verify the download** when the source hash algorithm is one we can compute locally (SHA-1,
   SHA-256, QuickXor all exist: `Sha1ContentHasher`, `Sha256ContentHasher`, `QuickXorHasher`).
   On a mismatch, fail the file instead of propagating corrupt data.
4. **Stamp** `File.SetLastWriteTimeUtc(staged, source.ModifiedAt)` (A2, A3).
5. **Hash for the destination**: compute the destination's algorithm from the same staged bytes.
   That gives T3 its destination baseline without a second download, and lets step 7 verify.
6. **Upload** with the strategy the caller chose (`UploadFilesAsync`).
7. **Confirm**: list the destination parent and compare the uploaded node's hash against step 5
   when the provider reports one. For Proton, invalidate the remote view first (#16, stale cache).
8. **Delete the staged file**, in a `finally`, whether the file succeeded or failed.

### 2.3 Batching

Proton is the bottleneck (A6), and both `download` and `upload` take several paths in one call.
Batch by source folder, up to a byte cap and a count cap, so one CLI start covers many files.
OneDrive and Google gain nothing from that, so a batch is handed to them one call per file, several
at once (`ProviderCapabilities.BatchesTransfers` tells the two apart). One `RelayJob` covers a whole
copy or pair run: every folder's batches go through it side by side, at most the lower of the two
providers' `MaxRecommendedConcurrency` batches staged at once, and each provider never given more
than its own `MaxRecommendedConcurrency` calls at once (T2b).

How a Proton batch fails decides the rest (A9):

- **One unresolvable path aborts the whole call.** So a batch holds only paths that were just
  confirmed: staged files the relay itself wrote, and remote paths from a fresh listing. Proton's
  listing can still be stale (PLAN-LOCAL-SYNC #16), so a batch that exits 1 having transferred
  nothing falls back to **one call per file** for that batch. One bad file then costs one batch's
  retry, not the job.
- **Per-file failures arrive in `--json`'s `failures[]`, by name**, and exit 1 means "at least one
  failed", not "all failed". The batch's successes are its names minus the failures. A skip into
  Proton only happens for identical content (A4), so a skip counts as success and needs no name.
- **The seam has to change for this.** `IDriveOperations.UploadFilesAsync`/`DownloadFileAsync`
  return nothing per file, and `ProtonDriveService` turns a non-zero exit into one
  `DriveException` for the whole call. T1 needs a batch method that returns per-file outcomes;
  OneDrive and Google can implement it as their existing loop with a try/catch per file. Its
  shape is T1's first design decision.

  **Decided (as built):** two *new* methods, `UploadBatchAsync` and `DownloadBatchAsync`, rather
  than changing `UploadFilesAsync` to return results. A changed return type would have kept every
  caller compiling while silently turning a failed upload into a success for the ones that only
  `await` it (the sync executor, the text editor's save). The new methods are default interface
  methods over `DriveBatch.PerFileAsync`, so OneDrive, Google and every test fake needed no change.
  They throw only for failures that would hit every file (`DriveBatch.IsPerFileFailure`: signed
  out, offline, timeout, quota, throttled, busy).

### 2.4 Staging folder and disk use

- Under the app's own data directory (next to `cache.db`), **not `/tmp`**, which is often tmpfs,
  i.e. RAM. One subfolder per batch, so two batches never collide on a name.
- Peak disk use ≈ batch byte cap × concurrency, or the largest single file if that's bigger.
  Before a folder's first download, check free space against its own share of that figure and
  refuse with a clear message rather than failing halfway; each batch checks its own bytes again
  as it starts, since other folders of the same job stage at the same time.
- At startup, delete anything left in the staging root. A leftover can only be from a crash, and
  every staged file can be downloaded again. Same spirit as `SyncCrashRecovery`.

### 2.5 Names and collisions

Checked against the **destination's** `IProviderPathSyntax` before transfer, and reported, never
renamed silently in v1:

- Characters or names the destination rejects (Proton/Google → OneDrive is the common case).
- Two source names that collide at the destination: names differing only in case going to
  OneDrive, and Google's duplicate same-folder names going anywhere.

A later option could rename with a visible suffix. That needs its own design because a rename has
to stay stable across re-runs (T3), and isn't in T1.

### 2.6 T1.0 — prerequisite fixes found in T0

- [x] **Flag Proton Docs/Sheets as `IsRemoteOnlyDocument`** in the Proton listing parser, keyed on
  `mediaType` `application/vnd.proton.*` (A7). Done as PLAN-LOCAL-SYNC.md B11: existing sync pairs
  were failing on every such file each run (`CliDownloadMissing`).
- [x] **OneDrive upload sends `fileSystemInfo.lastModifiedDateTime`** (A5), so OneDrive destinations
  keep the source's modified time. Done: in the upload session's `item`, and as a `PATCH` by id
  after a small `PUT`. Live, OneDrive keeps whole seconds. Verifying it found that **every
  OneDrive upload over 4 MiB had been failing** with 400, because `createUploadSession` wants the
  conflict annotation before `name`; fixed in the same change (PLAN-CLOUD-PROVIDERS.md Appendix A
  #7/#8, `RealOneDriveModifiedTimeTests`).
- [x] **`CanSetRemoteModificationTime`**: make it mean "an upload keeps the source modified time"
  (true for all three once A5 lands; Proton does it through the staged file's modified time, A2),
  or delete it. A capability nothing reads is a trap. Done: renamed `UploadKeepsModificationTime`,
  documented on `ProviderCapabilities`, and true for Proton, OneDrive and Google. Still read by
  nothing until T1/T3 use it.

---

## 3. T2 — "Copy to another drive" (one-time)

*As built: see the T2 entry in Status. The tree walk ended up as a depth-first recursion in
`DriveCopier`, not `RemoteTreeWalker`, and existing destination folders are reused.*

A browser action on a selection: choose a destination account (any other signed-in provider) and
folder. Walk the source tree with `RemoteTreeWalker`, create destination folders top-down
(`CreateFolderAsync`), relay files folder by folder through T1, and report per-file results in the
transfer console, with a final summary (copied / skipped with reason / failed).

- Conflict choice up front, reusing `UploadConflictStrategy`: skip existing (the default, which
  makes a re-run a cheap resume), replace, or rename.
- No state is kept after the job. A re-run with "skip existing" is the resume mechanism. Into
  Proton even "replace" is cheap for unchanged files (A4), but it still re-downloads from the
  source.
- **Wording to translate first.** `RelayFileResult.Error` holds either the provider's own text or
  one of four English sentences `CloudFileRelay` writes itself (no file arrived, source hash
  mismatch, not at the destination, destination copy differs). Before T2 shows them, those four
  become `StringKeys` with en/es/it text, and `RelaySkipReason` gets a message per value.
- MVVM per the `add-feature` skill: a view model with a constructor-injected relay, `AsyncCommand`
  with `onError`, and cancellation.

---

## 4. T3 — Persistent drive-to-drive pairs

### 4.1 Scope

**One-way only**: source → destination, with the existing `MirrorDeletes` meaning (true = mirror,
deletes go to the destination's trash; false = additive). Runs on a schedule while the app is open
and **both** accounts are signed in. Two-way remote↔remote is out of scope (§7).

### 4.2 State

Today's sync state is per account (`SyncStateStore` inside one `AccountSyncContext`); a
drive-to-drive pair spans two accounts, so it gets its own tables in `cache.db`
(`DriveDatabaseMigrations`):

- `RelayPair`: id, source account key + path, destination account key + path, `MirrorDeletes`,
  enabled/paused, last run, last status/error.
- `RelayState` per relative path: the **source fingerprint** (node id, size, modified time, hash in
  the source's algorithm) and the **destination fingerprint** (node id, size, hash in the
  destination's algorithm), both recorded when the relay succeeded.

### 4.3 Reconciling

Each side is compared only against its own baseline:

- **Source changed** = source fingerprint ≠ source baseline (same algorithm, so the hash comparison
  is exact) → relay again.
- **Destination changed by someone else** = destination fingerprint ≠ destination baseline →
  raise a conflict, don't overwrite (the meaning of `ConflictReason.ForeignDestinationFile`, which
  already exists).
- **New at the source** → relay. **Gone from the source** and `MirrorDeletes` → trash at the
  destination.
- **First run with files already at the destination and no baseline**: equal size *and* the
  destination's hash matching a hash computed from the staged source → adopt it into the baseline
  without uploading. That still costs one download per file. The cheaper size + modified time
  adoption is allowed only when the destination keeps modified times (A5 fixed).

`SyncReconciler.ReconcileOneWay` already has the one-way decision table, but its inputs are one
fingerprint per side and one baseline. Whether to generalize it to take a per-side baseline, or to
write a small `RelayReconciler` that reuses `NodeFingerprintComparer`, is a `refactor-judgment`
call to make when T3 starts. Two copies of the decision table would be the wrong outcome.

**Decided at T3a: a separate `RelayReconciler`.** On a closer look the two tables are not copies.
`ReconcileOneWay` decides "changed" by comparing the source with the destination directly
(`IsChanged(source, destination)`), which across providers compares two hash algorithms and falls
back to size and time; here each side is compared with its own baseline, and source meets
destination only to adopt an untracked pair. Bending the local-sync table to do both would put a
mode switch inside the engine that deletes user files, for a feature that had no users yet. What is
genuinely shared is reused: `NodeFingerprintComparer`, `NodeFingerprint`, the band ordering idea,
and (T3b) `RemoteScanner` for both sides.

**As built** (`RelayReconciler`'s class doc carries the same table):

| source · destination · baseline | decision |
|---|---|
| file · none · any | relay. A destination copy deleted by hand is restored: the destination is a mirror |
| file · file · none | equal by size and modified time → adopt (record, transfer nothing); otherwise conflict, foreign file |
| file · file · row | destination changed → conflict (even if the source changed too); else source changed → relay over it; else nothing |
| none · file · row | mirroring: destination unchanged → trash it, changed → conflict; not mirroring → forget the row |
| none · file · none | nothing: not this pair's file |
| none · none · row | forget the row |
| folder · none · any | create it (shallowest first) |
| folder · folder · none | adopt |
| none · folder · row | mirroring: trash the folder whole and forget the rows under it, unless it holds something the pair didn't put there or a changed copy (then one conflict, and the pair's own unchanged files in it are trashed one by one); not mirroring → forget the row |
| folder against file at one path | conflict, foreign file |

Order: create folders, relay files, trash deepest first, then baseline-only rows.

### 4.4 Scanning and scheduling

- Source: `IDeltaSource` when present (OneDrive, Google), otherwise a full walk (Proton; its scan
  duration sets the interval, as in PLAN-LOCAL-SYNC #11b).
- Destination: same, and only to confirm and to detect outside changes.
- Runs only when both providers are authenticated; otherwise the pair shows "waiting for sign-in"
  for the missing one.

---

## 5. T4 — Streaming relay (optional)

*Not built: see the T4 entry in Status for the measurement that decided it.*

An optional capability, `IStreamingDriveOperations` (open a read stream for a file; upload from a
stream of known length), implemented by OneDrive and Google, which are HTTP on both sides. When
both ends support it, `CloudFileRelay` pipes source to destination with no staging, and hashes on
the fly with an incremental hasher (QuickXor already is one). Any pair with Proton on either side
keeps staging (A1). Do this only if T2/T3 profiling shows staging is the bottleneck; on a home
connection it usually won't be.

---

## 6. T5 — Headless runner

The realistic version of "run it on a server": the same engine, no UI, on a machine the user
controls (home server, NAS, small VPS), as a systemd service.

1. Split `Services/` and `Models/` into a `MyPersonalDrive.Core` library that the Avalonia app
   and a new console host both reference. The non-negotiables stay: Native AOT, JSON source
   generation in `AppJsonContext`, no reflection.
2. The console host reads the same settings and `cache.db`, runs the enabled `RelayPair`s on
   their schedule, and logs to the journal.
3. Sign-in on a machine with no screen: the Proton CLI's own `auth login` run once in a terminal
   on that machine; OneDrive and Google either copy their token stores from the desktop or add an
   OAuth device-code flow (a `provider-auth` change; the desktop app uses loopback PKCE today).
4. Expired sessions surface as a failed pair status, not a silent stop. A way to notify about it
   (mail, a webhook) is T5's own follow-up.

---

## 7. Explicitly out of scope

- **Two-way remote↔remote sync.** Two remote sides, neither with a filesystem watcher, three hash
  algorithms, and deletes that propagate: this is where data loss lives. Revisit only after T3
  has been in real use.
- **A hosted, multi-user service.** It would hold refresh tokens to every user's drives, and
  would decrypt Proton data on infrastructure the user doesn't control (§0.4).
- **Converting Google-native or Proton Docs/Sheets files** (e.g. to `.docx`/`.xlsx`). Skipped and
  reported.
- **Server-to-server copy between providers.** No provider offers it to another provider.
  `SupportsServerSideCopy` is within one provider only.
- **Sharing, permissions, versions and trash contents.** Only the current content of each file and
  the folder structure are relayed.

## 8. Risks

| Risk | Mitigation |
|---|---|
| A relay silently uploads corrupt or empty data | Verify the download (§2.2 step 3) and the upload (step 7); skip remote-only documents before downloading (A7) |
| Staging fills the disk | Free-space check before the job; bounded batch size × concurrency; startup cleanup (§2.4) |
| A long migration is interrupted | T2 re-run with "skip existing" resumes; T3 resumes from its baseline |
| Proton's stale listing cache (#16) hides a just-uploaded file and the relay uploads it again | Invalidate the remote view before confirming; into Proton an identical re-upload is skipped anyway (A4) |
| Rate limits or quota during a sustained relay | Unverified (#13). Classify into `DriveErrorKind` per provider and back off through `SyncRetryPolicy` |

---

## Appendix A — T0 evidence (2026-11-30)

Proton side: `/home/ramiro/Apps/proton-drive`, `cli-drive@0.9.0+75612299` /
`js@0.22.2+75612299`, real account. The probe folder `/my-files/mpd-t0-probe-20261130` was created
for this, then trashed and permanently deleted. CLI-level findings are also recorded in
[PLAN-LOCAL-SYNC.md Appendix A #17](PLAN-LOCAL-SYNC.md#17--relay-relevant-behavior-of-cli-drive-090-new-finding-2026-11-30).

**A1 — usage lines** (`filesystem download --help`, `filesystem upload --help`):

```
filesystem download [-f STRATEGY] [-d STRATEGY] path... localFolder
filesystem upload [-f STRATEGY] [-d STRATEGY] [-t] localPath... parentPath
```

No stdin/stdout form, no `-` placeholder. Download help also states "Proton Docs or Sheets will be
skipped"; upload help states "Files with the same content are automatically skipped."

**A2 — modified time on upload.** A 13-byte file stamped with `touch -m -d '2020-01-02T03:04:05Z'`
was uploaded; `filesystem list --json` then showed the top-level `modificationTime` as the upload
time, and `activeRevision.value.claimedModificationTime: "2020-01-02T03:04:05.000Z"`,
`claimedSize: 13`, `claimedDigests.sha1` present with `sha1Verified: false`. `DriveItem.ModifiedAt`
already comes from `claimedModificationTime`.

**A3 — modified time on download.** Downloading the same file gave a local modified time equal to
the download wall clock (`14:07:26 -0300`), not 2020.

**A4 — identical re-upload.** `filesystem upload -f replace -d merge probe.txt <folder>` a second
time: `Uploaded: 0 items (0 B)`, `Skipped: 1 items - probe.txt`, exit 0.

**A5 — code reading at first; verified live after the fix (2026-12-01).** `OneDriveOperations.UploadSmallAsync` sends a bare
`PUT …/content`, and `UploadChunkedAsync` sends `GraphUploadSessionItem { Name, ConflictBehavior }`,
with no `fileSystemInfo` in either. `GoogleDriveOperations` sets
`ModifiedTime = fileInfo.LastWriteTimeUtc` on upload. `ProviderCapabilities.CanSetRemoteModificationTime`
has no reader anywhere in `src/`. After the fix, `RealOneDriveModifiedTimeTests` (gated; reuses a
signed-in token store through `MYPERSONALDRIVE_ONEDRIVE_TOKEN_DIR`) uploaded a 19-byte and a
5 MiB file stamped `2020-01-02T03:04:05.678Z`; both listed back as `2020-01-02T03:04:05Z`. The
first run failed on the 5 MiB file with 400 `invalidRequest` from `createUploadSession`, which
direct requests narrowed to property order: `name` before `@microsoft.graph.conflictBehavior` is
rejected, the reverse is accepted (PLAN-CLOUD-PROVIDERS.md Appendix A #7).

**A6 — timings.** Serial, cold: `upload` of 13 B, 4.1 s real; `download` of 13 B, 6.5 s real.
Consistent with PLAN-LOCAL-SYNC #11a's start-up cost. `ProtonDriveCliExecutor` already gives each
process its own `XDG_CACHE_HOME`, which #16 measured at 0 failures in 64 calls, 8-way.

**A7 — a Proton Sheet in `/my-files`:** `type: "file"`, `mediaType: "application/vnd.proton.sheet"`,
and a bare `activeRevision` with `storageSize: 0`, `claimedDigests: { sha1Verified: false }` and no
`claimedSize` or `claimedModificationTime`. (Corrected 2026-12-01; the first capture script read
only the wrapped `{ ok, value }` form and reported the revision as absent.) `filesystem download -f skip -d merge <sheet> <folder>` printed
`Downloaded: 0 items (0 B)`, `Skipped: 1 items - <name> (<uid>)`, exit 0, and wrote nothing. At the
time, the app had no reference to `vnd.proton` and never set `IsRemoteOnlyDocument` for Proton
nodes; B11 fixed that.

**A9 — partial failures in a Proton batch** (cli-drive 0.9.0, throwaway folder
`/my-files/mpd-batch-probe-20261201`, then trashed and permanently deleted). Paths below are
shortened; full output in PLAN-LOCAL-SYNC.md Appendix A #18.

- `upload a.txt missing.txt b.txt <folder>` → exit 1, `Uploaded: 0 items (0 B)`, then an
  `ENOENT … lstat '…/missing.txt'` crash dump from `enqueueLocalPath` on stdout and the
  `=====` banner on stderr. Neither good file uploaded.
- `upload d.txt locked.txt e.txt <folder>` (`locked.txt` mode 000) → exit 1, stdout
  `Uploaded: 2 items (14 B)`, `Failed: 1 items`, `- locked.txt: Error: EACCES: permission denied,
  open '…'`; stderr `1 item(s) failed to upload`.
- `upload --json d.txt locked.txt <folder>` → exit 1, stdout
  `{"transferredItems":0,"transferredBytes":0,"skippedItems":1,"failedItems":1,"failures":[{"name":"locked.txt","error":"Error: EACCES: …"}]}`
  (`d.txt` was skipped as identical, A4). `--json` before the command group is rejected
  (`Command not found: --json filesystem`).
- `download d.txt nope.txt e.txt <localFolder>`, with and without `--json` → exit 1, nothing
  downloaded, stderr `Node not found: nope.txt`.

**A8 — names.** Eight local files named `a:b.txt`, `q?.txt`, `star*.txt`, `lt<gt>.txt`,
`pipe|.txt`, `quote".txt`, `trail.`, `back\slash.txt` were uploaded as a folder; all came back from
`list --json` with their names unchanged. OneDrive's and Google's rules come from
`OneDrivePathSyntax` and `GoogleDrivePathSyntax` (which document their own verification status).
