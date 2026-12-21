using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.ExcelPlaylists.Services;

/// <summary>
/// Parses the configured Excel workbook and turns it into Jellyfin playlists.
/// </summary>
public interface IExcelPlaylistService
{
    /// <summary>
    /// Runs the sync.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Summary of what was created/updated.</returns>
    Task<SyncResultDto> RunAsync(CancellationToken cancellationToken = default);
}