---
name: ui-review
description: Review the app's interface against the UX plans after a visual change — layout, states, empty/error/loading, theming and per-provider affordances, using real screenshots. Use when a change is visual rather than behavioral, or when working through the Round 6 Workspace shell's open items (docs/PLAN-TECH-DEBT.md B7.3/B7.4).
---

# UI review pass

Unit tests prove a ViewModel exposes the right state. They prove nothing about whether the window
reads well. This is the pass for visual work — `smoke-test` covers whether the app *works*, this
covers whether it *looks right*.

## Measure what a number can settle

Before asking for a screenshot, check whether the question is a width, an offset or a visibility —
`tests/MyPersonalDrive.UiTests` builds the real `MainWindow` in Avalonia's headless platform and
reads `Bounds`. It exists because two layout defects shipped past 1135 view-model tests and were
found by a user looking at the app: a field that centred itself, and rows that hugged their own
text. Both are one assertion long.

It cannot tell you whether something *looks* right — contrast, rhythm, whether a colour reads as a
warning. Do not fake those with a number; get the picture.

## Getting a picture

**Only claim you reviewed the UI if you actually saw it.** No screenshot capture tool is
installed in this environment by default (this is a Wayland session — no `grim`, no `scrot`), so
in practice:

1. Launch with the stub CLI so no account is needed — see the `run-app` skill. The stub gives you
   real listings without a network round-trip, which is what you want for layout work.
2. Ask the user for a screenshot of the specific screen and state, naming both precisely
   ("the sync panel with one paused pair, window narrow"). A vague request comes back as a
   picture of the wrong state.
3. If you cannot get an image, say so plainly and report only what you did verify — build,
   bindings compiled, tests green. Never describe a layout you didn't see.

## What to check, per screen

- **The states, not just the happy one.** Empty, loading, error, and "too many items" are where
  this UI breaks. An empty folder must render as *empty*, not as a bogus listing.
- **Truncation and wrapping.** Long file names, long paths in the breadcrumb, long provider
  account labels. Resize the window narrow — the breadcrumb and the sync chip rows are the usual
  casualties.
- **Alignment and rhythm.** Consistent padding and control heights across panels. Sizes, radii
  and colours come from the tokens in `App.axaml`, control looks from the shared classes in
  `Views/Styles/Controls.axaml`, and icons from `Assets/Icons.axaml`. A one-off value or an
  inline path in a view is the defect. `Views/Debug/StyleGallery` and `Views/Debug/IconGallery`
  show every class and icon in one place.
- **Per-provider truthfulness.** With several providers, the UI must not imply a capability a
  provider lacks — check `ProviderCapabilities` for what the current provider actually supports,
  and confirm the auth indicator matches the real signed-in state for *each* account in the
  sidebar.
- **Theme.** Light and dark both, since Fluent is themed; hard-coded colors show up immediately.
- **Text.** Once the localization seam exists, every user-visible string goes through it and
  every locale has the key — see the `add-language` skill. A new English string with no
  translations is an unfinished change.
- **Narrow widths (Round 6's D21).** Below `ExplorerView.MinimumListingWidth` the inspector
  closes by itself, and `ListingColumnPlan` hides Modified, then Actions, then Size, never letting
  Name go below 160 px. Check both happen and that nothing clips first.
- **Status bar and drawer.** The CLI console lives in the bottom drawer behind the 30 px status
  bar. It must still be readable and still show the exact command and its live output.

## Against the plan

The interface is Round 6's Workspace shell: a sidebar, an explorer with a sortable table and an
inspector, an alert strip, and a status bar over a drawer. Its design and as-built record is
`docs/archive/PLAN-UX-ROUND-6.md`, which is archived because the shell shipped. Its "As built"
section says where the build differs from the mockups. Treat the build as correct there, and don't
"fix" it back to the mockup. The full specification (decisions, tokens, components, QA acceptance)
is in the external pack `~/Documents/MyPersonalDrive-UX-Proposals/implementation-B/`, which may not
be on this machine. If it isn't, review against the plan and the code, and say you did.

What is still open is in `docs/PLAN-TECH-DEBT.md`: B7.3 (Wave 4's captures, contrast and smoke
were never ticked) and B7.4 (the B-X follow-ups and C11b). Tick an item there when it is
genuinely done. Older rounds (`PLAN-UX-ROUND-2` to `5`, `INTERFACE_IMPROVEMENT_PLAN`) are history,
not the reference. Their shells no longer exist. Use the `debt` skill for anything you notice but
aren't fixing, and don't widen the diff mid-review.

## Reporting

One line per item checked, with **pass / fail / not verified**, and the screenshot each verdict
came from. Never mark an item you did not look at. If a whole area was skipped, say which and why.

## Checklist

- [ ] Every state seen, not only the populated one
- [ ] Narrow-window pass done; nothing overlaps or clips
- [ ] Both themes checked
- [ ] Every provider in the sidebar checked; no capability implied that isn't there
- [ ] Narrow widths: the inspector closes and columns drop in D21's order
- [ ] All new strings localized in every locale
- [ ] `PLAN-TECH-DEBT.md` B7 item ticked, or the gap parked with `debt`
- [ ] Stub CLI and any moved settings folder restored and verified (`run-app`)
