# Excel Playlists for Jellyfin

A Jellyfin **12.4** plugin that turns an Excel workbook into Jellyfin playlists.
Each worksheet becomes a playlist owned by a chosen user, and every row is
matched to a library item so the playlist is ready to play.

- **Plugin GUID:** `3f9c1a72-6b48-4e5f-9a21-8d7c6b5a4e3f`
- **Current version:** 1.0.14
- **Requires:** Jellyfin 12.4 (net10.0)

---

## Overview

Point the plugin at an `.xlsx` workbook and it keeps a matching playlist in
sync with that file — the workbook is the source of truth:

1. **Parse** — the workbook is opened with ClosedXML. The **sheet name becomes
   the playlist name**. Rows are read in order, honoring the `Playlist order`
   column when present.
2. **Match** — every row is located in your library. The **IMDb id is the
   primary locator** (matching the Jellyfin recommendation that folders/files
   carry the IMDb id in their name), with **name matching as the fallback** —
   including for rows that share a duplicate IMDb id, which fail over to name
   matching.
3. **Create / update / skip** — playlists are created or updated under the
   target user. **Unchanged playlists are skipped entirely** via a SHA-256
   fingerprint of the workbook contents, so a sync against an unchanged file
   produces one log line per playlist and does no library work.

Two workbook layouts are supported; see [Workbook format](#workbook-format).

## How to install

### Option A — from the plugin repository (recommended)

1. In Jellyfin, open **Dashboard → Plugins → Repositories**.
2. Add a repository with the URL:
   `https://raw.githubusercontent.com/MrSheep110/ExceltoPlaylist-Jellyfin/main/manifest.json`
3. Open **Catalog**, find **Excel Playlists**, and click **Install**.
4. **Restart the Jellyfin server.** The plugin appears in the sidebar and its
   settings page becomes available.

### Option B — manual install (for testing)

1. Download `ExcelPlaylists-1.0.14.zip` from the
   [releases page](https://github.com/MrSheep110/ExceltoPlaylist-Jellyfin/releases).
2. Extract its contents into the Jellyfin server's plugin folder:
   - Windows: `%ProgramData%\Jellyfin\Plugins\excelplaylists`
   - Linux/Docker: `/config/plugins/excelplaylists` (create it if needed)
3. Restart Jellyfin.

### Option C — build from source

```powershell
dotnet build src\Jellyfin.Plugin.ExcelPlaylists\Jellyfin.Plugin.ExcelPlaylists.csproj -c Release
```

Copy the plugin dll plus its third-party dependencies (everything in the
build output **except** `Jellyfin.*.dll`, `MediaBrowser.*.dll`,
`Emby.Naming.dll`, `Microsoft.Extensions.*.dll`,
`Microsoft.EntityFrameworkCore*.dll`, `NEbml.Core.dll`) into the server's
plugin folder, then restart. Requires the .NET 10 SDK; the target framework
must stay **net10.0** for Jellyfin 12.4.

## Usage

### First-run setup

1. Go to the plugin's settings page (sidebar entry **Excel Playlists**, or
   Dashboard → Plugins → Excel Playlists).
2. Set the **Excel file path** (the path as seen by the Jellyfin server — e.g.
   a mounted media path like `/media/Playlists.xlsx`).
3. Choose the **target user** from the dropdown — playlists are created under
   that user's account.
4. Optionally set a **library filter** and a **log file path** (recommended
   while setting things up — every sync decision is written there).
5. Click **Sync now**. On later runs the workbook is only processed when it
   has actually changed.

### Everyday use

- Edit the workbook in Excel, save it, then **Sync now** (or let auto-sync
  pick it up).
- The settings page's **playlist table** shows every active playlist for the
  target user with its item count and playlist id, and a **Remove** button
  for deleting stale playlists (deletes the playlist only, never the media).
- **Auto-sync** can be enabled with a custom interval (minutes); interval
  changes take effect after a server restart.

### Key features

- **Sheet name = playlist name.** No extra bookkeeping needed.
- **IMDb-first matching** with graceful **name fallback**, plus
  **duplicate-IMDb failover**: when several rows share one IMDb id, all of
  them resolve by name so duplicate rows aren't collapsed onto one item.
- **Season/Episode awareness** — season/episode columns limit matching to the
  specific episodes listed, and an **Absolute Episode #** column is supported
  for absolute-numbered series (e.g. Naruto).
- **Skip-unchanged** — a SHA-256 fingerprint of each workbook's rows is
  persisted in the plugin data folder; unchanged playlists are skipped before
  any library lookup runs.
- **Quiet logs** — per-row failover warnings collapse to one line per show,
  and an unchanged sync writes exactly one line per playlist.
- **Log file output** to any path the server can write to.
- **Order preserved** via the `Playlist order` column; duplicate matches of
  the same item within one playlist are skipped and counted.
- **API:** `POST /ExcelPlaylists/Sync` runs a sync and returns a JSON report
  (rows read, items matched, duplicates skipped, unmatched rows, playlist id,
  created vs updated).

## Workbook format

Header names are matched **case-insensitively** after normalization
(punctuation and spaces ignored), so `IMDB ID`, `Imdb`, etc. all work.
Unknown columns are ignored.

**Layout A — one worksheet per playlist.** The worksheet name becomes the
playlist name. Recognized columns:

| Column | Also accepted as | Purpose |
|---|---|---|
| `Playlist order` | `Order` | Sort position within the playlist |
| `IMDB ID` | `IMDB` | Primary locator (e.g. `tt0120915`) |
| `Season #` | | Restrict matching to a season |
| `Episode #` | | Restrict matching to an episode |
| `Absolute Episode #` | | Absolute numbering for absolute-numbered series |
| `Name of Move/Show` | `Title`, `Track`, `Song`, `Name` | Fallback locator |
| `Artist` | `Album Artist`, `Performer` | Audio matching |
| `Album` | | Audio matching |
| `Id` | `ItemId`, `Guid` | Exact Jellyfin item id (fastest, unambiguous) |

**Layout B — one worksheet with a `Playlist` column.** Rows are grouped by
the `Playlist` column value; each distinct value becomes a playlist.

Example workbooks are included in the repository:
[Example Playlist imput.xlsx](Example%20Playlist%20imput.xlsx) and
[naruto-test.xlsx](naruto-test.xlsx).

## Notes

- Playlists are created as video playlists when every matched item is a video,
  otherwise as audio playlists.
- Re-running a sync updates existing playlists in place (same name = same
  playlist), so the Excel file stays the source of truth.
- Unmatched rows are reported in the sync response, in the playlist table,
  and in the log file.
- Logging failures never break a sync.