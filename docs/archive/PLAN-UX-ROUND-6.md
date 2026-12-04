# Technical Plan — UX Round 6: the Workspace shell (Option B)

> **Archived 2026-12-04.** Finished, kept as the record that code comments cite by section. What it
> still had open is in [PLAN-TECH-DEBT.md](../PLAN-TECH-DEBT.md) B7.

> Move navigation out of the header into a left sidebar, turn the cloud listing into a table with
> sortable column headers, put details in an inspector, and fold the CLI console into a 30 px
> status bar with a drawer. Same features, same commands, same ViewModels underneath. What changes
> is the shell and the material (tokens, control styles, rows).
>
> The full specification lives outside the repo, in the implementation pack
> `~/Documents/MyPersonalDrive-UX-Proposals/implementation-B/`:
>
> | File | Settles |
> |---|---|
> | 01-DECISIONS.md | D1–D21 (D21, narrow widths, was added at the Wave 2 gate), and where the build deviates from the mockup |
> | 02-DESIGN-TOKENS.md | every colour, radius, size and type style, by resource key |
> | 03-COMPONENTS.md | each control and region: anatomy, states, bindings, keyboard |
> | 04-ARCHITECTURE.md | the shell, old view → new home, ViewModel additions, settings, focus order |
> | 05-STRINGS.md | every new localization key |
> | 06-WORK-BREAKDOWN.md | tasks, waves, lanes, file ownership, acceptance |
> | 07-QA-ACCEPTANCE.md | tests, captures, contrast, AOT, smoke |
>
> The design rationale and the findings it answers are in the pack's parent `UX-FINDINGS.md`.
>
> Companions: [PLAN-UX-ROUND-5.md](PLAN-UX-ROUND-5.md) (W1's quota rule is kept by D13),
> [PLAN-COMPACT-VIEW.md](PLAN-COMPACT-VIEW.md) (unchanged, D17),
> [PLAN-I18N.md](PLAN-I18N.md) (every new string goes through `Loc`).
>
> Branch: `ux/option-b` (integration). Each task lands from its own `ux-b/<ID>` branch with
> `--no-ff`.

## Status

Baseline at `540cd12`: 8 build warnings; 1320 + 21 tests passing, 6 skipped.
After Wave 3, at `44bf180`: 8 build warnings; 1446 + 76 tests passing, 6 skipped. Waves 0–3 are done
and merged into `ux/option-b`; Wave 4 is what is left.

- [x] **W0.1** — integration branch, baseline numbers and captures.
- [x] **W0.2** — this plan.
- [x] **W0.3** — scaffolding: the empty owned files, `Views/Debug/StyleGallery`, the capture harness
  switches (`830c7fd`).
- [x] **Wave 1 — contracts.**
  - [x] **F1** tokens in `App.axaml`.
  - [x] **F2** shared control styles in `Views/Styles/Controls.axaml` and the style gallery, then the
    type-scale `TextBlock` classes.
  - [x] **F3** Workspace icons and `Views/Debug/IconGallery`.
  - [x] **L1** the Option B strings in en/es/it with `StringKeys` constants.
- [x] **Wave 2 — components.**
  - [x] Lane A: **C1** `Shell/Sidebar` + `SidebarViewModel` → **C5** `Shell/ExplorerTopBar`.
  - [x] Lane B: **C2** `Shell/StatusBar` → **C6** `Shell/BottomDrawer`.
  - [x] Lane C: **C3** table rows, `Explorer/ListingHeader`, `KindFilterBar`, tiles → **C4**
    `Explorer/Inspector` → **C11** `LocalPane`.
  - [x] Lane D: **C7** `AlertStrip` → **C9** Sync page → **C10** Settings → **C8** dialogs.
  - [x] **P1** (not in the pack) the key icon geometry and colon-free Settings titles.
  - [x] **C3b** (not in the pack, decision D21) `Explorer/ListingColumns` + `ListingColumnPlan`: columns hide
    on narrow listings.
- [x] **Wave 3 — integration.**
  - [x] **I1** the shell wired into `MainWindow.axaml`; the sidebar's Transfers item opens the drawer
    on the Transfers tab; D21's inspector auto-close (`ExplorerView.MinimumListingWidth`).
  - [x] **I2** `UiTestBase`, `WorkspaceLayoutTests`, `WorkspaceNavigationTests` in the UiTests project.
  - [x] **I3** deleted `HeaderBar`, `ViewTabs`, `CloudToolbar`, `StatusPanel`, `ActivityConsolePanel`,
    the seven legacy brush aliases (D20) and 19 string keys.
  - [x] **I4** `docs/ARCHITECTURE.md` (§3 `Views/`, §7.5, the passages naming deleted views) and this status.
- [ ] **Wave 4 — verification.**
  - [ ] **Q1** tests · [ ] **Q2** captures and contrast · [ ] **Q3** AOT · [ ] **Q4** smoke (the user) · [ ] **Q5** PR.

### As built: where the build differs from the pack

- **The alert strip is hosted twice** (pack 04 §1 left the choice to I1). `ExplorerView` has its own, in
  the row under the top bar. `MainWindow` has one row above the Sync and Settings pages, shown while
  `!IsExplorerView`.
- **`InspectorSplitter` is a `Thumb`, not a `GridSplitter`.** A `GridSplitter` resizes the column before it
  too, and with the local pane hidden that column is collapsed, so it could not widen the inspector. The
  drag changes the inspector's column alone.
- **The inspector column is set from code-behind, not bound** to `IsStatusPanelVisible`: it is 0 whenever the
  inspector is hidden, by the user or by D21. `InspectorWidth` is persisted and clamped to 260–480.
- **D21 is a layout rule, not a preference.** Below `ExplorerView.MinimumListingWidth` (278 px: Kind, a
  160 px Name and Sync, derived from `ListingColumnPlan.RequiredWidth` with Modified, Actions and Size
  hidden) the inspector closes without writing `ShowStatusPanel`, and reopens when there is room.
- **The table.** Header and rows are one grid of `SharedSizeGroup` columns, each pane under its own
  `Grid.IsSharedSizeScope`. `ListingColumns` (an attached behaviour) and `ListingColumnPlan` (the arithmetic)
  hide Modified, then Actions, then Size, with Name never below 160 px. `ListingHeader` stays in the icon
  and gallery modes, where it is the only sort control.
- **The main grid is `Auto,*` by `*,Auto,Auto`**, not `{SidebarWidth},*` by `*,Auto,{StatusBarHeight}`: the
  sidebar and the status bar carry their own size tokens, and the drawer sizes itself from
  `Console.CommandConsoleHeight`. The drawer is closed by default (`AppSettings.ShowCommandConsole`).
- **19 string keys were deleted in I3** (en, es and it each lose the same 19 lines, and `StringKeys.cs`
  the constants).
- **`ShowExplorerCommand` is not dead:** `SidebarViewModel` calls it. It is not on the list below.

### Follow-ups still open

Deliberately out of Option B (pack 06):

- [ ] **B-X1** "This computer" as a full location (the Finder model; D1's alternative).
- [ ] **B-X2** The inspector's Activity tab (needs per-item history the app does not keep).
- [ ] **B-X3** Density setting (D5).
- [ ] **B-X4** Bundled monospace font (D4, a new asset).

Found while building, not fixed here:

- [ ] **B-X5** `StatusSeverity`.
- [ ] **B-X6** `TransferQueue` strings do not follow a language change.
- [ ] **B-X7** The idle sync `LastStatus` glyph.
- [ ] **B-X8** Emoji in the remote-browser strings.
- [ ] **B-X9** The SyncFailures dialog's "Apply to all" `ComboBox` starts empty.
- [ ] **C11b** The local pane's header is cramped below about 440 px.
- [ ] **View-model members only the deleted views used.** Verify each before deleting:
  `Console.CommandConsoleHitTestVisible`/`CommandConsoleMaxHeight`/`CommandConsoleOpacity`/`ToggleGlyph`/
  `ToggleLabel`/`LastLogLine` (`ActivityConsoleViewModel`); `Selected{Kind,Modified,Name,Owner,Path,Shared,Size}`
  (`MainWindowViewModel`);
  `BrowserHeaderTitle`/`BrowserHeaderSubtitle` with the keys `explorer.header.title`/`explorer.header.subtitle`
  (still read by `MainWindowLanguageTests`, so the test goes with them). No markup binds any of them.
- [ ] **11 string keys that were already unused before Round 6**, each still a `StringKeys` constant and a
  locale entry: `explorer.download.selected`, `explorer.empty.clearfilters`, `local.breadcrumb.label`,
  `settings.panel.showstatus`, `settings.panel.title`, `settings.provider.signedin.tooltip`,
  `shell.storage.used`, `status.move.partial`, `sync.autosync.label`, `sync.intro`, `sync.title`.

---

## 0. Executive summary

Today's window is a header of equal-weight pills, a row of view "tabs", three panes and a CLI log
that takes about 29 % of the height. Every control is the same grey Fluent slab, so nothing has
hierarchy. Round 6 replaces the shell with the file-manager layout people already know, and the
material with one token set that both themes are contrast-checked against.

No behaviour is removed. Every command that a header button, a sort button or a tab reaches today
is reachable in the new shell (pack 04 §2 maps each one). No package is added: the table is a
hand-rolled header over the existing `ListBox` (D7), and the monospace font is a system stack (D4).

## 1. The rules this round adds on top of AGENTS.md

- **The palette lives in `App.axaml` only.** That was already true (`NoHardcodedColorsTests`). Round 6
  makes the token names in pack 02 the contract.
- **A task edits only the files it owns** (pack 06). Parallel lanes never touch the same file.
- **New strings are added up front** (L1), never by a component task.
- **Legacy brush keys stay as aliases until I3**, so un-migrated views keep rendering.

## 2. What must not change

The selection, activation, drag-and-drop, provider-switch, status-surface, console-height and
compact-mode behaviour, each with the tests that guard it today (pack 04 §4). UI tests are updated
for structure in I2, never weakened for the behaviour they protect.
