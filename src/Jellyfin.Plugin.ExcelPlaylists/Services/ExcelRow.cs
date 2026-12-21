using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.ExcelPlaylists.Services;

/// <summary>
/// One parsed row of the Excel workbook.
/// </summary>
public class ExcelRow
{
    public string Playlist { get; set; } = string.Empty;

    /// <summary>
    /// Position of this row within its playlist (1-based). Null when the
    /// workbook has no order column.
    /// </summary>
    public int? Order { get; set; }

    public string Artist { get; set; } = string.Empty;

    public string Album { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    /// <summary>
    /// IMDb identifier (e.g. "tt0120915"). Primary locator when present.
    /// </summary>
    public string ImdbId { get; set; } = string.Empty;

    /// <summary>
    /// True when another row in the same playlist carries the same IMDb id.
    /// Such rows fail over to name matching instead of trusting the (duplicate)
    /// IMDb id. Set during parsing, before resolution.
    /// </summary>
    public bool ImdbDuplicate { get; set; }

    public string SeasonText { get; set; } = string.Empty;

    public string EpisodeText { get; set; } = string.Empty;

    /// <summary>
    /// Series-wide (absolute) episode number, e.g. "220" for the 220th episode
    /// of the series regardless of which library season holds it. Takes priority
    /// over the Season/Episode pair when present.
    /// </summary>
    public string AbsoluteEpisodeText { get; set; } = string.Empty;

    public string ItemIdText { get; set; } = string.Empty;

    public string Describe()
    {
        var parts = new List<string>
        {
            "Playlist", Playlist,
            "Order", Order?.ToString() ?? string.Empty,
            "Title", Title,
            "Season", SeasonText,
            "Episode", EpisodeText,
            "AbsoluteEpisode", AbsoluteEpisodeText,
            "Imdb", ImdbId,
            "Artist", Artist,
            "Album", Album,
            "Id", ItemIdText
        };
        var named = new List<string>();
        for (var i = 1; i < parts.Count; i += 2)
        {
            if (!string.IsNullOrEmpty(parts[i]))
            {
                named.Add($"{parts[i - 1]}={parts[i]}");
            }
        }

        return named.Count > 0 ? string.Join(", ", named) : "<empty row>";
    }

    public Guid? TryParseItemId()
    {
        if (string.IsNullOrWhiteSpace(ItemIdText))
        {
            return null;
        }

        return Guid.TryParse(ItemIdText, out var id) ? id : null;
    }
}

/// <summary>
/// All rows belonging to one playlist.
/// </summary>
public class ExcelPlaylistGroup
{
    public string Name { get; set; } = string.Empty;

    public List<ExcelRow> Rows { get; } = new();
}