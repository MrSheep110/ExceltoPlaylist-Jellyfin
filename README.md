# Jellyfin Excel Playlists

A Jellyfin 12.4 plugin that reads an Excel workbook and creates/updates
Jellyfin playlists under a chosen user.

## How it works

1. **Parse** — The plugin opens the configured `.xlsx` workbook with ClosedXML.
   Two spreadsheet layouts are supported (see below).
2. **Scan** — Each row is matched against the library via `ILibraryManager`:
   the **IMDb id is the primary locator** (e.g. `tt0120915`, matched against
   each item's `ProviderIds["Imdb"]`), falling back to **name matching** when
   no IMDb id is present or the lookup fails.
3. **Create/Update** — For each playlist group the plugin either updates the
   existing playlist with the same name (via `IPlaylistManager`) or creates a
   new one owned by the target user.

## Supported Excel layouts

Header names are matched case-insensitively after normalization (punctuation
and spaces ignored), so `IMDB ID`, `Season #`, `Episode #` etc. all work.
Unknown columns are ignored.

**Layout A — one worksheet per playlist.** The worksheet name becomes the
playlist name. Recognized columns: `Playlist`, `Order`/`Playlist order`,
`IMDB ID` (also `IMDB`), `Season #`, `Episode #`, `Artist` (also `Album
Artist`, `Performer`), `Album`, `Title` (also `Track`, `Song`, `Name`,
`Name of Move/Show With Episode Number`), `Id`.

**Layout B — one worksheet, `Playlist` column.** Rows are grouped by the
`Playlist` column value; each distinct value becomes a playlist.

Matching priority per row:

1. Explicit `Id`/`ItemId`/`Guid` column, if present — used directly as the
   Jellyfin item id (fastest, unambiguous).
2. **IMDb id** — matched against the item's IMDb provider id across movies,
   episodes, series, audio, music videos and albums.
3. **Name fallback** — Title-based matching when no IMDb id resolves.
4. **Duplicate-IMDb failover** — when two or more rows of the same playlist
carry the same IMDb id, none of them can be trusted to that id: every row
sharing the duplicate fails over to **name matching**. If name matching finds
nothing, the shared-IMDb item is used as a last resort so the row is never
silently dropped (the duplicate guard then applies).

Rows are sorted by the `Order` column when present, and duplicate matches of
the same library item within one playlist are skipped (counted in the sync
report).

An example workbook is included: [Example Playlist imput.xlsx](Example%20Playlist%20imput.xlsx).

## Build

```powershell
dotnet build src\Jellyfin.Plugin.ExcelPlaylists\Jellyfin.Plugin.ExcelPlaylists.csproj -c Release
```

Target framework: **net10.0** (required — Jellyfin 12.4 packages only support
net10.0). Requires the .NET 10 SDK.

## Install (manual, for testing)

Option A — use the pre-packaged zip (easiest):

1. Unzip `ExcelPlaylists-<version>.zip` (at the project root, e.g. `ExcelPlaylists-1.0.1.zip`) into the Jellyfin
   server's `plugins\excelplaylists` folder (create it if needed). The zip
   already contains the plugin dll, a `meta.json` manifest, and all
   third-party dependencies, and excludes Jellyfin system assemblies.

Option B — build from source:

1. Build in Release.
2. Copy `bin\Release\net10.0\Jellyfin.Plugin.ExcelPlaylists.dll` into the
   Jellyfin server's `plugins\excelplaylists` folder **plus** its dependencies
   (`ClosedXML.dll`, `DocumentFormat.OpenXml.dll`, etc. — all files from the
   build output folder except `Jellyfin.*.dll`, `MediaBrowser.*.dll`,
   `Emby.Naming.dll`, `Microsoft.Extensions.*.dll`,
   `Microsoft.EntityFrameworkCore*.dll`, `NEbml.Core.dll`).
3. Restart Jellyfin.
4. Dashboard → Plugins → Excel Playlists: set the Excel file path, target
   user, optional library filter, optional sync interval, and optional log
   file path. When a log file path is set, the plugin appends a timestamped
   line per sync and per row match decision (IMDb hit, duplicate failover,
   name match, no match) to that file. Logging failures never break a sync.
5. Click **Run sync now**, or `POST /ExcelPlaylists/Sync` with an API key.

## API

- `POST /ExcelPlaylists/Sync` — runs a sync immediately and returns a JSON
  report (per playlist: rows read, items matched, duplicates skipped,
  unmatched rows, playlist id, created vs updated).

## Notes

- Playlists are created with `MediaType.Video` when every matched item is a
  video type, otherwise `MediaType.Audio`.
- Re-running the sync updates existing playlists in place (same name = same
  playlist), so the Excel file is the source of truth.
- Unmatched rows are reported in the sync response and logged.