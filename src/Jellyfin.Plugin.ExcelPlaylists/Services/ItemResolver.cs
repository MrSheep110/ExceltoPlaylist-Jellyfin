using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.ExcelPlaylists.Logging;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ExcelPlaylists.Services;

/// <summary>
/// Resolves Excel rows to Jellyfin library items.
/// Matching priority per row:
///   1. Explicit Id/Guid column.
///   2. IMDb id (primary locator; matches the "Imdb" provider id on library items).
///      Rows whose IMDb id is duplicated by another row in the same playlist skip
///      this step and fail over to name matching (see <see cref="ExcelRow.ImdbDuplicate"/>).
///   3. Artist + Title (artist resolved to an artist id, title matched exactly).
///   4. Album + Title.
///   5. Title only (exact name match; first hit wins, ambiguity logged).
///   Last resort for fail-over rows: the duplicated IMDb match, so a row is never
///      silently dropped because its name did not match.
/// </summary>
public class ItemResolver
{
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger _logger;
    private readonly string _libraryFilter;

    private readonly Dictionary<string, Guid?> _artistIdCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Guid?> _albumIdCache = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, List<BaseItem>>? _imdbIndex;

    /// <summary>
    /// Episode index: series name (lower-case key) -> every Episode item in that series.
    /// Used for selective Season/Episode matching (see <see cref="NarrowToEpisode"/>).
    /// </summary>
    private Dictionary<string, List<BaseItem>>? _episodeIndex;

    /// <summary>
    /// Collapses repeated warnings so each distinct title logs at most one line
    /// per warning category (1.0.13 housekeeping). Exposed so the sync service
    /// can share it for its own per-row warnings.
    /// </summary>
    private readonly WarnOnceTracker _warn = new();

    /// <summary>
    /// Item types searched when matching by name (fallback path).
    /// </summary>
    private static readonly BaseItemKind[] NameSearchTypes =
    {
        BaseItemKind.Movie,
        BaseItemKind.Episode,
        BaseItemKind.Series,
        BaseItemKind.Audio,
        BaseItemKind.MusicVideo,
        BaseItemKind.MusicAlbum
    };

    public ItemResolver(ILibraryManager libraryManager, ILogger logger, string libraryFilter)
    {
        _libraryManager = libraryManager;
        _logger = logger;
        _libraryFilter = libraryFilter ?? string.Empty;
    }

    /// <summary>
    /// Per-title warning tracker for this resolver instance (one line per title per category).
    /// </summary>
    public WarnOnceTracker Warnings => _warn;

    /// <summary>
    /// Stable per-row key used to dedupe warnings: the title when present, else the IMDb id.
    /// Internal so the sync service can reuse it for its own per-row warnings.
    /// </summary>
    internal static string RowKey(ExcelRow row) =>
        !string.IsNullOrWhiteSpace(row.Title) ? row.Title! : row.ImdbId ?? "?";

    /// <summary>
    /// Returns true the first time a warning category is seen for the given key; repeats are suppressed.
    /// </summary>
    private bool WarnOnce(string key) => _warn.FirstOf(key);

    public BaseItem? Resolve(ExcelRow row)
    {
        var item = ResolveCore(row);

        // Season/Episode narrowing: when the row specifies both a season and an
        // episode number, resolve the exact episode item instead of the series.
        return NarrowToEpisode(row, item);
    }

