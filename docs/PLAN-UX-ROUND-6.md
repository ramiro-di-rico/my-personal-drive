# Technical Plan — UX Round 6: the Workspace shell (Option B)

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
> | 01-DECISIONS.md | D1–D20, and where the build deviates from the mockup |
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

- [x] **W0.1** — integration branch, baseline numbers and captures.
- [x] **W0.2** — this plan.
- [ ] **W0.3** — scaffolding: empty owned files, the style gallery, the capture harness switches.
- [ ] **Wave 1 — contracts.** F1 tokens · F2 control styles · F3 icons · L1 strings.
- [ ] **Wave 2 — components.**
  - Lane A: C1 sidebar → C5 top bar.
  - Lane B: C2 status bar → C6 drawer.
  - Lane C: C3 table → C4 inspector → C11 local pane.
  - Lane D: C7 alert → C9 sync page → C10 settings → C8 dialogs.
- [ ] **Wave 3 — integration.** I1 shell · I2 UI tests · I3 cleanup · I4 docs.
- [ ] **Wave 4 — verification.** Q1 tests · Q2 captures and contrast · Q3 AOT · Q4 smoke · Q5 PR.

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
