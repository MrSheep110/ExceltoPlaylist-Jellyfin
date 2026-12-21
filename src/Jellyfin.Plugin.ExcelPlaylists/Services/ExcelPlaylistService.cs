using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ClosedXML.Excel;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.ExcelPlaylists.Logging;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Extensions;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Playlists;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ExcelPlaylists.Services;

/// <summary>
/// Parses an Excel workbook and creates/updates Jellyfin playlists for a user.
/// </summary>
public class ExcelPlaylistService : IExcelPlaylistService
{
    private readonly IUserManager _userManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IPlaylistManager _playlistManager;
    private readonly ILogger<ExcelPlaylistService> _logger;

    public ExcelPlaylistService(
        IUserManager userManager,
        ILibraryManager libraryManager,
        IPlaylistManager playlistManager,
        ILogger<ExcelPlaylistService> logger)
    {
        _userManager = userManager;
        _libraryManager = libraryManager;
        _playlistManager = playlistManager;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<SyncResultDto> RunAsync(CancellationToken cancellationToken = default)
    {
        var result = new SyncResultDto();

        var config = Plugin.Instance?.Configuration;
        if (config is null)
        {
            result.Success = false;
            result.Message = "Plugin configuration is not available.";
            return result;
        }

        FileLogger.Info($"Sync started. ExcelFilePath='{config.ExcelFilePath}', TargetUserName='{config.TargetUserName}', LibraryFilter='{config.LibraryFilter}'.");

        var excelPath = config.ExcelFilePath?.Trim().Trim('"') ?? string.Empty;
        if (string.IsNullOrEmpty(excelPath) || !File.Exists(excelPath))
        {
            FileLogger.Error($"Sync aborted: Excel file not found: '{excelPath}'.");
            result.Success = false;
            result.Message = $"Excel file not found: '{excelPath}'. Set the path in Dashboard > Plugins > Excel Playlists.";
            return result;
        }

        FileLogger.Info($"Excel file found: '{excelPath}' ({new FileInfo(excelPath).Length} bytes, modified {File.GetLastWriteTime(excelPath):yyyy-MM-dd HH:mm:ss}).");

        var user = ResolveTargetUser(config.TargetUserName);
        if (user is null)
        {
            FileLogger.Error("Sync aborted: target user could not be resolved.");
            result.Success = false;
            result.Message = string.IsNullOrEmpty(config.TargetUserName)
                ? "No users found on the server; create a user first or set a target user."
                : $"Target user '{config.TargetUserName}' was not found.";
            return result;
        }

        result.TargetUser = user.Username;
        FileLogger.Info($"Target user resolved: '{user.Username}' ({user.Id}).");

        List<ExcelPlaylistGroup> groups;
        try
        {
            groups = ParseWorkbook(excelPath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to parse Excel file {Path}", excelPath);
            FileLogger.Error($"Failed to parse '{excelPath}': {ex}");
            result.Success = false;
            result.Message = $"Failed to parse '{excelPath}': {ex.Message}";
            return result;
        }

        if (groups.Count == 0)
        {
            FileLogger.Error($"Sync aborted: no playlist rows found in '{excelPath}'.");
            result.Success = false;
            result.Message = $"No playlist rows found in '{excelPath}'.";
            return result;
        }

        FileLogger.Info($"Parsed '{excelPath}': {groups.Count} playlist group(s): {string.Join(", ", groups.Select(g => $"'{g.Name}' ({g.Rows.Count} rows)"))}.");

        var resolver = new ItemResolver(_libraryManager, _logger, config.LibraryFilter);

        // Change detection (1.0.13): fingerprints from the previous successful run.
        // 1.0.14: fingerprints are now computed from the parsed Excel rows themselves
        // (not from resolved library ids), so an unchanged sheet is skipped BEFORE
        // any per-row matching happens - no per-row log lines for unchanged playlists.
        var fingerprints = FingerprintStore.Load();

        foreach (var group in groups)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var excelFingerprint = ComputeExcelFingerprint(group);

            // Early skip (1.0.14): if the workbook rows for this playlist are identical
            // to the last run AND the playlist still exists on the server, log one
            // line and skip the whole group without touching any row.
            var previousFingerprint = fingerprints.TryGetValue(group.Name, out var stored) ? stored : null;
            var existingPlaylist = _playlistManager
                .GetPlaylists(user.Id)
                .FirstOrDefault(p => string.Equals(p.Name, group.Name, StringComparison.OrdinalIgnoreCase));

            if (existingPlaylist is not null
                && string.Equals(previousFingerprint, excelFingerprint, StringComparison.OrdinalIgnoreCase))
            {
                var skipEntry = new PlaylistSyncEntryDto
                {
                    Name = group.Name,
                    RowsRead = group.Rows.Count,
                    Unchanged = true,
                    PlaylistId = existingPlaylist.Id.ToString("N")
                };
                _logger.LogInformation(
                    "Excel playlist '{Playlist}': no change detected ({Count} row(s) identical to last sync); skipping.",
                    group.Name, group.Rows.Count);
                FileLogger.Info($"Playlist '{group.Name}': no change detected ({group.Rows.Count} row(s) identical to last sync) - skipped.");
                result.Playlists.Add(skipEntry);
                continue;
            }

            MarkImdbDuplicates(group);

            var entry = new PlaylistSyncEntryDto { Name = group.Name, RowsRead = group.Rows.Count };

            var matched = new List<BaseItem>();
            var seenIds = new HashSet<Guid>();
            var duplicates = 0;

            foreach (var row in group.Rows)
            {
                var item = resolver.Resolve(row);
                if (item is null)
                {
                    // One line per title per category (1.0.13 warning suppression).
                    if (resolver.Warnings.FirstOf("nomatch:" + ItemResolver.RowKey(row)))
                    {
                        FileLogger.Warn($"Playlist '{group.Name}', row '{row.Describe()}': NO MATCH in any library.");
                    }
                    entry.UnmatchedRows.Add(row.Describe());
                    continue;
                }

                if (!seenIds.Add(item.Id))
                {
                    FileLogger.Info($"Playlist '{group.Name}', row '{row.Describe()}': duplicate of an earlier match ('{item.Name}'); skipped.");
                    duplicates++;
                    continue; // same library item already in this playlist
                }

                matched.Add(item);
            }

            entry.ItemsMatched = matched.Count;
            entry.DuplicatesSkipped = duplicates;

            if (matched.Count == 0)
            {
                _logger.LogWarning(
                    "Excel playlist '{Playlist}': no rows could be matched to library items; playlist skipped.",
                    group.Name);
                FileLogger.Warn($"Playlist '{group.Name}': no rows matched; playlist skipped.");
                result.Playlists.Add(entry);
                continue;
            }

            var matchedIds = matched.Select(i => i.Id).ToList();
            var playlistMediaType = InferPlaylistMediaType(matched);

            var existing = existingPlaylist;

            if (existing is not null)
            {
                await _playlistManager.UpdatePlaylist(new PlaylistUpdateRequest
                {
                    Id = existing.Id,
                    UserId = user.Id,
                    Name = group.Name,
                    Ids = matchedIds
                }).ConfigureAwait(false);

                entry.PlaylistId = existing.Id.ToString("N");
                entry.Created = false;
                fingerprints[group.Name] = excelFingerprint;
                _logger.LogInformation(
                    "Excel playlist '{Playlist}': updated existing playlist {PlaylistId} with {Count} items.",
                    group.Name, entry.PlaylistId, matchedIds.Count);
                FileLogger.Info($"Playlist '{group.Name}': updated existing playlist {entry.PlaylistId} with {matchedIds.Count} item(s), {duplicates} duplicate(s) skipped, {entry.UnmatchedRows.Count} unmatched.");
            }
            else
            {
                var created = await _playlistManager.CreatePlaylist(new PlaylistCreationRequest
                {
                    Name = group.Name,
                    ItemIdList = matchedIds,
                    UserId = user.Id,
                    MediaType = playlistMediaType,
                    Public = false
                }).ConfigureAwait(false);

                entry.PlaylistId = created.Id;
                entry.Created = true;
                fingerprints[group.Name] = excelFingerprint;
                _logger.LogInformation(
                    "Excel playlist '{Playlist}': created playlist {PlaylistId} with {Count} items.",
                    group.Name, created.Id, matchedIds.Count);
                FileLogger.Info($"Playlist '{group.Name}': created playlist {created.Id} with {matchedIds.Count} item(s), {duplicates} duplicate(s) skipped, {entry.UnmatchedRows.Count} unmatched.");
            }

            result.Playlists.Add(entry);
        }

        // 1.0.13: keep the fingerprint store in sync with this run - forget
        // playlists that are no longer in the workbook so re-adding one rewrites it.
        var currentNames = new HashSet<string>(groups.Select(g => g.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var key in fingerprints.Keys.ToList())
        {
            if (!currentNames.Contains(key))
            {
                fingerprints.Remove(key);
            }
        }

        FingerprintStore.Save(fingerprints);

        var unchangedCount = result.Playlists.Count(e => e.Unchanged);
        FileLogger.Info($"Sync finished for user '{user.Username}': {result.Playlists.Count} playlist group(s) processed, {unchangedCount} unchanged (skipped).");
        if (resolver.Warnings.SuppressedCount > 0)
        {
            FileLogger.Info($"Warning suppression: {resolver.Warnings.SuppressedCount} repeated warning occurrence(s) collapsed to one line per title.");
        }

        result.Success = true;
        result.Message = $"Synced {result.Playlists.Count} playlist(s) for user '{user.Username}' ({unchangedCount} unchanged, skipped).";
        return result;
    }

    /// <summary>
    /// Flags rows whose IMDb id appears on more than one row of the same playlist.
    /// Those rows are not trustworthy for IMDb matching and fail over to name
    /// matching (see <see cref="ItemResolver.Resolve"/>).
    /// </summary>
    private void MarkImdbDuplicates(ExcelPlaylistGroup group)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in group.Rows)
        {
            var key = ItemResolver.NormalizeImdb(row.ImdbId);
            if (key is not null)
            {
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }
        }

        var flagged = 0;
        foreach (var row in group.Rows)
        {
            var key = ItemResolver.NormalizeImdb(row.ImdbId);
            row.ImdbDuplicate = key is not null && counts[key] > 1;
            if (row.ImdbDuplicate)
            {
                flagged++;
            }
        }

        if (flagged > 0)
        {
            _logger.LogWarning(
                "Excel playlist '{Playlist}': {Count} row(s) share duplicate IMDb ids; those rows will match by name instead.",
                group.Name, flagged);
            FileLogger.Warn($"Playlist '{group.Name}': {flagged} row(s) share duplicate IMDb ids; those rows fail over to name matching.");
        }
    }

