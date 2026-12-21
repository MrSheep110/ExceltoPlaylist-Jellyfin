using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.ExcelPlaylists.Configuration;

/// <summary>
/// Plugin configuration, persisted as XML in the plugin config folder.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Full path to the Excel workbook (.xlsx) to parse.
    /// </summary>
    public string ExcelFilePath { get; set; } = string.Empty;

    /// <summary>
    /// Username of the Jellyfin user the playlists should be created under.
    /// Empty means the first user found on the server.
    /// </summary>
    public string TargetUserName { get; set; } = string.Empty;

    /// <summary>
    /// Optional: limit matching to these library names (e.g. "Music").
    /// Empty means all music-capable libraries.
    /// </summary>
    public string LibraryFilter { get; set; } = string.Empty;

    /// <summary>
    /// How often (in minutes) the scheduled task should run. 0 disables the timer.
    /// </summary>
    public int SyncIntervalMinutes { get; set; } = 0;

    /// <summary>
    /// Optional full path of a log file the plugin appends to (e.g. a shared drive or
    /// the server's log folder). Empty disables file logging.
    /// </summary>
    public string LogFilePath { get; set; } = string.Empty;
}