    private BaseItem? ResolveCore(ExcelRow row)
    {
        // 1. Explicit Jellyfin item id wins.
        var explicitId = row.TryParseItemId();
        if (explicitId is not null)
        {
            var byId = _libraryManager.GetItemById(explicitId.Value);
            if (byId is not null)
            {
                FileLogger.Info($"Row '{row.Describe()}': matched by explicit item id {explicitId} -> '{byId.Name}' ({byId.Id}).");
                return byId;
            }

            if (WarnOnce($"bad-id:{RowKey(row)}"))
            {
                _logger.LogWarning("Row references item id {ItemId} which does not exist in the library.", explicitId);
                FileLogger.Warn($"Row '{row.Describe()}': item id {explicitId} does not exist in the library; continuing with other strategies.");
            }
        }

        // 2. IMDb id is the primary locator — unless this row duplicates another
        //    row's IMDb id within the same playlist, in which case the id is not
        //    trustworthy and we fail over to name matching. The IMDb match is kept
        //    as a last resort so the row is never silently dropped.
        BaseItem? imdbLastResort = null;
        if (!string.IsNullOrWhiteSpace(row.ImdbId))
        {
            var byImdb = ResolveByImdb(row);
            if (byImdb is not null)
            {
                if (!row.ImdbDuplicate)
                {
                    return byImdb;
                }

                imdbLastResort = byImdb;
                // 1.0.14: one line per matched show, not one per row.
                if (WarnOnce($"imdb-dup:{byImdb.Name}"))
                {
                    _logger.LogInformation(
                        "'{Title}': IMDb id {Imdb} is duplicated by multiple rows in this playlist; failing over to name matching (IMDb match kept as last resort).",
                        byImdb.Name, row.ImdbId);
                    FileLogger.Info($"'{byImdb.Name}': duplicate IMDb id {row.ImdbId}; failing over to name matching (IMDb match kept as last resort).");
                }
            }
        }

        // 3+. Name-based fallback.
        var title = row.Title;
        if (string.IsNullOrEmpty(title) && string.IsNullOrEmpty(row.Artist) && string.IsNullOrEmpty(row.Album))
        {
            return imdbLastResort;
        }

        // Build the query.
        var query = new InternalItemsQuery
        {
            Recursive = true,
            IncludeItemTypes = NameSearchTypes
        };

        if (!string.IsNullOrEmpty(row.Artist))
        {
            var artistId = ResolveArtistId(row.Artist);
            if (artistId is not null)
            {
                query.ArtistIds = new[] { artistId.Value };
            }
        }

        if (!string.IsNullOrEmpty(row.Album))
        {
            var albumId = ResolveAlbumId(row.Album);
            if (albumId is not null)
            {
                query.AlbumIds = new[] { albumId.Value };
            }
        }

        if (!string.IsNullOrEmpty(title))
        {
            query.Name = title;
        }

        var results = SafeGetItemList(query);

        // Exact, case-insensitive title match when we have a title.
        if (!string.IsNullOrEmpty(title))
        {
            var exact = results
                .Where(i => string.Equals(i.Name, title, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (exact.Count == 1)
            {
                FileLogger.Info($"Row '{row.Describe()}': matched by exact name '{title}' -> '{exact[0].Name}' ({exact[0].Id}).");
                return exact[0];
            }

            if (exact.Count > 1)
            {
                if (WarnOnce($"name-ambiguous:{title}"))
                {
                    _logger.LogWarning(
                        "Row '{Describe}': {Count} items named '{Title}' matched; using the first one.",
                        row.Describe(), exact.Count, title);
                    FileLogger.Warn($"Row '{row.Describe()}': {exact.Count} items named '{title}' matched; using '{ApplyLibraryFilter(exact).FirstOrDefault()?.Name}'.");
                }
                return ApplyLibraryFilter(exact).FirstOrDefault();
            }
        }

        // No title (or nothing matched): if we filtered by artist/album only, take a single hit.
        if (string.IsNullOrEmpty(title) && results.Count == 1)
        {
            return results[0];
        }

        // Last resort for fail-over rows: the (duplicated) IMDb match, rather than
        // losing the row entirely.
        if (imdbLastResort is not null)
        {
            if (WarnOnce($"last-resort:{RowKey(row)}"))
            {
                _logger.LogWarning(
                    "Row '{Describe}': name matching found no item; falling back to the shared IMDb id {Imdb}.",
                    row.Describe(), row.ImdbId);
                FileLogger.Warn($"Row '{row.Describe()}': name matching found nothing; last-resort IMDb match '{imdbLastResort.Name}' ({imdbLastResort.Id}) used.");
            }
            return imdbLastResort;
        }

        return null;
    }

    /// <summary>
    /// Matches a row to a library item via its IMDb provider id.
    /// </summary>
    private BaseItem? ResolveByImdb(ExcelRow row)
    {
        var index = GetImdbIndex();
        var key = NormalizeImdb(row.ImdbId);
        if (key is null)
        {
            if (WarnOnce($"bad-imdb:{RowKey(row)}"))
            {
                _logger.LogWarning(
                    "Row '{Describe}': IMDb value '{Imdb}' does not look like an IMDb id (expected e.g. tt0120915).",
                    row.Describe(), row.ImdbId);
            }
            return null;
        }

        if (!index.TryGetValue(key, out var candidates) || candidates.Count == 0)
        {
            if (WarnOnce($"imdb-missing:{key}"))
            {
                _logger.LogWarning(
                    "Row '{Describe}': no library item found with IMDb id {Imdb}.",
                    row.Describe(), row.ImdbId);
            }
            return null;
        }

        if (candidates.Count == 1)
        {
            return candidates[0];
        }

        if (WarnOnce($"imdb-dup:{key}"))
        {
            _logger.LogWarning(
                "Row '{Describe}': {Count} library items share IMDb id {Imdb}; using the first one.",
                row.Describe(), candidates.Count, row.ImdbId);
        }
        return ApplyLibraryFilter(candidates).FirstOrDefault();
    }

    /// <summary>
    /// Builds (once per sync) an index of IMDb id -> library items using the
    /// "Imdb" provider id stored on each item.
    /// </summary>
    private Dictionary<string, List<BaseItem>> GetImdbIndex()
    {
        if (_imdbIndex is not null)
        {
            return _imdbIndex;
        }

        var index = new Dictionary<string, List<BaseItem>>(StringComparer.OrdinalIgnoreCase);

        var query = new InternalItemsQuery
        {
            Recursive = true,
            IncludeItemTypes = NameSearchTypes
        };

        foreach (var item in SafeGetItemList(query))
        {
            if (item.ProviderIds is null || item.ProviderIds.Count == 0)
            {
                continue;
            }

            if (!item.ProviderIds.TryGetValue("Imdb", out var imdb) || string.IsNullOrWhiteSpace(imdb))
            {
                continue;
            }

            var key = NormalizeImdb(imdb);
            if (key is null)
            {
                continue;
            }

            if (!index.TryGetValue(key, out var list))
            {
                list = new List<BaseItem>();
                index[key] = list;
            }

            list.Add(item);
        }

        _logger.LogInformation("Built IMDb index with {Count} distinct IMDb ids from the library.", index.Count);
        _imdbIndex = index;
        return _imdbIndex;
    }

    /// <summary>
    /// Extracts the first integer from free text: "1", "01", "Season 1", "S01", "Ep 5".
    /// </summary>
    public static int? TryParseNumber(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var match = System.Text.RegularExpressions.Regex.Match(text, @"[0-9]+");
        return match.Success && int.TryParse(match.Value, out var n) ? n : null;
    }

    /// <summary>
    /// When the row carries an absolute (series-wide) episode number, or BOTH a
    /// Season and an Episode number, replace the resolved item with the exact
    /// episode from its series. An absolute number takes priority over the
    /// Season/Episode pair. Rows with neither pass through unchanged (movie-style
    /// rows keep matching whole items).
    /// </summary>
    private BaseItem? NarrowToEpisode(ExcelRow row, BaseItem? candidate)
    {
        var absolute = TryParseNumber(row.AbsoluteEpisodeText);
        if (absolute is not null)
        {
            return ResolveAbsoluteEpisode(row, candidate, absolute.Value);
        }

        var season = TryParseNumber(row.SeasonText);
        var episode = TryParseNumber(row.EpisodeText);

        if (season is null && episode is null)
        {
            return candidate;
        }

        if (season is null || episode is null)
        {
            if (WarnOnce($"partial-se:{RowKey(row)}"))
            {
                FileLogger.Warn($"Row '{row.Describe()}': only one of Season/Episode given (Season='{row.SeasonText}', Episode='{row.EpisodeText}'); no episode selection applied to '{candidate?.Name}'.");
            }
            return candidate;
        }

        if (candidate is null)
        {
            if (WarnOnce($"nomatch-ep:{RowKey(row)}"))
            {
                FileLogger.Warn($"Row '{row.Describe()}': requests S{season:D2}E{episode:D2} but the show could not be matched at all; row skipped.");
            }
            return null;
        }

        // Find the series that owns the candidate item.
        string seriesName;
        if (candidate is Episode candidateEpisode)
        {
            seriesName = candidateEpisode.SeriesName ?? string.Empty;
        }
        else if (candidate.GetBaseItemKind() == BaseItemKind.Series)
        {
            seriesName = candidate.Name;
        }
        else
        {
            if (WarnOnce($"not-series:{RowKey(row)}"))
            {
                FileLogger.Warn($"Row '{row.Describe()}': requests S{season:D2}E{episode:D2} but the match '{candidate.Name}' is not a series or episode; using it as-is.");
            }
            return candidate;
        }

        if (string.IsNullOrWhiteSpace(seriesName))
        {
            if (WarnOnce($"no-series-name:{RowKey(row)}"))
            {
                FileLogger.Warn($"Row '{row.Describe()}': requests S{season:D2}E{episode:D2} but the series name of '{candidate.Name}' is unknown; using the matched item as-is.");
            }
            return candidate;
        }

        var index = GetEpisodeIndex();
        if (!index.TryGetValue(seriesName, out var allEpisodes) || allEpisodes.Count == 0)
        {
            if (WarnOnce($"no-episodes:{RowKey(row)}"))
            {
                FileLogger.Warn($"Row '{row.Describe()}': requests S{season:D2}E{episode:D2} of '{seriesName}' but the series has no episode items indexed; row skipped.");
            }
            return null;
        }

        var exact = allEpisodes
            .Where(e =>
            {
                var ep = e as Episode;
                return ep is not null && ep.ParentIndexNumber == season && ep.IndexNumber == episode;
            })
            .ToList();

        if (exact.Count == 1)
        {
            FileLogger.Info($"Row '{row.Describe()}': narrowed to episode S{season:D2}E{episode:D2} of '{seriesName}' -> '{exact[0].Name}' ({exact[0].Id}).");
            return exact[0];
        }

        if (exact.Count > 1)
        {
            if (WarnOnce($"dup-ep:{RowKey(row)}"))
            {
                FileLogger.Warn($"Row '{row.Describe()}': {exact.Count} episodes named S{season:D2}E{episode:D2} of '{seriesName}' found; using the first one.");
            }
            return exact[0];
        }

        if (WarnOnce($"ep-missing:{RowKey(row)}"))
        {
            FileLogger.Warn($"Row '{row.Describe()}': episode S{season:D2}E{episode:D2} of '{seriesName}' not found in the library; row skipped.");
        }
        return null;
    }

    /// <summary>
    /// Resolves an absolute (series-wide) episode number against the library.
    /// Seasons of the series are ordered by their stored season number; the
    /// (absolute-N)th episode is the Nth episode (by IndexNumber position) of
    /// whichever season it lands in once per-season episode counts are
    /// accumulated. E.g. with seasons of 33/48/48 episodes, absolute #34 is the
    /// 1st episode of the second season. Works whether the library numbers
    /// episodes per-season or absolutely.
    /// </summary>
    private BaseItem? ResolveAbsoluteEpisode(ExcelRow row, BaseItem? candidate, int absolute)
    {
        if (absolute < 1)
        {
            if (WarnOnce($"abs-invalid:{RowKey(row)}"))
            {
                FileLogger.Warn($"Row '{row.Describe()}': absolute episode #{absolute} is not a positive number; row skipped.");
            }
            return null;
        }

        if (candidate is null)
        {
            if (WarnOnce($"nomatch-abs:{RowKey(row)}"))
            {
                FileLogger.Warn($"Row '{row.Describe()}': requests absolute episode #{absolute} but the series could not be matched at all; row skipped.");
            }
            return null;
        }

        string seriesName;
        if (candidate is Episode candidateEpisode)
        {
            seriesName = candidateEpisode.SeriesName ?? string.Empty;
        }
        else if (candidate.GetBaseItemKind() == BaseItemKind.Series)
        {
            seriesName = candidate.Name;
        }
        else
        {
            if (WarnOnce($"not-series-abs:{RowKey(row)}"))
            {
                FileLogger.Warn($"Row '{row.Describe()}': requests absolute episode #{absolute} but the match '{candidate.Name}' is not a series or episode; using it as-is.");
            }
            return candidate;
        }

        if (string.IsNullOrWhiteSpace(seriesName))
        {
            if (WarnOnce($"no-series-name-abs:{RowKey(row)}"))
            {
                FileLogger.Warn($"Row '{row.Describe()}': requests absolute episode #{absolute} but the series name of '{candidate.Name}' is unknown; using the matched item as-is.");
            }
            return candidate;
        }

        var index = GetEpisodeIndex();
        if (!index.TryGetValue(seriesName, out var allEpisodes) || allEpisodes.Count == 0)
        {
            if (WarnOnce($"no-episodes-abs:{RowKey(row)}"))
            {
                FileLogger.Warn($"Row '{row.Describe()}': requests absolute episode #{absolute} of '{seriesName}' but the series has no episode items indexed; row skipped.");
            }
            return null;
        }

        // Group the series' episodes by season, seasons in ascending order.
        var seasonGroups = allEpisodes
            .GroupBy(e => (e as Episode)?.ParentIndexNumber ?? 1)
            .OrderBy(g => g.Key)
            .Select(g => new { Season = g.Key, Episodes = g.OrderBy(e => (e as Episode)?.IndexNumber ?? int.MaxValue).ToList() })
            .ToList();

        var remaining = absolute;
        foreach (var group in seasonGroups)
        {
            if (remaining <= group.Episodes.Count)
            {
                var ep = group.Episodes[remaining - 1] as Episode;
                if (ep is not null)
                {
                    FileLogger.Info($"Row '{row.Describe()}': absolute episode #{absolute} of '{seriesName}' resolved to season {group.Season} -> '{ep.Name}' ({ep.Id}).");
                    return ep;
                }
            }

            remaining -= group.Episodes.Count;
        }

        if (WarnOnce($"abs-exceeds:{RowKey(row)}"))
        {
            FileLogger.Warn($"Row '{row.Describe()}': absolute episode #{absolute} of '{seriesName}' exceeds the series episode count ({allEpisodes.Count}); row skipped.");
        }
        return null;
    }

    /// <summary>
    /// Builds (once per sync) an index of series name -> episode items, so rows
    /// with Season/Episode values can be narrowed to the exact episode.
    /// </summary>
    private Dictionary<string, List<BaseItem>> GetEpisodeIndex()
    {
        if (_episodeIndex is not null)
        {
            return _episodeIndex;
        }

        var index = new Dictionary<string, List<BaseItem>>(StringComparer.OrdinalIgnoreCase);

        var query = new InternalItemsQuery
        {
            Recursive = true,
            IncludeItemTypes = new[] { BaseItemKind.Episode }
        };

        foreach (var episode in SafeGetItemList(query))
        {
            var seriesName = (episode as Episode)?.SeriesName;
            if (string.IsNullOrWhiteSpace(seriesName))
            {
                continue;
            }

            if (!index.TryGetValue(seriesName, out var list))
            {
                list = new List<BaseItem>();
                index[seriesName] = list;
            }

            list.Add(episode);
        }

        _logger.LogInformation("Built episode index covering {Series} series and {Episodes} episode(s).", index.Count, index.Values.Sum(v => v.Count));
        FileLogger.Info($"Built episode index: {index.Count} series, {index.Values.Sum(v => v.Count)} episode item(s).");
        _episodeIndex = index;
        return _episodeIndex;
    }

    /// <summary>
    /// Normalizes an IMDb value to "tt#######" (lowercase). Accepts values that
    /// merely contain a tt-id, e.g. from a folder/file name.
    /// </summary>
    public static string? NormalizeImdb(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var match = System.Text.RegularExpressions.Regex.Match(value, @"tt[0-9]{6,}", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success ? match.Value.ToLowerInvariant() : null;
    }

    private List<BaseItem> SafeGetItemList(InternalItemsQuery query)
    {
        try
        {
            return _libraryManager.GetItemList(query).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Library query failed; treating as no match.");
            return new List<BaseItem>();
        }
    }

    private List<BaseItem> ApplyLibraryFilter(List<BaseItem> items)
    {
        if (string.IsNullOrWhiteSpace(_libraryFilter))
        {
            return items;
        }

        var allowed = _libraryFilter
            .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (allowed.Length == 0)
        {
            return items;
        }

        var filtered = items
            .Where(i =>
            {
                var parents = i.GetParents();
                return parents.Any(p => allowed.Any(a =>
                    string.Equals(p.Name, a, StringComparison.OrdinalIgnoreCase)));
            })
            .ToList();

        return filtered.Count > 0 ? filtered : items;
    }

    private Guid? ResolveArtistId(string artistName)
    {
        if (_artistIdCache.TryGetValue(artistName, out var cached))
        {
            return cached;
        }

        var query = new InternalItemsQuery
        {
            Recursive = true,
            IncludeItemTypes = new[] { BaseItemKind.MusicArtist },
            Name = artistName
        };

        var match = SafeGetItemList(query)
            .FirstOrDefault(i => string.Equals(i.Name, artistName, StringComparison.OrdinalIgnoreCase));

        var id = match?.Id;
        _artistIdCache[artistName] = id;

        if (id is null)
        {
            _logger.LogDebug("No MusicArtist item found for '{Artist}'.", artistName);
        }

        return id;
    }

    private Guid? ResolveAlbumId(string albumName)
    {
        if (_albumIdCache.TryGetValue(albumName, out var cached))
        {
            return cached;
        }

        var query = new InternalItemsQuery
        {
            Recursive = true,
            IncludeItemTypes = new[] { BaseItemKind.MusicAlbum },
            Name = albumName
        };

        var match = SafeGetItemList(query)
            .FirstOrDefault(i => string.Equals(i.Name, albumName, StringComparison.OrdinalIgnoreCase));

        var id = match?.Id;
        _albumIdCache[albumName] = id;

        if (id is null)
        {
            _logger.LogDebug("No MusicAlbum item found for album '{Album}'.", albumName);
        }

        return id;
    }
}