    private User? ResolveTargetUser(string? targetUserName)
    {
        if (!string.IsNullOrWhiteSpace(targetUserName))
        {
            return _userManager.GetUserByName(targetUserName.Trim());
        }

        // No explicit target: fall back to the first user on the server.
        return _userManager.GetFirstUser();
    }

    /// <summary>
    /// Stable content fingerprint of a playlist group's parsed Excel rows (1.0.14 change
    /// detection). Hashes the meaningful cell content of every row (order, IMDb id, name,
    /// artist, album, season, episode, absolute episode) in row order, so any edit to the
    /// sheet changes the fingerprint while an untouched sheet does not.
    /// </summary>
    private static string ComputeExcelFingerprint(ExcelPlaylistGroup group)
    {
        var sb = new StringBuilder();
        sb.Append(group.Name).Append('\n');
        foreach (var row in group.Rows)
        {
            sb.Append(row.Order?.ToString() ?? string.Empty).Append('|')
              .Append(NormalizeForFingerprint(row.ImdbId)).Append('|')
              .Append(NormalizeForFingerprint(row.Title)).Append('|')
              .Append(NormalizeForFingerprint(row.Artist)).Append('|')
              .Append(NormalizeForFingerprint(row.Album)).Append('|')
              .Append(NormalizeForFingerprint(row.SeasonText)).Append('|')
              .Append(NormalizeForFingerprint(row.EpisodeText)).Append('|')
              .Append(NormalizeForFingerprint(row.AbsoluteEpisodeText)).Append('|')
              .Append(NormalizeForFingerprint(row.ItemIdText)).Append('\n');
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash);
    }

