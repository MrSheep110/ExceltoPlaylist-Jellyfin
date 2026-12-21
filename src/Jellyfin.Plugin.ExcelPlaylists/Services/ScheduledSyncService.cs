using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ExcelPlaylists.Services;

/// <summary>
/// Optional timer that runs the Excel -> playlist sync on an interval
/// (configured via SyncIntervalMinutes; 0 disables the timer).
/// </summary>
public class ScheduledSyncService : BackgroundService
{
    private readonly IExcelPlaylistService _service;
    private readonly ILogger<ScheduledSyncService> _logger;

    public ScheduledSyncService(IExcelPlaylistService service, ILogger<ScheduledSyncService> logger)
    {
        _service = service;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var intervalMinutes = Plugin.Instance?.Configuration?.SyncIntervalMinutes ?? 0;

            if (intervalMinutes <= 0)
            {
                // Disabled: poll again in 5 minutes in case the user enables it later.
                await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken).ConfigureAwait(false);
                continue;
            }

            try
            {
                var result = await _service.RunAsync(stoppingToken).ConfigureAwait(false);
                _logger.LogInformation(
                    "Scheduled Excel playlist sync: {Message} ({Created} created, {Updated} updated)",
                    result.Message,
                    result.Playlists.FindAll(p => p.Created).Count,
                    result.Playlists.FindAll(p => !p.Created).Count);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Scheduled Excel playlist sync failed.");
            }

            await Task.Delay(TimeSpan.FromMinutes(intervalMinutes), stoppingToken).ConfigureAwait(false);
        }
    }
}