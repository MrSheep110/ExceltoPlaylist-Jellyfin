using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Jellyfin.Plugin.ExcelPlaylists.Services;

/// <summary>
/// Persists the change-detection fingerprints (playlist name -> SHA-256 of the
/// parsed Excel rows for that playlist) in the plugin's data folder so that
/// unchanged playlists are skipped across server restarts.
///
/// 1.0.14: value semantics changed from a hash of resolved library item ids to a
/// hash of the Excel row content, so unchanged sheets can be skipped BEFORE any
/// per-row matching runs (no per-row log lines). Values stored by 1.0.13/1.0.14
/// are plain hex strings; they simply never match the new content hashes, so the
/// first sync after upgrading rewrites each playlist once and subsequent syncs
/// skip.
///
/// NOTE: stored as JSON, NOT XML. XmlSerializer cannot serialize types that
/// implement IDictionary (e.g. Dictionary&lt;string,string&gt;) and throws
/// NotSupportedException, which crashed the host when the config graph was
/// serialized by BasePlugin.SaveConfiguration. Do not reintroduce a
/// Dictionary-typed member on PluginConfiguration.
/// </summary>
public static class FingerprintStore
{
    private const string FileName = "playlist-fingerprints.json";

    private static Dictionary<string, string> Empty() =>
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Loads the persisted fingerprints. Returns an empty store when unavailable
    /// (then change detection simply never matches and playlists are rewritten).
    /// </summary>
    public static Dictionary<string, string> Load()
    {
        var path = GetPath();
        if (path is null || !File.Exists(path))
        {
            return Empty();
        }

        try
        {
            var json = File.ReadAllText(path);
            var stored = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (stored is null)
            {
                return Empty();
            }

            // Restore case-insensitive key comparison lost during the JSON round trip.
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in stored)
            {
                result[kvp.Key] = kvp.Value;
            }

            return result;
        }
        catch
        {
            return Empty();
        }
    }

    /// <summary>
    /// Persists the fingerprints. Failure is non-fatal: the next run just rewrites playlists.
    /// </summary>
    public static void Save(Dictionary<string, string> fingerprints)
    {
        var path = GetPath();
        if (path is null)
        {
            return;
        }

        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var options = new JsonSerializerOptions { WriteIndented = true };
            var json = JsonSerializer.Serialize(fingerprints, options);
            File.WriteAllText(path, json);
        }
        catch
        {
            // Non-fatal: change detection will simply not persist.
        }
    }

    private static string? GetPath()
    {
        var dataFolder = Plugin.Instance?.DataFolderPath;
        return string.IsNullOrEmpty(dataFolder) ? null : Path.Combine(dataFolder, FileName);
    }
}