    /// <summary>
    /// Normalizes a cell value for fingerprinting: trimmed, case-folded.
    /// </summary>
    private static string NormalizeForFingerprint(string? value)
        => (value ?? string.Empty).Trim().ToLowerInvariant();

    /// <summary>
    /// Picks a playlist MediaType that fits the matched items: Video when every
    /// matched item is a video type, otherwise Audio.
    /// </summary>
    private static MediaType InferPlaylistMediaType(IEnumerable<BaseItem> items)
    {
        var videoKinds = new HashSet<BaseItemKind>
        {
            BaseItemKind.Movie,
            BaseItemKind.Episode,
            BaseItemKind.Series,
            BaseItemKind.Video
        };

        return items.All(i => videoKinds.Contains(i.GetBaseItemKind()))
            ? MediaType.Video
            : MediaType.Audio;
    }

    /// <summary>
    /// Parses the workbook into playlist groups. Each worksheet becomes one playlist,
    /// unless a "Playlist" column exists, in which case rows are grouped by that column
    /// (worksheets are then ignored for grouping purposes).
    /// </summary>
    private List<ExcelPlaylistGroup> ParseWorkbook(string path)
    {
        var groups = new List<ExcelPlaylistGroup>();

        using var workbook = new XLWorkbook(path);

        foreach (var worksheet in workbook.Worksheets)
        {
            var usedRowCount = worksheet.RowsUsed().Count();
            FileLogger.Info($"Parsing sheet '{worksheet.Name}': {usedRowCount} used row(s).");

            if (usedRowCount == 0)
            {
                continue;
            }

            var rows = worksheet.RowsUsed().Skip(1); // first row = header
            if (!rows.Any())
            {
                FileLogger.Warn($"Sheet '{worksheet.Name}' contains only a header row; nothing to parse.");
                continue;
            }

            // Map normalized header names to column indices.
            var headerRow = worksheet.RowsUsed().First();
            var columns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var cell in headerRow.Cells())
            {
                var header = NormalizeHeader(cell.GetString());
                if (!string.IsNullOrEmpty(header) && !columns.ContainsKey(header))
                {
                    columns[header] = cell.Address.ColumnNumber;
                }
            }

            var playlistCol = FindColumn(columns, "playlist", "playlistname", "list");
            var orderCol = FindColumn(columns, "playlistorder", "order", "no", "number", "index", "sequence", "seq");
            var imdbCol = FindColumn(columns, "imdbid", "imdb", "imdbnumber", "imdbids", "imdbidnumber");
            var artistCol = FindColumn(columns, "artist", "artists", "albumartist", "performer");
            var albumCol = FindColumn(columns, "album", "release");
            var titleCol = FindColumn(columns, "title", "tracktitle", "song", "track", "name", "nameofmoveshowwithepisodenumber");
            var seasonCol = FindColumn(columns, "season", "seasonnum", "seasonnumber");
            var episodeCol = FindColumn(columns, "episode", "episodenum", "episodenumber");
            var absoluteEpisodeCol = FindColumn(columns, "absoluteepisode", "absoluteepisodenumber", "absoluteepisodeindex", "absolutenumber");
            var idCol = FindColumn(columns, "id", "itemid", "itemidnumber", "guid");

            FileLogger.Info(
                $"Sheet '{worksheet.Name}' headers: [{string.Join(" | ", headerRow.Cells().Select(c => c.GetString()).Where(h => !string.IsNullOrWhiteSpace(h)))}] " +
                $"mapped: Playlist={playlistCol?.ToString() ?? "-"}, Order={orderCol?.ToString() ?? "-"}, Imdb={imdbCol?.ToString() ?? "-"}, Artist={artistCol?.ToString() ?? "-"}, Album={albumCol?.ToString() ?? "-"}, Title={titleCol?.ToString() ?? "-"}, Season={seasonCol?.ToString() ?? "-"}, Episode={episodeCol?.ToString() ?? "-"}, AbsoluteEpisode={absoluteEpisodeCol?.ToString() ?? "-"}, Id={idCol?.ToString() ?? "-"}");

            if (playlistCol is null && imdbCol is null && artistCol is null && albumCol is null && titleCol is null && idCol is null)
            {
                _logger.LogWarning(
                    "Excel sheet '{Sheet}': no recognizable columns (expected Playlist/Title/IMDB/Id). Headers found: {Headers}",
                    worksheet.Name, string.Join(", ", headerRow.Cells().Select(c => c.GetString()).Where(h => !string.IsNullOrWhiteSpace(h))));
                continue;
            }

            var group = playlistCol is null
                ? new ExcelPlaylistGroup { Name = worksheet.Name }
                : null;

            var groupsByName = new Dictionary<string, ExcelPlaylistGroup>(StringComparer.OrdinalIgnoreCase);

            foreach (var row in rows)
            {
                var excelRow = new ExcelRow
                {
                    Playlist = playlistCol is null ? worksheet.Name : GetCellString(row, playlistCol.Value),
                    Order = ParseOrder(GetCellString(row, orderCol)),
                    Artist = GetCellString(row, artistCol),
                    Album = GetCellString(row, albumCol),
                    Title = GetCellString(row, titleCol),
                    ImdbId = GetCellString(row, imdbCol),
                    SeasonText = GetCellString(row, seasonCol),
                    EpisodeText = GetCellString(row, episodeCol),
                    AbsoluteEpisodeText = GetCellString(row, absoluteEpisodeCol),
                    ItemIdText = GetCellString(row, idCol)
                };

                if (string.IsNullOrEmpty(excelRow.Playlist)
                    && string.IsNullOrEmpty(excelRow.Title)
                    && string.IsNullOrEmpty(excelRow.Artist)
                    && string.IsNullOrEmpty(excelRow.Album)
                    && string.IsNullOrEmpty(excelRow.ImdbId)
                    && string.IsNullOrEmpty(excelRow.ItemIdText))
                {
                    continue; // fully empty row
                }

                if (group is null)
                {
                    if (string.IsNullOrEmpty(excelRow.Playlist))
                    {
                        continue;
                    }

                    if (!groupsByName.TryGetValue(excelRow.Playlist, out var existingGroup))
                    {
                        existingGroup = new ExcelPlaylistGroup { Name = excelRow.Playlist };
                        groupsByName[excelRow.Playlist] = existingGroup;
                        groups.Add(existingGroup);
                    }

                    group = existingGroup;
                }

                group.Rows.Add(excelRow);
            }

            // Sheets without a Playlist column form a single sheet-named group;
            // register it now that its rows have been collected.
            if (group is not null && group.Rows.Count > 0 && !groups.Contains(group))
            {
                groups.Add(group);
            }
        }

