# Technical Plan — Paying Down the Technical Debt

> Remediation plan for the items listed in
> [ARCHITECTURE.md §9](ARCHITECTURE.md#9-technical-debt--known-risks).
> Companion to [PLAN-LOCAL-SYNC.md](archive/PLAN-LOCAL-SYNC.md), whose phase F0.5 is a subset of this
> document (see §7 for the mapping).

## Status

- [x] **B0 — Crash-proofing.** `AsyncCommand` now catches and routes exceptions instead of
      letting `async void` crash the process; `Program.cs` has last-resort handlers writing to
      `crash.log`; `AppSettingsService.Load()` quarantines a corrupt `settings.json` instead of
      throwing; `DownloadActivityAsync`'s file write is guarded. C1, C2, C3 (§1) no longer crash.
- [x] **B1 — CLI boundary.** `CliException`/`CliErrorKind`/`CliErrorClassifier` added; the
      ViewModel switches on `Kind` instead of message substrings; `IProtonDriveCliExecutor`
      takes `IReadOnlyList<string>` via `ArgumentList` (the hand-rolled `Quote()` is gone); a
      configurable per-call timeout was added (infinite for `auth login`).
- [x] **B2.1 / B2.2 — Parser correctness.** The empty-vs-unparseable bug is fixed: JSON parsing
      now returns a three-way `Parsed`/`NotJson`/`Malformed` outcome, an empty folder renders as
      empty, and an unrecognized-but-valid JSON shape throws instead of silently returning
      nothing. The text-fallback parser now raises a `ListingParseWarning` (shown in the
      activity console) and can be turned into a hard error via the new
      `AppSettings.StrictListingParsing` flag.
- [ ] **B2.3 / B2.4** (typed `ModifiedAt`, dropping alias guessing) — held, pending
      [PLAN-LOCAL-SYNC.md F0](archive/PLAN-LOCAL-SYNC.md#2-phase-0--cli-investigation-blocking-half-a-day)
      as planned in §4.
- [x] **B3 — Test foundation (partial).** `tests/MyPersonalDrive.Tests` added (xUnit,
      `FakeCliExecutor`), 37 tests covering listing parsing (every outcome + the empty-folder
      regression), command/argument construction, `CliErrorClassifier`, `AsyncCommand`'s
      exception routing, and `AppSettingsService`'s corrupt-file handling. Run with
      `scripts/run-tests.sh`. Not yet covered: `DriveCacheService`, `PathMapper`-equivalent
      (doesn't exist until sync work starts).
- [ ] **B4 (persistence/state), B5 (async lifecycle), B6 (observability)** — not started.
- [ ] **B6.6** — the local pane's `DeleteSelectedAsync` reports its result and then refreshes,
      and the refresh clears the message it just set. Found while adding the PDF merge action;
      see §8.
- [ ] **B6.7** — `KeyboardTests` fails ~8% of runs as it stands, and roughly 33% once any further
      window-showing test joins the assembly, which closes the UI test project to new coverage.
      Measured while adding the PDF merge action; see §8. Depends on B5.
- [ ] **B6.3** — the sync preview/conflict dialogs name Proton Drive whichever provider is
      syncing. Found during [PLAN-I18N.md](archive/PLAN-I18N.md) L4; see §8.
- [ ] **B6.8** — four view models still build item counts from Spanish literals ("1 elemento",
      "3 elementos seleccionados"), so an English or Italian interface shows Spanish in the folder
      metrics, the local pane's selection summary and the transfer queue. Found during
      [PLAN-UX-ROUND-6.md](archive/PLAN-UX-ROUND-6.md) review; see §8.
- [ ] **B6.9** — a manual upload of several files to Proton is one queue item and one CLI call, so
      one unreadable file shows the whole batch as Failed although the rest uploaded, and one file
      deleted before its turn uploads none of them. Found while verifying
      [PLAN-CLOUD-TRANSFER.md](archive/PLAN-CLOUD-TRANSFER.md) A9; see §8.
- [x] **B6.5** — done. `ILocalizedError` lets an exception carry an English `Message` for the
      console and crash log *and* a translatable `Detail` for the screen; every one of the 62
      Spanish literals left in `Services/` is gone. See §8.
- [x] **B6.4** — folded into `ByteSize.Format` during [PLAN-I18N.md](archive/PLAN-I18N.md) L8, which
      also moved `ByteSize` from invariant to the interface language's culture.
- [ ] **B3.1** — `FakeCliExecutor.Calls` is a bare `List<T>` read while a fire-and-forget refresh
      may still be appending to it. Seen three times in about twenty runs during
      [PLAN-UX-ROUND-3.md](archive/PLAN-UX-ROUND-3.md) and round 4, never captured by name; see §5.
- [x] **Round 4's open items** — closed. Y2 and Y3 (Round 5's W1 and W2) were fixed after those
      plans were last updated, without their checkboxes being ticked: the quota gauge comes from
      `IStorageUsageSource` and never shows a per-provider constant (`MainWindowViewModel.QuotaDisplay`),
      and the recovery button needs a known remedy (`StatusSurface.HasAction`/`HasRemedy`). Y4, Y6
      and Y7 were done in Round 4 itself. The one gap left, Shift+F10, is B7.1.
- [ ] **B7 — Carried over from archived plans** (2026-12-04). The finished plans moved to
      `docs/archive/`, and what each still had open moved here. See §13.
  - [ ] **B7.1** — Shift+F10 opening the context menu is still untested (Round 4 Y4, Round 5 W3).
  - [ ] **B7.2** — *Optional.* What is left of `MainWindowViewModel` (Round 5 W6).
  - [ ] **B7.3** — Round 6's Wave 4 verification (Q1–Q5) was never ticked.
  - [ ] **B7.4** — Round 6's follow-ups: B-X1 to B-X9 and C11b.
  - [ ] **B7.5** — Round 6's dead view-model members and 11 unused string keys.
  - [ ] **B7.6** — Thumbnails T6: live verification of both thumbnail endpoints.
  - [ ] **B7.7** — Cloud transfer T5: the headless runner.

---

## 0. Executive summary

The twelve items in §9 are not twelve independent tasks. They cluster into **six batches**, and
the ordering between them is driven by one observation made while writing this plan:

> **Three of the debt items compose into reachable crashes that exist in the code today.**
> They are not hypothetical. §1 documents them, with the call chains.

So the sequencing is not "highest debt first" but:

1. **B0 — Stop the crashes** (half a day). Cheap, no behavior change, immediately valuable.
2. **B1 — Fix the CLI boundary** (2 d). Typed errors, safe argument passing, timeouts.
   Everything else depends on this seam being sound.
3. **B2 — Fix the parser** (1.5 d). Contains the one bug that becomes *destructive* the moment
   sync exists.
4. **B3 — Test foundation** (1 d). Deliberately after B1/B2, so the first tests are written
   against interfaces worth keeping.
5. **B4 — Persistence & state** (1.5 d). Schema versioning, cache staleness, real auth check.
6. **B5 — Async lifecycle** (1 d) and **B6 — Observability** (1 d).
7. **B7 — Product gaps** (§6): not debt, deferred features. Separately scoped.

**Total for B0–B6: ~8.5 days.** B0+B1+B2 (~4 days) removes every crash and every
correctness risk; the rest is quality of life.

A note on what this plan deliberately does *not* do: it does not rewrite
`MainWindowViewModel`, does not introduce a DI container, and does not restructure the View.
Those are worth doing, but they are churn without a forcing function. The forcing function
arrives with the sync feature ([PLAN-LOCAL-SYNC.md §8](archive/PLAN-LOCAL-SYNC.md)); until then, the
950-line VM is ugly but not dangerous.

---

## 1. Reachable crashes found while writing this plan

The app has no global exception handler ([`Program.cs`](../src/MyPersonalDrive/Program.cs) is
14 lines with none), every `catch` in the ViewModel is `catch (InvalidOperationException)`, and
[`AsyncCommand.Execute`](../src/MyPersonalDrive/ViewModels/AsyncCommand.cs#L869) is
`async void`. Any exception that is *not* `InvalidOperationException` therefore terminates the
process silently.

Three such paths exist:

### C1 — Bad CLI path crashes the app (TD-7 + type mismatch)

`CliPath` is `Mode=TwoWay` bound to a free-text `TextBox`, and `CanAuthenticate()` only checks
that the string is non-empty — not that the file exists.

```
User types a nonexistent path → clicks 🔑
  → AuthenticateAsync()                    catch (InvalidOperationException)
  → ProtonDriveService.AuthenticateAsync()
  → ProtonDriveCliExecutor.ExecuteAsync()
  → ProtonDriveCliLocator.Locate()         throws FileNotFoundException
                                           ↑ IOException, NOT InvalidOperationException
  → escapes every catch
  → AsyncCommand.Execute (async void)      → unhandled → process dies
```

### C2 — Corrupt `settings.json` crashes every action (TD-7 + TD-8)

`AppSettingsService.Load()` calls `JsonSerializer.Deserialize` with no error handling, and
`ProtonDriveCliLocator.Locate()` calls `Load()` **on every single command**. A truncated or
hand-edited settings file therefore turns *every* button in the app into a crash, with no
message and no way to recover from inside the app.

### C3 — Activity export crashes on an unwritable path (TD-7)

`DownloadActivityAsync` calls `File.WriteAllTextAsync` with no try/catch. A read-only
destination or a full disk → `IOException` → same async-void death.

**These three are the justification for doing B0 first, before anything else.**

---

## 2. Batch B0 — Crash-proofing (0.5 d, no behavior change)

Goal: make it structurally impossible for an unhandled exception to kill the app, without yet
changing any error semantics.

### B0.1 — Make `AsyncCommand` safe

```csharp
public sealed class AsyncCommand : ICommand
{
    private readonly Func<Task> _execute;
    private readonly Func<bool>? _canExecute;
    private readonly Action<Exception>? _onError;   // new
    private bool _isExecuting;

    public async void Execute(object? parameter)
    {
        if (!CanExecute(parameter)) return;
        _isExecuting = true;
        RaiseCanExecuteChanged();
        try
        {
            await _execute();
        }
        catch (OperationCanceledException)
        {
            // expected on navigation; swallow
        }
        catch (Exception ex)
        {
            _onError?.Invoke(ex);   // never let it escape an async void
        }
        finally
        {
            _isExecuting = false;
            RaiseCanExecuteChanged();
        }
    }
}
```

The VM passes a single `HandleUnexpectedError` that sets `StatusMessage` + `IsWarning` and
writes to the activity log. `_onError` is optional so existing call sites keep compiling; a
follow-up pass wires it everywhere.

### B0.2 — Last-resort handlers in `Program.cs`

```csharp
public static void Main(string[] args)
{
    AppDomain.CurrentDomain.UnhandledException += (_, e) => CrashLog.Write(e.ExceptionObject);
    TaskScheduler.UnobservedTaskException += (_, e) => { CrashLog.Write(e.Exception); e.SetObserved(); };
    BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
}
```

`CrashLog.Write` appends to `<BaseFolder>/crash.log` with a timestamp. This is the minimum
viable version of TD-9 and costs ~20 lines; the full logging story is B6.

`UnobservedTaskException` matters specifically because of the five `_ = RefreshAsync()`
fire-and-forget calls (TD-6) — today a failure in any of them is invisible.

### B0.3 — Harden `AppSettingsService.Load()`

Wrap the deserialize in a try/catch for `JsonException`/`IOException`. On failure: rename the
bad file to `settings.json.corrupt-<timestamp>`, return defaults, and surface a warning. This
alone kills C2.

### B0.4 — Guard the two unprotected IO call sites

`DownloadActivityAsync` (C3) and `AppSettingsService.Save()` get try/catch with a status message.

**Exit criteria for B0**: manually verify C1, C2 and C3 produce a status-bar message instead of
a dead process.

---

## 3. Batch B1 — The CLI boundary (2 d) · TD-3, TD-5, and the root of TD-7

This is the seam everything else hangs off. Three changes, all in `Services/`.

### B1.1 — `CliException` with structured data (TD-3)

```csharp
public class CliException : InvalidOperationException   // inherits, so existing catches still work
{
    public CliException(string commandText, int exitCode, string stdout, string stderr, string message)
        : base(message) { … }

    public string CommandText { get; }
    public int ExitCode { get; }
    public string Stdout { get; }
    public string Stderr { get; }
    public CliErrorKind Kind { get; init; } = CliErrorKind.Unknown;
}

public enum CliErrorKind { Unknown, NotAuthenticated, NotFound, AlreadyExists, Quota,
                           Network, Timeout, PermissionDenied, InvalidArgument }
```

Inheriting from `InvalidOperationException` is deliberate: all fifteen existing `catch` clauses
keep working unchanged, so this lands as a pure addition and can be adopted incrementally.

### B1.2 — `CliErrorClassifier`, isolated in one file (TD-3)

The substring matching does not disappear yet — the CLI gives us nothing better until
[PLAN-LOCAL-SYNC.md §2 F0 #10](archive/PLAN-LOCAL-SYNC.md#2-phase-0--cli-investigation-blocking-half-a-day)
is answered. What changes is that it stops being scattered across `HandleLoadError` and
`FormatCliError` in the ViewModel and becomes a single, unit-testable class:

```csharp
internal static class CliErrorClassifier
{
    public static CliErrorKind Classify(int exitCode, string stderr, string stdout) { … }
}
```

The ViewModel then switches on `CliErrorKind`, never on message text. The day the CLI provides
real exit codes, one file changes. `FormatCliError`'s pseudo-path hack (passing `"auth login"`
as a `path` argument to select an error message) goes away with it.

### B1.3 — `ArgumentList` instead of string concatenation (TD-5)

Today arguments are built as one string with hand-rolled quoting
(`Quote(v) => $"\"{v.Replace("\"", "\\\"")}\""`), and `LoadFolderAsync` doesn't even use
`Quote` — it interpolates the quotes inline. .NET's own escaping rules for the `Arguments`
string are Windows-shaped and do not round-trip reliably for names containing `"`, `\`, or
trailing backslashes.

The fix is to stop building a string at all:

```csharp
Task<string> ExecuteAsync(IReadOnlyList<string> arguments, CancellationToken ct = default);
```

populating `ProcessStartInfo.ArgumentList`, which .NET escapes correctly per platform.
`ProtonDriveService` changes from

```csharp
_executor.ExecuteAsync($"filesystem download {Quote(path)} {Quote(localFolder)}", ct)
```

to

```csharp
_executor.ExecuteAsync(["filesystem", "download", path, localFolder], ct)
```

`Quote` is deleted. The `commandText` used for the console display is derived from the list for
presentation only — it never feeds back into execution. This removes a whole class of bug with
filenames containing quotes and, incidentally, any argument-injection concern.

> This is a breaking change to `IProtonDriveCliExecutor`, which is exactly why it should happen
> **before** B3 writes tests against that interface, and before the sync engine adds a second
> consumer of it.

### B1.4 — Timeout

Add a per-call timeout (default 120 s, configurable; effectively infinite for `auth login`,
which waits on a browser round-trip) via a linked `CancellationTokenSource`. On expiry, throw
`CliException` with `Kind = Timeout`. Today a hung CLI process hangs that operation forever with
`IsLoading` stuck true.

---

## 4. Batch B2 — Parsing correctness (1.5 d) · TD-2, TD-4

### B2.1 — The empty-vs-unparseable bug (TD-4) — **highest-severity item in this document**

[`TryParseJsonListing`](../src/MyPersonalDrive/Services/ProtonDriveService.cs#L696) returns
`false` when it successfully parses JSON containing zero entries, which sends valid JSON to
`ParseTextListing`, whose emoji-and-last-space heuristic produces garbage rows from JSON
punctuation.

Today this is cosmetic: a wrong-looking listing that a refresh fixes. **Under
[PLAN-LOCAL-SYNC.md](archive/PLAN-LOCAL-SYNC.md) it becomes destructive** — the reconciler reads
"folder is empty" as "everything was deleted remotely" and, in `TwoWay` or `LocalToRemote`,
happily propagates the deletion. This item must be closed before any sync code is written.

The fix is to make the three outcomes distinct instead of collapsing them into `bool`:

```csharp
private enum ListingParseOutcome { Parsed, NotJson, Malformed }

private static ListingParseOutcome TryParseJsonListing(
    string output, string parentPath, out IReadOnlyList<DriveItem> items);
```

- Valid JSON with a recognized container → `Parsed`, even with zero items.
- Not JSON at all (`JsonException` on the very first token) → `NotJson`, fall back to text.
- Valid JSON whose shape we don't recognize → `Malformed`, **throw**. Silently returning an
  empty listing for an unrecognized response shape is the failure mode that loses data.

### B2.2 — Retire the text parser to a fallback of last resort (TD-2)

`ParseTextListing` splits on the last space and looks for a `🗂` emoji; any folder or file whose
name contains a space is parsed incorrectly. Since `--json` is always passed, this path should
be unreachable in practice.

- Keep it, but log at `Warning` when it is used, with the first line of the offending output.
- Add a settings flag `StrictListingParsing` (default **on** after F0 confirms the JSON shape)
  that turns the fallback into a hard error.
- If F0 confirms `--json` is reliable, delete it in a follow-up.

### B2.3 — Type `ModifiedAt` properly (TD-2)

`DriveItem.ModifiedAt` is `string?` carrying whatever the CLI emitted. It is displayed raw and
is uncomparable, which blocks sync change-detection entirely.

```csharp
public sealed record DriveItem(
    string Path, string Name, bool IsFolder,
    long? Size = null,
    DateTimeOffset? ModifiedAt = null,     // was string?
    string? Owner = null,
    bool IsShared = false,
    string? NodeId = null);                // if F0 #3 finds one
```

Parse with `DateTimeOffset.TryParse(…, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)`;
on failure keep `null` and log once per session rather than throwing.

Ripples: `DriveNodeViewModel.ModifiedText` formats for display; `SelectedModified` likewise;
the `DriveItems.ModifiedAt` column becomes ISO-8601 UTC, which needs the migration from B4.1.

**Depends on F0 #1/#2** — do not guess the field names a second time. If F0 hasn't run, do B2.1
and B2.2 now and hold B2.3.

### B2.4 — Bonus: drop the alias guessing

Once F0 #1 documents the real field names, collapse
`ReadString(entry, "modifiedAt", "updatedAt", "lastModified")` down to the actual field, and
make an unexpected shape an error rather than a silent `null`. Alias-tolerant reading was a
reasonable hedge while the format was unknown; once it's known, it hides breakage.

---

## 5. Batch B3 — Test foundation (1 d) · TD-1

Deliberately sequenced *after* B1/B2 so the first tests target interfaces that are already the
right shape.

```
tests/MyPersonalDrive.Tests/
  MyPersonalDrive.Tests.csproj        # xUnit, targets net10.0, references the app project
  Fakes/FakeCliExecutor.cs            # records IReadOnlyList<string> calls, returns canned output
  Services/ProtonDriveServiceTests.cs # command construction + listing parsing
  Services/CliErrorClassifierTests.cs
  Services/DriveCacheServiceTests.cs  # against a temp-file SQLite db
  Services/AppSettingsServiceTests.cs # incl. the corrupt-file path from B0.3
  ViewModels/AsyncCommandTests.cs     # incl. "throwing task does not escape"
```

Two notes:

- **`IsAotCompatible` does not apply to the test project.** Tests run on the JIT runtime;
  xUnit's reflection is fine there. Only the app assembly must stay AOT-clean.
- `FakeCliExecutor` is the highest-leverage object in the repo. `IProtonDriveCliExecutor`
  already exists and is already the exact seam needed — the interface was well chosen; it just
  never got used for this.

Priority coverage, in order: listing parsing (every JSON shape variant + the three outcomes from
B2.1) → command construction (assert the argument *list*, which is why B1.3 comes first) → error
classification → cache upsert/delete-subtree semantics.

Target: ~60 tests, all offline, no CLI and no network. Add `dotnet test` to
`scripts/` and to any future CI.

---

### B3.1 — `FakeCliExecutor.Calls` is read while a background refresh may still be writing it

**Where.** `tests/MyPersonalDrive.Tests/Fakes/FakeCliExecutor.cs:19` — `public List<RecordedCall>
Calls { get; } = [];`, appended at `:58` from whichever thread ran the command.

**What goes wrong.** Several view-model actions end with a fire-and-forget refresh — trash, upload
and rename all do — so the refresh's own CLI call can still be running when the test's assertions
start. `Assert.Contains(executor.Calls, …)` then enumerates a `List<T>` another thread is adding
to, which either throws `InvalidOperationException` ("collection was modified") or reads a
half-published list.

Observed three times in about twenty suite runs. The first was on
`MainWindowMultiSelectTests.TrashSelectedCommand_AsksOnceWhenTheSelectionIncludesAFolder_ThenTrashesEveryItem`
(2026-09-06); the second, later the same day, was not captured by name — the run output was being
grepped for its summary line only, which is a lesson about how to watch for this one. Both times
the suite passed three or four full runs immediately afterwards, and the named test passes in
isolation, which is the signature of a race rather than a broken assertion. No failure message was
captured either time, so the mechanism above is inferred from the shape of the code and is **not
confirmed**.

**Why it wasn't fixed here.** It is test infrastructure, and the round it surfaced in was UX work
with an unrelated diff. Both plausible fixes are more than a line: make `Calls` a
`ConcurrentBag`/lock-guarded list (changes every assertion that indexes it), or give the fake a way
to await its outstanding commands so tests can join the background refresh before asserting. The
second is better — it removes the race instead of hiding it — and it wants doing once, for every
test, rather than at one call site.

**What it blocks.** Nothing, but it will keep costing a random red run in CI, which is how test
suites lose their authority.

### B3.2 — `RemovingOneOfTwoSharingPairs_ClearsTheFlagOnTheSurvivor` fails in isolation — **done**

**Fixed** while landing docs/archive/PLAN-SYNC-VISIBILITY.md S6, because the extra work that change put on
the same path made the race lose far more often. `SyncPanelViewModel` now keeps the fire-and-forget
recompute's task in `PendingSharedFolderFlagRefresh` (internal, read-only) and the test awaits it.
Production behaviour is unchanged: the removal still does not wait on the recompute — the task is
merely observable now. The original write-up follows.



**Where.** `tests/MyPersonalDrive.Tests/ViewModels/SyncSharedLocalFolderTests.cs:147`, against
`ViewModels.Sync.SyncPanelViewModel.RemovePairViewModel`, which recomputes
`SyncPair.SharesLocalFolder` through a deliberately fire-and-forget
`RefreshSharedLocalFolderFlagsSafelyAsync()`.

**What goes wrong.** The test awaits `RemoveCommand` and then reads the store, but the recompute it
is asserting on was never awaited. Run with the rest of the suite it usually wins the race; run on
its own (`--filter "FullyQualifiedName~RemovingOneOfTwoSharingPairs"`) it fails every time, with
`SharesLocalFolder` still `true`. Confirmed on `main` at `294027d`, before and independently of the
sync-visibility work — reproduced three times in a row, and the sibling
`WithThreePairsSharing_RemovingOneLeavesTheOtherTwoMarked` passes because it asserts the value the
stale row already has.

**Why it wasn't fixed here.** The fix is a seam, not an assertion tweak: the panel needs a way for a
test to await its outstanding background work (the same thing B3.1 wants for `FakeCliExecutor`), or
`RemovePairViewModel` needs to expose the refresh task. Changing the production method to await
inline would change real behavior — the comment there explains why the removal must not be held up
by the flag recompute.

**What it blocks.** Nothing, but it is a guaranteed red whenever someone runs that one test alone,
which is exactly what someone touching shared-folder behavior would do first.

### B3.3 — `KeyboardTests.TheKeyboardMapDoesWhatItClaims` fails about once in eight full runs

**Where.** `tests/MyPersonalDrive.UiTests/KeyboardTests.cs`, which derives from
`WindowLayoutTests` and therefore re-runs every one of that class's tests in its own fixture,
sharing one Avalonia headless dispatcher across all of them.

**What goes wrong.** One failure in eight consecutive `scripts/run-tests.sh` runs; the same test
passes 7/7 when the UI project is run on its own, and 3/3 when run alone. The class doc on
`WindowLayoutTests` already names the mechanism: a window keeps posting fire-and-forget refreshes
to the shared dispatcher after its own test ends, and the next test's `RunJobs` pump runs them.
`Dispose` closing the window was enough to hold the line until now.

Noticed while adding the two compact-view tests (docs/archive/PLAN-COMPACT-VIEW.md §4), which almost
certainly raised the odds rather than caused the problem: they are two more windows on the shared
dispatcher, and compact mode additionally flips `SizeToContent` and `Topmost` on one of them. They
are not, however, what makes the mechanism possible.

**Why it wasn't fixed here.** The real fix is the seam B3.1 and B3.2 both ask for — a way for a
test to await a view model's outstanding background work — applied to the window this time. The
cheap alternatives are worse: stopping `KeyboardTests` from inheriting the layout tests removes
six duplicate runs but not the shared dispatcher, and a retry attribute hides it.

**What it blocks.** Nothing yet, but it is a red build roughly every eighth run for a reason
unrelated to whatever is being changed, which is how a suite stops being trusted.

## 6. Batch B4 — Persistence and state (1.5 d) · TD-8

### B4.1 — Schema versioning (prerequisite for everything that touches the DB)

```csharp
// DriveCacheService
private static readonly Migration[] Migrations = [
    new(1, Sql.CreateDriveItems),       // formalizes today's implicit schema
    new(2, Sql.DriveItemsIsoDates),     // B2.3: rewrite ModifiedAt to ISO-8601 UTC
    // 3+ : the sync tables, from PLAN-LOCAL-SYNC.md §3.1
];
```

On open: read `PRAGMA user_version`, apply pending migrations in a single transaction, write the
new version. Existing users are at version 0 with the current schema, so migration 1 must be
written to be a no-op against it (`CREATE TABLE IF NOT EXISTS`) and simply stamps the version.

Also worth fixing here, spotted while reading `DriveCacheService`:

- **`SyncItemsAsync` calls `GetCachedItemsAsync` from inside an open write transaction**, which
  opens a *second* connection to the same file. That is a `SQLITE_BUSY` waiting to happen under
  any concurrency. Read the existing rows on the same connection, before `BeginTransaction`.
- Enable WAL (`PRAGMA journal_mode=WAL`) — the sync engine will read while the browser writes.
- Consider a single long-lived connection instead of open/close per operation.

### B4.2 — Cache staleness (TD-8)

Add `CachedAt TEXT` to `DriveItems` (migration 3). The cache-first render stays as-is, but:

- Entries older than a configurable TTL (default **24 h**) are not rendered from cache at all —
  show the loading state instead of stale data.
- The status message distinguishes "showing cached (2 min old)" from "showing cached (3 days old)."
- Add an explicit "clear cache" action, useful for support and for the corrupt-DB case.

### B4.3 — Real authentication check (TD-8)

`IsAuthenticated` is a locally persisted guess, so the app can start believing it is logged in
when the CLI session has expired, producing a confusing failure on the first listing.

Depends on F0: if a cheap `auth status`-style command exists, call it in `InitializeAsync` and
trust it. If not, treat the first `filesystem list` as the probe and derive the flag from
`CliErrorKind.NotAuthenticated` (which B1.2 makes reliable) instead of from a substring. Either
way `IsAuthenticated` stops being authoritative and becomes a cached hint.

### B4.4 — Cache the settings read

`ProtonDriveCliLocator.Locate()` reads and deserializes `settings.json` from disk on **every CLI
command**. Cache the value in `AppSettingsService` and invalidate on `Save()`. Trivial, and it
removes the per-command IO that made C2 so pervasive.

---

## 7. Batch B5 — Async lifecycle (1 d) · TD-6

### B5.1 — Scope the `CancellationTokenSource`

One `_cts` field currently covers all navigation, so any new load cancels any in-flight
operation, including unrelated ones. Replace with a small `OperationScope` helper holding one
CTS per logical concern (navigation, mutation, and later sync), and dispose them properly —
today the old CTS is never disposed.

### B5.2 — Give the five `_ = RefreshAsync()` calls a home

`_ = RefreshAsync()` after upload/create/rename/copy/trash means a failed refresh is invisible
and unobserved. Introduce:

```csharp
private void FireAndForget(Task task, string context) =>
    task.ContinueWith(t => Dispatcher.UIThread.Post(() =>
            HandleBackgroundFailure(context, t.Exception!)),
        TaskContinuationOptions.OnlyOnFaulted);
```

Combined with B0.2's `UnobservedTaskException` handler, background failures become visible
instead of silently swallowed.

### B5.3 — Fix the `IsLoading` race

`LoadFolderAsync`'s `finally` sets `IsLoading = false` guarded by `CurrentPath == path`, while
the fire-and-forget `FetchFromCliAndUpdateCacheAsync` sets it independently. With fast
navigation these interleave and the spinner can stick on or flicker off early. Make `IsLoading`
a counter (`BeginLoading()`/`EndLoading()` returning `IDisposable`) rather than a bool.

---

## 8. Batch B6 — Observability (1 d) · TD-9

### B6.1 — Real logging

Introduce a minimal `IAppLogger` writing to `<BaseFolder>/logs/app-<date>.log`, with rotation at
5 files / 5 MB. **Do not add Serilog or Microsoft.Extensions.Logging** — both are reflection-heavy
and would need AOT-specific configuration for a ~100-line need. A hand-rolled writer with a
`Channel<LogEntry>` and a background drain is enough, and stays trivially AOT-clean.

Log: every CLI command with its exit code and duration, every classified error, migrations
applied, cache hits/misses at debug level.

Redaction: paths and file names are personal data. Log full paths at debug level only; at info
level log the operation and the path *depth*, not the names.

### B6.2 — Fix the console's O(n²) append

`AppendCommandLine` rebuilds the entire 200-line buffer with `string.Join` **and** raises eight
`CanExecuteChanged` events **per output line**. During a large listing this is the app's hottest
path for no reason.

- Bind the console to an `ObservableCollection<string>` with an `ItemsControl`, or keep a
  `StringBuilder` and rebuild on a 100 ms timer.
- Move `RaiseCommandStates()` out of the per-line path — only `DownloadActivityCommand` and
  `ClearActivityCommand` depend on the line count, and only on the empty/non-empty transition.

### B6.3 — The sync dialogs name Proton Drive regardless of which provider is syncing

**Where:** `src/MyPersonalDrive/Views/MainWindow.axaml.cs` — `ShowPreviewAsync`,
`ShowConflictsAsync` and `DescribeReason`; the strings now live in
`Services/Localization/Locales/*.json` under `dialog.preview.*` and `dialog.conflicts.*`.

**What goes wrong:** the sync preview says "to Proton's trash" and "moved on Proton Drive to
follow this machine", the conflict picker offers "Keep the Proton Drive version", and every
`DescribeReason` sentence names Proton. Sync a OneDrive or Google Drive pair and the dialogs
still say Proton Drive — the user is told the wrong service is about to trash their files. This
predates the localization work (PLAN-CLOUD-PROVIDERS.md P7 made the app multi-provider without
revisiting these sentences); the sweep in [PLAN-I18N.md](archive/PLAN-I18N.md) L4 preserved the wording
verbatim rather than silently changing behaviour.

**Why it wasn't fixed here:** the fix is to plumb the pair's provider display name into
`ShowPreviewAsync`/`ShowConflictsAsync`/`DescribeReason` and make it a `{0}` in each string — a
signature change through the sync dialog call chain, which would have buried a mechanical string
sweep in a behavioural change. Cheap to do on its own, and cheaper now that each sentence is a
single key with a placeholder convention already in use.

**What it blocks:** nothing, but it should land before any further translation of those strings,
so a translator is not asked to translate the same sentence twice.

### B6.4 — `MainWindow.axaml.cs.FormatBytes` duplicates `Services/ByteSize`

**Where:** `src/MyPersonalDrive/Views/MainWindow.axaml.cs`, private static `FormatBytes`.

**What goes wrong:** a second byte formatter with its own thresholds and its own `:F1` format,
used only by the sync preview summary. It disagrees with `ByteSize.Format` — which the rest of
the interface uses — so the same size can render two ways in two places. It also formats through
the ambient culture with no explicit provider, which is exactly the hazard
[PLAN-I18N.md §10](archive/PLAN-I18N.md#10-l8--culture-aware-formatting-and-the-invariant-culture-audit)
is about now that the interface language moves `CurrentCulture`.

**Why it wasn't fixed here:** folding it into `ByteSize.Format` changes the text the preview
dialog shows, which is a visible change and wants its own before/after. It belongs with L8, which
is going over every formatting site anyway.

**Done** in L8. The preview dialog's sizes now come from `ByteSize.Format`, which also means they
follow the interface language rather than the machine's ambient culture. The thresholds differ
slightly from the deleted formatter's (binary steps throughout, and a GB step it lacked), so the
same file can render a different string than before — the intended before/after.

### B6.5 — Provider exception messages stay Spanish in an English interface

**Where:** 56 literals across 14 files — `Providers/OneDrive/*`, `Providers/GoogleDrive/*`,
`Providers/Proton/*`, `Providers/Generic/GenericCloudDriveProvider`, the three preview services,
and four `SyncExecutor` guard clauses. Every one is the `message` of a thrown exception; a scan
confirms none is anything else.

**What goes wrong:** the interface defaults to English ([PLAN-I18N.md](archive/PLAN-I18N.md)), and these
reach the user as the detail half of a localized frame — "Could not load /my-files/Docs: **No hay
una sesión de OneDrive guardada.**". An English-speaking user gets a Spanish sentence at exactly
the moment they most need to read one, and a future third language gets Spanish too.

**Why it wasn't fixed in L7:** these are exception messages, and localizing them properly means
giving `DriveException` an optional key plus arguments, then threading it through every `throw` and
every classifier. That is a change to the exception contract every provider implements, not a
string sweep — and L7 deliberately drew the line at "a service must not word an exception"
(PLAN-I18N.md §9.1). Half of them also quote a provider or CLI response, which must stay verbatim
either way.

**Shape of the fix**, when it is worth doing: add `LocalizedText? Detail` to `DriveException`
alongside `Message`; have each provider populate it for *its own* sentences (the ones that are not
quoting the remote); leave `Message` as the English/raw fallback for the console and crash log; and
have `MainWindowViewModel.FormatDriveError` prefer `Detail` when present. `DriveErrorPresenter`'s
kind→key table already exists and covers the generic cases, so a cheaper partial fix is to lead
with the kind's sentence and demote the raw message to a "details" line.

**What it blocks:** nothing functional. It should be settled before a third language ships, or that
translator will be asked to leave a quarter of what the user reads untranslated.

**Done.** The fix took the shape sketched above, generalised one step: rather than a field on
`DriveException` alone, an `ILocalizedError` interface that `DriveException`, `CliUpdateException`
and three thin wrapper types (`LocalizedIOException`, `LocalizedFileNotFoundException`,
`LocalizedInvalidOperationException`) implement. Subclassing rather than introducing a new
hierarchy is what keeps every existing `catch (IOException)` working.

`Exception.Message` is now English at all 62 sites — which is a *gain* for the console and the
crash log, since those were Spanish before and are meant to be stable and greppable. The
`Detail` is what the interface shows, through `exception.DescribeForUser()`. An exception with no
`Detail` still shows its `Message` verbatim, which is the §9 rule for a provider's own words.

`NoSourceFileCarriesASpanishSentence` is the regression guard: no source file outside
`Locales/` may carry a Spanish sentence. Verified to fail on an injected one.

---

### B6.7 — `KeyboardTests` is order-dependent, and that blocks adding UI tests

**Where:** `tests/MyPersonalDrive.UiTests/KeyboardTests.cs` — `TheKeyboardMapDoesWhatItClaims`
and its `ShowWithRows` helper.

**What goes wrong:** it fails intermittently with `Ctrl+A: selects every row (selected 0 of 0)` —
the listing it seeded is empty by the time the first key is pressed. Its own class comment
diagnoses the cause: a shown window keeps posting fire-and-forget refreshes to the shared
dispatcher after its test ends, and the next test's pump runs them. The mitigations already in
place (one window for the whole map, `_shown?.Close()` in the base class's `Dispose`) reduce it
but do not remove it.

**Measured**, 12 consecutive runs of the UI assembly each way, while adding the PDF merge feature:

| Assembly contents | Failures |
|---|---|
| As it is on `main` | 1 / 12 |
| Plus one more test that shows a window | 4 / 12 |

So it is already flaky at ~8% with no changes at all, and any test that shows another window
multiplies that. **This is the real cost: it makes the UI assembly effectively closed to new
tests.** The merge feature's button-visibility test — the only thing that can catch a compiled
binding pointed at the wrong view model, which passes every view-model test and renders as a blank
space — was written, verified to pass reliably on its own, and then dropped for this reason. These
were tried and did not fix it: seeding the fake CLI with listings, draining the dispatcher at the
end of the test, closing the window before draining, laying the window out without `Show()` (the
visual tree is not built at all then), and putting the new test in the existing class rather than
a new one.

**The likely fix** is to stop the leak at the source rather than pump harder: give
`MainWindowViewModel` a way to cancel its in-flight background refresh, and have
`WindowLayoutTests.Dispose` await it — B5.1/B5.2 already propose scoping the
`CancellationTokenSource` and giving the five `_ = RefreshAsync()` calls a home, which is the same
underlying problem seen from the app side rather than the test side.

**Why it wasn't fixed here:** the merge feature changes no file in the UI test assembly, and the
fix runs through `MainWindowViewModel`'s async lifecycle — B5's territory, and a regression risk
that does not belong inside a feature diff.

**Blocks:** UI-level test coverage for anything new, including the merge button. Depends on B5.

**Already in place for whoever picks this up:** the two merge buttons carry `x:Name`
(`CloudMergeButton`, `LocalMergeButton`) in `MainWindow.axaml`, added for that dropped test —
both panes render the same `pdfmerge.action` label, so a by-label lookup finds whichever button is
visible anywhere in the window and silently checks the wrong pane.

---

### B6.6 — The local pane's batch actions report a result the very next line erases

**Where:** `src/MyPersonalDrive/ViewModels/Local/LocalExplorerViewModel.cs` —
`DeleteSelectedAsync`, in its closing two statements.

**What goes wrong:** it ends with `SetStatus(...)` describing what happened, then
`await NavigateAsync(CurrentPath)` to refresh — and `NavigateAsync` sets `StatusMessage = null` on
entry. So deleting three files reports nothing at all, and a partial failure ("2 of 3 deleted:
…") is lost with it, which is the case the message actually matters for. The status line is the
only place the local pane reports a batch outcome, so the user is left to infer it from the
listing.

Found while adding the PDF merge action, which hit the same trap: `MergeSelectedAsync` works
around it by refreshing *before* setting its status. That workaround is the fix in miniature, but
applying it to `DeleteSelectedAsync` means re-reading whether any other caller depends on
`NavigateAsync` clearing the status — several navigations legitimately should — so the real fix is
probably a `NavigateAsync(..., preserveStatus: false)` parameter or a `SetStatusAfterRefresh`
helper, and that is a change to a method every path in the pane calls.

**Why it wasn't fixed here:** it is in neither a file nor a method the merge feature changes, and
touching the pane's single navigation entry point would have put an unrelated regression risk into
a feature diff.

**Blocks:** nothing. Independent of B0–B6 and of `PLAN-LOCAL-SYNC.md`.

---

### B6.8 — Item counts in four view models are Spanish literals in every language

**Where.** Five string expressions, all outside the `Loc` seam that [PLAN-I18N.md](archive/PLAN-I18N.md)
put everything else behind:

- `ViewModels/FolderMetricsViewModel.cs:46`: `CountText`, `"1 elemento"` / `"{n} elementos"`. This
  is the per-kind line under each bar in the folder metrics panel.
- `ViewModels/Local/LocalExplorerViewModel.cs:263-264`: `SelectionSummaryText`,
  `"1 elemento seleccionado"` / `"{n} elementos seleccionados"`. This is the local pane's selection
  summary.
- `ViewModels/TransferQueueViewModel.cs:200`: `DescribeBatch`, `"{n} elementos"`. This is the label of
  a multi-file transfer in the queue.
- `ViewModels/MainWindowViewModel.cs:2179`: `DescribeBatchForStatus`, `"{n} elementos"`. This is the
  status line for a multi-file drop.

**What goes wrong.** With the interface set to English (the default) or Italian, select two files in
the local pane, or open a folder with files of one kind, and the panel reads "2 elementos
seleccionados" or "1 elemento". It was seen in the round-6 F1 capture of the Explorer (folder
metrics: "Presentations … 1 elemento"). The cloud pane's equivalent already goes through
`explorer.selection.count.one/other`, so the two panes disagree in the same window.

**Why it wasn't fixed here.** Round 6 restyles these panels, but its tasks own the views, not these
view models. Each fix needs new plural keys in all three locales plus `StringKeys` constants,
which would reopen the string table after round 6 froze it (L1). The fix is mechanical: reuse
`explorer.selection.count.*` for the local selection summary, and add one `common.items.one/other`
pair for the other three. Do it in one change after round 6 merges.

**Blocks.** Nothing. It is a visible defect in every non-Spanish locale, not a crash.

### B6.9 — A multi-file upload to Proton reports one result for files that fared differently

**Where.** `ViewModels/TransferQueueViewModel.cs:170`, `EnqueueUpload`: every picked or dropped
file becomes one `TransferItemViewModel` and one `IDriveOperations.UploadFilesAsync` call, which on
Proton is one `filesystem upload a b c … parent` process (`ProtonDriveService.UploadFilesAsync`).

**What goes wrong.** Verified against cli-drive 0.9.0 (PLAN-LOCAL-SYNC.md Appendix A #18):

- Upload three files where one is unreadable. Two upload, the CLI exits 1 naming only the bad one,
  and the queue marks the whole item **Failed**. The user retries all three, or concludes none
  arrived.
- Upload three files and delete one of them before the transfer starts. The CLI aborts before
  transferring anything, exit 1. Here "Failed" is accurate, but the two good files were never
  tried.

OneDrive and Google loop per file inside `UploadFilesAsync`, so a failure there stops the rest of
the loop but leaves the earlier files uploaded: the same "one result for many outcomes" problem,
from a different cause.

**Why it wasn't fixed here.** The fix needs `UploadFilesAsync` to return per-file outcomes, which is
the same seam change [PLAN-CLOUD-TRANSFER.md](archive/PLAN-CLOUD-TRANSFER.md) §2.3 makes for the relay
(Proton's `--json` gives `failures[]` by name). Doing it once, there, and then having the queue
show "2 of 3 uploaded, locked.txt failed: permission denied" is cheaper than designing it twice.

**Blocks.** Nothing. Unblocked as of 2026-12-01: T1 added `IDriveOperations.UploadBatchAsync`, which
returns a `FileTransferResult` per file (one `--json` call on Proton). The fix is to have
`EnqueueUpload` call it and word the queue item from the results.

## 9. Out of scope here: TD-10, TD-11, TD-12

These three are listed as debt but are really **missing features**, and shouldn't compete for
the same budget:

| Item | Assessment |
|---|---|
| **TD-10** hardcoded `_rootPath = "/my-files"` | Not harmful. Becomes relevant only if Proton exposes other roots (shared-with-me, devices). Needs F0 to even know what roots exist. ~0.5 d once known. |
| **TD-11** no recursive folder download | Folder delete shipped (the CLI's `filesystem trash` already moves a folder's whole subtree server-side in one call — no client-side recursion needed). Folder *download* is still a real gap; the sync engine's `RemoteScanner` + `TransferQueue` ([PLAN-LOCAL-SYNC.md §6.2, §7](archive/PLAN-LOCAL-SYNC.md)) build exactly this machinery. **Do it there and reuse it**, rather than writing a throwaway recursive walker now. |
| **TD-12** no progress/throughput | Blocked on F0 #12 (does the CLI emit parseable progress?). If it does, the plumbing is small since `CommandOutput` already streams per line. If it doesn't, the honest answer is an indeterminate spinner. |

---

## 10. Sequencing and dependencies

```
        F0 (CLI investigation, from PLAN-LOCAL-SYNC.md §2)
         │
         │  ┌──────────────────────────────────────────┐
         │  │ B0  Crash-proofing            0.5 d      │  ← no dependencies, do first
         │  └──────────────┬───────────────────────────┘
         │                 ▼
         │  ┌──────────────────────────────────────────┐
         ├─►│ B1  CLI boundary              2.0 d      │  B1.2 needs F0 #10
         │  └──────────────┬───────────────────────────┘
         │                 ▼
         ├─►│ B2  Parser correctness        1.5 d      │  B2.3/B2.4 need F0 #1,#2
         │  └──────────────┬───────────────────────────┘
         │                 ▼
         │  ┌──────────────────────────────────────────┐
         │  │ B3  Test foundation           1.0 d      │  after B1.3 (interface change)
         │  └──────────────┬───────────────────────────┘
         │                 ▼
         ├─►│ B4  Persistence & state       1.5 d      │  B4.3 needs F0
         │  └──────────────┬───────────────────────────┘
         │                 ▼
         │     B5  Async lifecycle          1.0 d
         │     B6  Observability            1.0 d         (B5/B6 are independent, parallelizable)
         ▼
      PLAN-LOCAL-SYNC.md F1 →
```

**B0 can start today** — it depends on nothing and removes three live crashes.
**B1 and B2 should not start before F0**, or they will bake in a second round of guesses about
the CLI's behavior.

### Mapping to the sync plan

[PLAN-LOCAL-SYNC.md §13](archive/PLAN-LOCAL-SYNC.md#13-phasing-and-estimate) budgets 1.5 d for "F0.5 —
preliminary refactors." That estimate assumed the minimum needed to unblock sync, which is
exactly:

**F0.5 = B1.1 + B1.2 + B2.1 + B2.3 + B4.1 + B3 (reconciler-adjacent tests only)**

Doing the full B0–B6 (~8.5 d) instead of just F0.5 (~1.5 d) adds ~7 days but means the sync
engine is built on a foundation that can report typed errors, cannot crash on an unexpected
exception, has a test harness, and has real logs to debug against. Given that sync is the
feature most capable of destroying user data, **doing the full remediation first is the
recommendation** — a sync bug found through a crash log and a failing unit test is a very
different experience from one found by a user missing files.

---

## 11. Suggested commit sequence

One PR per batch, each independently revertible:

| # | Branch | Contents | Behavior change |
|---|---|---|---|
| 1 | `fix/crash-proofing` | B0.1–B0.4 | Errors show a message instead of killing the app |
| 2 | `refactor/cli-exception` | B1.1, B1.2 | None (new type, classifier extracted) |
| 3 | `refactor/cli-argument-list` | B1.3, B1.4 | Fixes names with quotes; adds timeout |
| 4 | `fix/listing-parse-outcomes` | B2.1, B2.2 | Empty folders render correctly |
| 5 | `test/foundation` | B3 | None |
| 6 | `refactor/typed-modified-at` | B2.3, B2.4 + migration 2 | Dates render formatted |
| 7 | `refactor/db-migrations` | B4.1, B4.4 | None |
| 8 | `feat/cache-ttl-and-auth-check` | B4.2, B4.3 | Stale cache no longer shown |
| 9 | `refactor/async-lifecycle` | B5 | Background failures become visible |
| 10 | `feat/app-logging` | B6 | Log files under `<BaseFolder>/logs/` |

PRs 1, 2, 5, 7 and 9 are behavior-preserving and can merge with low scrutiny. PRs 3, 4, 6 and 8
change observable behavior and deserve a manual pass against a real drive.

---

## 12. Definition of done

- [ ] C1, C2, C3 verified as non-crashing.
- [ ] No `catch (InvalidOperationException)` remains in the ViewModel that isn't matched by a
      `CliException` with a classified `Kind`.
- [ ] No CLI argument is built by string concatenation; `Quote` is deleted.
- [ ] A folder that is genuinely empty renders as empty, and an unrecognized response shape
      raises an error. Covered by tests.
- [ ] `dotnet test` runs green offline, with no CLI installed.
- [ ] `PRAGMA user_version` is non-zero and the migration runner is exercised by a test.
- [ ] `DriveItem.ModifiedAt` is a `DateTimeOffset?`.
- [ ] A crash log and an app log exist and are written to under normal operation.
- [ ] `ARCHITECTURE.md §9` is rewritten to reflect what actually remains.

## 13. Batch B7 — Carried over from archived plans

On 2026-12-04 the finished plans moved to `docs/archive/`. They are still the record of why the
code is the way it is, and code comments still cite them by section. This section holds only what
they still had open, so nothing unfinished stays filed under a finished plan. Each item links to
where it was found. The details stay there and are not copied here.

### B7.1 — Shift+F10 is an untested claim

Found in [PLAN-UX-ROUND-4.md](archive/PLAN-UX-ROUND-4.md) §4 (Y4), carried as
[PLAN-UX-ROUND-5.md](archive/PLAN-UX-ROUND-5.md) W3. `KeyboardTests` presses eight gestures against the
real window. Shift+F10, which should open the context menu, is not one of them: the check was
written and then removed, and the comment in `KeyboardTests.cs` explains why. Blocked in practice
by B6.7, because `KeyboardTests` is the flaky test that closes the UI test project to new cases.

### B7.2 — *Optional:* what is left of `MainWindowViewModel`

[PLAN-UX-ROUND-5.md](archive/PLAN-UX-ROUND-5.md) §6 (W6) makes the case for and against continuing the
split. It counted 3394 lines. The class has 4659 today: Round 6 and the provider work since then
grew it again. The transfer and settings clusters are still the self-contained candidates W6 named.

### B7.3 — Round 6's Wave 4 verification

[PLAN-UX-ROUND-6.md](archive/PLAN-UX-ROUND-6.md) shipped Waves 0–3, and the Workspace shell is on `main`.
Wave 4 (Q1 tests, Q2 captures and contrast, Q3 AOT, Q4 smoke by the user, Q5 PR) was never ticked.
The acceptance criteria are in the external pack's `07-QA-ACCEPTANCE.md`. Part of this may have
happened without being recorded. Run Q2 and Q4 again, rather than assuming they passed.

### B7.4 — Round 6's follow-ups

From [PLAN-UX-ROUND-6.md](archive/PLAN-UX-ROUND-6.md), "Follow-ups still open". They are listed as recorded
on 2026-11-30 and not re-checked against the code since:

- Out of Option B by design: **B-X1** "This computer" as a full location, **B-X2** the inspector's
  Activity tab (needs per-item history), **B-X3** a density setting, **B-X4** a bundled monospace font.
- Found while building it: **B-X5** `StatusSeverity`, **B-X6** `TransferQueue` strings don't
  follow a language change, **B-X7** the idle sync `LastStatus` glyph, **B-X8** emoji in the
  remote-browser strings, **B-X9** the SyncFailures dialog's "Apply to all" `ComboBox` starts
  empty, and **C11b** the local pane's header is cramped below about 440 px.

### B7.5 — Dead view-model members and unused string keys

From [PLAN-UX-ROUND-6.md](archive/PLAN-UX-ROUND-6.md). Several view-model members were used only by the
views Round 6 deleted. Eleven `StringKeys` constants and their locale entries were already unused
before Round 6. The exact lists are in that plan. Check each one is unused before deleting it.
`BrowserHeaderTitle`/`BrowserHeaderSubtitle` are still read by `MainWindowLanguageTests`, so
those tests go with them.

### B7.6 — Thumbnails: live verification (T6)

[PLAN-THUMBNAILS.md](archive/PLAN-THUMBNAILS.md) T6. OneDrive's `thumbnails/0/large/content` and Google's
`thumbnailLink` at `=s512` were built from the public docs only. Neither has been called against a
real account. Its Appendix A lists what to confirm.

### B7.7 — Cloud transfer: the headless runner (T5)

[PLAN-CLOUD-TRANSFER.md](archive/PLAN-CLOUD-TRANSFER.md) §6. Splits `Services/` and `Models/` into a
`MyPersonalDrive.Core` library and adds a console host that runs `RelayPair`s as a systemd
service. Not started, and it depends on T3. T4 (a streaming relay) was ruled out by measurement
and is not carried over.

**Not carried over, and why.** Round 5's W1 and W2 are fixed (see the Status block). W4 is B3.1
under its own name. W5, three screenshots of the old shell, is obsolete because Round 6 deleted
that shell.
