# Technical Plan — Image thumbnails in the gallery

> **Archived 2026-12-04.** Finished, kept as the record that code comments cite by section. What it
> still had open is in [PLAN-TECH-DEBT.md](../PLAN-TECH-DEBT.md) B7.

> Show a real thumbnail instead of the kind glyph on image tiles in the cloud pane's **gallery**
> view, for the providers whose backend generates thumbnails itself: **OneDrive** and **Google
> Drive**. Lifts part of `PLAN-BROWSER-VIEWS.md` §7 (M6), which kept thumbnails out of scope because
> the only provider at the time — Proton, through its CLI — has no thumbnail endpoint.

## Status

- [x] **T1 — Provider seam.** `IThumbnailSource` (`Services/Providers/IThumbnailSource.cs`) and
  `ICloudDriveProvider.Thumbnails`, null for Proton and the generic stub.
- [x] **T2 — OneDrive.** `OneDriveOperations.GetThumbnailAsync`: Graph
  `items/{id}/thumbnails/0/large/content`, by path when the listing gave no id.
- [x] **T3 — Google Drive.** `GoogleDriveOperations.GetThumbnailAsync`: `files/{id}?fields=thumbnailLink`,
  then the link itself, resized from Drive's default `=s220` to `=s{IThumbnailSource.PreferredPixels}`.
- [x] **T4 — Loader.** `Services/ThumbnailLoader.cs`: concurrency gate, in-memory LRU, failures
  degrade to "no thumbnail".
- [x] **T5 — Gallery.** `DriveNodeViewModel.ThumbnailBytes`, `MainWindowViewModel.LoadThumbnailAsync`/
  `ReleaseThumbnail`, driven from `CloudListings.axaml.cs` by the gallery repeater's
  `ElementPrepared`/`ElementClearing`; `ThumbnailBitmapConverter` decodes at tile size.
- [x] **T7 — Bigger gallery tiles.** After the first run the photos read too small: the well was
  96 px tall with 12 px of padding, so an image drew at ~72 px while the backends send 352–800 px.
  The well is now 160 px with no padding when it holds a thumbnail (`Border.tileWell.thumbnail`,
  `ExplorerStyles.axaml`), tiles are at least 220×264 (were 176×200), and `PreferredPixels` went
  from 352 to 512 to stay sharp at the new width.
- [ ] **T6 — Live verification.** Both endpoints are implemented from the public docs only; see
  Appendix A. Not yet exercised against a real account.

---

## 0. Executive summary

Both HTTP providers expose server-generated thumbnails: one small GET per image (OneDrive) or two
(Google). That is cheap enough to do for every image tile on screen without a setting, and it never
writes user content to disk. Proton is **out of scope by decision** (see §4): the only way to get a
thumbnail there is to download the whole file through a ~3.5 s CLI process.

## 1. Where the request comes from

Only tiles that exist get a thumbnail. The gallery is an `ItemsRepeater`, which virtualizes, so
`ElementPrepared` fires for what is on (or near) screen and `ElementClearing` for what scrolled
away. The code-behind forwards both to the view model (it is the only place that sees the
realization), and the view model decides everything else:

- nothing unless the view is **Gallery** — the icons view's 32 px glyph gains little from a photo;
- nothing unless the provider has `Thumbnails` and the row is an image
  (`ThumbnailLoader.CanHaveThumbnail`: a file, not remote-only, a name `ImagePreviewPolicy` decodes);
- one pending load per row; `ElementClearing` cancels it, and so do re-rendering the listing,
  leaving the gallery and switching account.

## 2. ThumbnailLoader

One per browsing session, built from `provider.Thumbnails`:

- **Concurrency** capped at `Capabilities.MaxRecommendedConcurrency`, so a fast scroll queues
  rather than opening dozens of connections — and a cancelled tile leaves the queue.
- **Cache** in memory only, last 256 thumbnails, keyed by id-or-path + modified time + size so an
  edited image is fetched again. A definitive "this item has no thumbnail" is cached too; a
  transient failure (network, throttling) is not.
- **Failure** of any kind except cancellation yields `null`: the tile keeps its glyph and nothing
  reaches the status bar. A thumbnail is decoration; failing loudly for it would be noise.

The listing rebuilds every `DriveNodeViewModel` on each refresh or filter change; the cache is what
makes that free.

## 3. Rendering

`ThumbnailBitmapConverter` uses `Bitmap.DecodeToWidth` at `IThumbnailSource.PreferredPixels`
(512), about twice the tile's usable width (T7). The full-size
`BytesToBitmapConverter` would keep a 12 MP decode (~48 MB) per tile. The image sits inside the
well, edge to edge, with `Stretch="Uniform"` — the whole picture, never cropped — and the glyph stays
whenever there is no thumbnail.

## 4. Out of scope

- **Proton.** No thumbnail endpoint in the CLI; generating one means a full download per image and
  a decision about decrypted content on disk. Revisit only as an opt-in.
- **Icons view**, by decision (§1). Cheap to add later: the same two events on `IconsModeListing`.
- **Disk cache.** Memory only; a restart fetches again.
- **Video and PDF thumbnails**, which both backends can also produce.
- **The local pane**, which has no gallery view.

## Appendix A — Unverified endpoint behavior

Implemented from Microsoft's and Google's public docs; none of this has been captured live yet (T6).

1. OneDrive `thumbnails/0/large/content` answers with a redirect to a pre-authenticated URL;
   `HttpClient` follows it and drops the `Authorization` header on the host change, as it already
   does for `/content` downloads. An item with no thumbnail answers 404, mapped to `NotFound`.
2. Google's `thumbnailLink` is short-lived, ends in `=s220`, and needs the bearer token for
   non-public files; the token is sent to the link's `googleusercontent.com` host for that reason.
   An item Drive has not thumbnailed has no `thumbnailLink` at all.
3. Each thumbnail request shows up in the activity console like any other provider request.
