# my-personal-drive

Avalonia desktop app for browsing Proton Drive through the Proton Drive CLI.

## Requirements

- .NET SDK 10
- Proton Drive CLI installed and configured (for the Proton provider)
- An Azure app registration (for the OneDrive provider — see [OneDrive setup](#onedrive-setup))
- A Google Cloud Console OAuth client (for the Google Drive provider — see
  [Google Drive setup](#google-drive-setup))
- A Dropbox app (for the Dropbox provider — see [Dropbox setup](#dropbox-setup))
- Linux, Windows, or macOS

## Features

- Four cloud providers — Proton Drive (via the CLI), OneDrive (via Microsoft Graph, sign in with
  your Microsoft account), Google Drive (via the Drive API, sign in with your Google account), and
  Dropbox (via the HTTP API v2, sign in with your Dropbox account) —
  any number of them can be configured and syncing at once; the settings picker chooses which one
  you're *browsing* (restart to change that)
- Authenticate and logout through the CLI
- Auto-load the active provider's root folder after authentication
- Browse folders with breadcrumb navigation
- Go back to parent folders without leaving `/my-files`
- Quick-filter either pane's current folder by name (case-insensitive, no CLI call) — combines with
  the cloud pane's type filter chips; both reset when you navigate to a different folder
- Browse the local filesystem in a resizable second pane alongside the cloud one — its own
  breadcrumb, a home shortcut, a hidden-files toggle, and a free-space indicator
- Show or hide the local pane from the header, and the Status/Metrics sidebar from a "User
  Settings" checkbox in settings — each choice is remembered and is also what the next launch
  starts with
- Collapse the whole window to a compact strip that stays on top of your other windows, showing the
  active provider, what the connection is doing, anything transferring, and a dot if a sync pair is
  failing — an alternative to minimising, for leaving the app in a corner while it works; the mode,
  the strip's position and the size to expand back to are all remembered
- Click a row to select it and double-click to open it, in both panes and in all three view modes
  (list, icons, gallery)
- See image thumbnails in the gallery view on OneDrive, Google Drive and Dropbox, fetched only for the tiles
  on screen and kept in memory, never on disk (Proton Drive keeps the file-type icon: its CLI has
  no thumbnails)
- Select several rows at once in either pane — Ctrl/Cmd+Click adds or removes one row,
  Shift+Click selects the range from the last one you touched, Ctrl/Cmd+A selects everything — and
  batch-download or trash them in the cloud pane, or batch-delete them locally
- Drive it from the keyboard: F5 refreshes, F2 renames, Delete trashes (with the same confirmation
  the buttons ask for), Backspace or Alt+← goes up a folder, Ctrl/Cmd+F jumps to the search box,
  Ctrl/Cmd+Shift+N makes a folder, Escape closes the viewer, Ctrl/Cmd+, opens Settings — whichever
  pane has focus is the one they act on
- See what a failure was and what to do about it in an alert strip that no view or preference can
  hide, with a Reconnect or Retry button when the app knows which one applies
- Tell an empty folder from a filter that hid everything — each says so, and the second offers to
  clear the search and filters
- Drag a file or folder between the cloud and local panes to upload/download it — onto empty space
  to target the folder currently open, or onto a folder row to target that folder — tracked in a
  cancellable transfer queue (Status sidebar). The target pane and, if you're over one, the
  specific folder row light up, with a badge showing exactly where the drop will land
- Show file and folder metadata in the status pane
- Download files
- View plain-text files, common image formats (JPEG, PNG, GIF, BMP, WebP, ICO) and PDFs in the app,
  without downloading them to disk — from a row action, a context menu entry, or the "Visor"
  menu button. PDF pages are rendered as images (up to the first 20 pages of a document); a zoom
  slider on the image/PDF viewer (default 50%) is remembered across restarts
- Edit a cloud text file right in the viewer — Edit, then Save (Ctrl/Cmd+S) writes it back over the
  cloud copy in the encoding and line endings it already had. If the file changed in the cloud since
  you opened it, the app asks before replacing it; closing, opening another file or leaving the
  editor (Escape) with unsaved changes asks first too. Only a file the viewer showed in full can be
  edited, so a save never cuts a longer file short. New → New text file creates an empty one in the
  open cloud folder and opens it straight in the editor (refusing a name already taken, or one the
  viewer couldn't open again). Going anywhere else — another folder, provider, page or sidebar
  location — closes the viewer, asking first if there are unsaved changes
- Combine several files into one PDF, in either pane — select two or more PDFs **or images** and a
  "Combine into PDF" button appears in the batch bar. A dialog shows them in listing order, with
  buttons to reorder or drop one, and asks what to name the result. Each image becomes one page,
  on a page matching its own orientation (a landscape photo gets a landscape page) and scaled to
  fit without distortion; the accepted image formats are the same ones the viewer displays
  (JPEG, PNG, GIF, BMP, WebP, ICO). PDF pages keep their text layer — the merge does not rasterize.
  In the local pane the result is written beside the sources; in the cloud pane the sources are
  downloaded to a temporary folder, combined, and the result uploaded back into the current folder
  (any name collision asks the same question an upload does)
- Upload files to the current folder
- Move files and folders to trash (folders ask for confirmation first)
- Sync a remote folder with a local folder — download-only, upload-only, or two-way, running
  automatically with the on/off choice persisted across restarts. Every provider syncs
  independently — pausing one doesn't affect the others. A one-way pair can mirror the destination
  exactly (deleting whatever isn't at the source, the historical behavior) or, unchecked, sync
  additively — never deleting files the destination already had
- Share one local folder between several providers, in either direction. Uploading it to several
  providers at once works with no conditions, since none of those pairs ever writes back to the
  folder. Downloading into a shared folder works too, as long as every download pair sharing it is
  additive: otherwise the first run would trash everything the other provider put there, all of
  which is missing from this one's cloud. Mixing directions is allowed — fetch from one provider
  and replicate to others. Two-way pairs can never share a folder: a two-way pair would upload the
  other provider's files as if they were yours, then delete them from its own cloud when they go.
  When two providers hold a different file under the same name, the second pair does **not**
  overwrite the first one's copy — it reports a conflict and applies that pair's conflict policy,
  so neither version is lost. Nested folders (one pair inside another's) stay rejected: that
  breaks at the folder-scan level, which no per-file rule can fix
- Right-click a row in either pane for a context menu: copy its path, upload into or download a
  cloud folder, start a sync pair pre-filled with that path, pause/resume/run-now an existing pair,
  rename or delete a local item, and view its properties. Folders with an active sync pair show a
  small badge (paused pairs show a different one) — see badge in list view and the local pane
- Move a cloud item into another folder of the same provider, server-side: pick the destination in
  a folder browser and the provider relocates it — nothing is downloaded and re-uploaded. Works on
  one row ("Move to..." in the context menu) or on a whole multi-selection ("Move selected" in the
  selection bar). Moving something into the folder it is already in, or a folder into its own
  subtree, is refused before any call is made
- Copy cloud files and folders to another signed-in drive (Proton Drive, OneDrive, Google Drive),
  keeping the folder structure: "Copy to another drive…" in a row's menu, or "Copy to another
  drive" for a multi-selection. Pick the drive, the folder there, and whether a file that is already
  there is skipped (the default, so running it again finishes an interrupted copy), replaced or
  kept alongside. Files pass through this computer one batch at a time and are deleted from it
  right away; each file's content is checked against the original's hash and keeps its modified
  time. The copy runs as one item in the transfer queue with its own progress, and anything not
  copied (Docs/Sheets documents, names the other drive does not allow) is listed afterwards
- Keep a folder in sync with another drive: tick "Keep in sync" when copying a single folder, and the
  copy becomes a drive-to-drive pair that copies new and changed files every 30 minutes while the
  app is open, optionally moving what you remove at the source to the other drive's trash. A file
  someone changed at the destination is never overwritten; it is reported instead. Pairs are listed
  on the Sync page under "Drive to drive" with their status, Run now, Pause and Remove
- Copy a share link for a cloud item to the clipboard (OneDrive, Google Drive and Dropbox — Proton Drive's
  CLI has no such command, so the menu entry stays disabled there, with a tooltip explaining why)
- Live console with realtime output from the CLI (Proton) and HTTP requests (OneDrive, Google
  Drive, Dropbox), tagged by account when several are active — collapsible (`Ctrl/Cmd+~`, remembered across
  restarts), with a search box, a warnings/errors-only filter, and a floating status line (active
  operation count, last log line) while collapsed
- Show the installed `proton-drive` CLI version in the settings view
- Check Proton's published releases for a newer CLI, and install it after verifying its SHA-512

## Run locally

```bash
cd src/MyPersonalDrive
dotnet run
```

On first launch, point the app to the `proton-drive` executable. After authentication, the app stores the CLI path and auth state locally so it can reopen in the same state next time.

## OneDrive setup

OneDrive needs its own Azure app registration — the app has no client ID of its own baked in, so
each install brings its own (a public client ID isn't secret, but it's still *your* Azure
resource, with your own rate limits and audit trail; embedding one in a shared binary would put
everyone who runs it through the same registration).

1. In the [Azure portal](https://portal.azure.com), go to **Azure Active Directory → App
   registrations → New registration**. Any name; **Personal Microsoft accounts and organizational
   accounts** (or whichever account types you need) as the supported account type.
2. Open the registration → **Authentication → Add a platform → Mobile and desktop applications**.
   This step is easy to miss and the app won't sign in without it: without this specific platform,
   Microsoft rejects the login with `invalid_request: redirect_uri is not valid`, even though the
   registration itself exists.
3. Under that platform, register the redirect URI exactly as `http://localhost` (no port, no
   trailing slash) — the app requests `http://localhost:{a random free port}` at sign-in time, and
   Microsoft matches that against the port-less registration.
4. Copy the registration's **Application (client) ID** from the Overview page.
5. In the app, go to **Settings → Connection → OneDrive** and paste it into "Azure app
   registration client ID", then click the sign-in button.

No client secret is needed — this is a public client (PKCE), and the app never asks for one.

## Google Drive setup

Google Drive needs its own Cloud Console OAuth client — same reasoning as OneDrive's app
registration: the app has no client ID/secret of its own baked in, so each install brings its own.

1. In the [Google Cloud Console](https://console.cloud.google.com), create (or pick) a project,
   then go to **APIs & Services → Library** and enable the **Google Drive API**.
2. Go to **APIs & Services → OAuth consent screen**. Choose **External** (unless you have a Google
   Workspace organization) and fill in the required fields. Add the **`.../auth/drive`** scope
   ("See, edit, create, and delete all of your Google Drive files") — the app needs the broad
   scope, not `drive.file`, since it syncs whatever folder you point it at, not files picked one at
   a time through a picker. While the app is in "Testing" publishing status, add your own Google
   account under **Test users**, or sign-in will be refused.
3. Go to **APIs & Services → Credentials → Create Credentials → OAuth client ID**. Application
   type: **Desktop app**. Any name.
4. Copy the **Client ID** and **Client secret** from the credential's details (Google still issues
   a secret for a Desktop app client, even though it isn't required to stay confidential for this
   client type the way a web-app secret would be).
5. In the app, go to **Settings → Connection → Google Drive** and paste both into "OAuth client ID"
   and "OAuth client secret", then click the sign-in button.

Because this app requests the broad `drive` scope, sign-in shows Google's "unverified app" warning
screen while the OAuth client stays in "Testing" status — click through it (Advanced → Go to
{app name} (unsafe)) the same way you would for any other personal-use OAuth client that hasn't
gone through Google's verification process.

## Dropbox setup

Dropbox needs its own app, registered in your own Dropbox account — the same reasoning as OneDrive
and Google Drive: the app has no key of its own baked in, so each install brings its own. Dropbox
uses a public client (PKCE), so you only need the **App key**; the app never asks for a secret.

1. Open the [Dropbox App Console](https://www.dropbox.com/developers/apps) and choose **Create
   app**. Pick **Scoped access**, then **Full Dropbox** (not "App folder": the app syncs whatever
   folders you point it at, which an app folder cannot see). Give it any name; Dropbox requires it
   to be unique.
2. On the app's **Permissions** tab, tick these six scopes and click **Submit**. Do this before you
   sign in for the first time: changing the scopes later makes Dropbox ask for a fresh sign-in.
   - `account_info.read`
   - `files.metadata.read` and `files.metadata.write`
   - `files.content.read` and `files.content.write`
   - `sharing.write`
3. On the **Settings** tab, add this exact **Redirect URI** and click **Add**:
   `http://127.0.0.1:53682/`. The port is fixed, because Dropbox matches the registered address
   exactly. If another program is using port 53682 when you sign in, the app says so instead of
   waiting.
4. Copy the **App key** from the same tab. You do not need the App secret.
5. In the app, go to **Settings → Dropbox** and paste the key into "App key", then click the
   sign-in button. Your browser opens on a Dropbox page; click **Allow**, and the app finishes
   signing in.

The app asks Dropbox for a refresh token, so it renews its 4-hour access token on its own and you
stay signed in. The session is kept in `dropbox-token.json` in the app's settings folder, readable
only by you; as with the other providers it is stored unencrypted. Signing out revokes the token at
Dropbox as well as deleting that file.

## Linux Build and Installation

To build and package the application for Linux:

```bash
./scripts/publish-linux.sh
```

This creates a standalone package and a tarball in `artifacts/linux-x64/`.

To install the application to your local system (includes desktop entry and icon integration):

```bash
./scripts/install-linux.sh
```

The app will be installed to `~/.local/share/MyPersonalDrive`.

## Notes

- Browsing starts at the active provider's own root — `/my-files` for Proton Drive, `/` for
  OneDrive and Google Drive.
- File operations are delegated to the Proton Drive CLI (Proton), Microsoft Graph (OneDrive), or
  the Google Drive API (Google Drive).
- The UI shows the current CLI command / HTTP request and live output in the bottom console panel.