        // Honour an explicit order column when present (stable sort keeps row order
        // for rows without a number).
        foreach (var group in groups)
        {
            if (group.Rows.Any(r => r.Order is not null))
            {
                var sorted = group.Rows.OrderBy(r => r.Order ?? int.MaxValue).ToList();
                group.Rows.Clear();
                group.Rows.AddRange(sorted);
            }
        }

        foreach (var g in groups)
        {
            FileLogger.Info($"Playlist '{g.Name}': {g.Rows.Count} row(s) parsed from Excel.");
        }

        FileLogger.Info($"Workbook parse complete: {groups.Count} playlist group(s), {groups.Sum(g => g.Rows.Count)} row(s) total.");

        return groups.Where(g => g.Rows.Count > 0).ToList();
    }

    private static int? ParseOrder(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return int.TryParse(text, out var n) ? n : null;
    }

    /// <summary>
    /// Normalizes a header for matching: lowercase, letters and digits only.
    /// "IMDB ID" -> "imdbid", "Playlist order" -> "playlistorder".
    /// </summary>
    private static string NormalizeHeader(string header)
    {
        if (string.IsNullOrWhiteSpace(header))
        {
            return string.Empty;
        }

        var buffer = new char[header.Length];
        var length = 0;
        foreach (var ch in header)
        {
            if (char.IsLetterOrDigit(ch))
            {
                buffer[length++] = char.ToLowerInvariant(ch);
            }
        }

        return new string(buffer, 0, length);
    }

    private static int? FindColumn(Dictionary<string, int> columns, params string[] names)
    {
        foreach (var name in names)
        {
            if (columns.TryGetValue(name, out var index))
            {
                return index;
            }
        }

        return null;
    }

    private static string GetCellString(IXLRow row, int? columnNumber)
    {
        if (columnNumber is null)
        {
            return string.Empty;
        }

        try
        {
            return row.Cell(columnNumber.Value).GetString().Trim();
        }
        catch
        {
            return string.Empty;
        }
    }
}