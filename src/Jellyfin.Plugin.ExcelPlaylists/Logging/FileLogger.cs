using System;
using System.IO;

namespace Jellyfin.Plugin.ExcelPlaylists.Logging;

/// <summary>
/// Minimal append-only file logger controlled by the plugin's LogFilePath setting.
/// When the setting is empty, every call is a no-op. Logging must never break a
/// sync, so all IO errors are swallowed (and echoed to Debug output).
/// </summary>
public static class FileLogger
{
    private static readonly object SyncRoot = new();

    public static void Info(string message) => Write("INFO", message);

    public static void Warn(string message) => Write("WARN", message);

    public static void Error(string message) => Write("ERROR", message);

    private static void Write(string level, string message)
    {
        string path;
        try
        {
            path = Plugin.Instance?.Configuration?.LogFilePath?.Trim().Trim('"') ?? string.Empty;
        }
        catch
        {
            return;
        }

        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        // If the configured path has no file extension, treat it as a directory
        // and keep our log file inside it (e.g. "/media/logs" -> "/media/logs/excelplaylists.log").
        if (!Path.HasExtension(path))
        {
            path = Path.Combine(path, "excelplaylists.log");
        }

        lock (SyncRoot)
        {
            try
            {
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}";
                File.AppendAllText(path, line, System.Text.Encoding.UTF8);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"ExcelPlaylists FileLogger failed: {ex.Message}");
            }
        }
    }
}