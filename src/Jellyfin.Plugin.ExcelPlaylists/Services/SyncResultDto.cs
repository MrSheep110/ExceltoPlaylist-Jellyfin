using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.ExcelPlaylists.Services;

/// <summary>
/// Result of one Excel -> playlist sync run.
/// </summary>
public class SyncResultDto
{
    public bool Success { get; set; }

    public string? Message { get; set; }

    public string? TargetUser { get; set; }

    public List<PlaylistSyncEntryDto> Playlists { get; set; } = new();
}

/// <summary>
/// Per-playlist outcome of a sync run.
/// </summary>
public class PlaylistSyncEntryDto
{
    public string Name { get; set; } = string.Empty;

    public int RowsRead { get; set; }

    public int ItemsMatched { get; set; }

    /// <summary>
    /// Rows skipped because the same library item had already been added to this playlist.
    /// </summary>
    public int DuplicatesSkipped { get; set; }

    public List<string> UnmatchedRows { get; set; } = new();

    public string? PlaylistId { get; set; }

    public bool Created { get; set; }

    /// <summary>
    /// True when the existing playlist already contained exactly these items,
    /// so no update was written (change detection, 1.0.13).
    /// </summary>
    public bool Unchanged { get; set; }
}