using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.ExcelPlaylists.Services;

/// <summary>
/// Tracks which warning categories/titles have already been logged during a sync
/// run, so that repeated warnings about the same title collapse into a single
/// log line (e.g. one "share IMDb ids" line per title, not one per row).
/// </summary>
public sealed class WarnOnceTracker
{
    private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Number of warning occurrences suppressed since the tracker was created.
    /// </summary>
    public int SuppressedCount { get; private set; }

    /// <summary>
    /// Returns true the first time the given key is seen; false for every repeat.
    /// </summary>
    public bool FirstOf(string key)
    {
        if (_seen.Add(key))
        {
            return true;
        }

        SuppressedCount++;
        return false;
    }
}