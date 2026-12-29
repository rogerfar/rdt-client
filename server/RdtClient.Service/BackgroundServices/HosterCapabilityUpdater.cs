using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RdtClient.Service.Services;

namespace RdtClient.Service.BackgroundServices;

/// <summary>
///     Refreshes the hoster list shortly before it expires, as long as applications keep asking for it.
/// </summary>
public class HosterCapabilityUpdater(IDirectDownloadCapabilityCache capabilityCache, ILogger<HosterCapabilityUpdater> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!Startup.Ready)
        {
            await Task.Delay(1000, stoppingToken);
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await capabilityCache.RefreshIfDue();
            }
            catch (Exception)
            {
                // Without the exception: its message could hold the API key or account data.
                logger.LogError("Refreshing the hoster list failed.");
            }

            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
        }
    }
}
